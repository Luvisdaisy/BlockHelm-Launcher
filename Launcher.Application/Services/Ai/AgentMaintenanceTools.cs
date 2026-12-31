/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using System.Text.RegularExpressions;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

// Only the current user request can open these operations. A crash report, previous
// approval or a path supplied in model output cannot grant access to either one.
internal sealed class AgentMaintenance
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex CloseRequest = new(
        @"(?:关闭|关掉|结束|退出|停止).{0,8}(?:游戏|进程|minecraft)|(?:游戏|进程).{0,4}(?:关掉|关闭|退出)|\b(?:close|stop|quit|exit)\s+(?:the )?(?:game|minecraft)\b", Options);
    private static readonly Regex CleanupRequest = new(
        @"(?:清理|删除|删掉|移除|回收).{0,12}(?:旧版|旧模组|备份|中间产物|残留|\.removed)|(?:备份|旧版本|\.removed).{0,4}(?:清理|删除|删掉)|\b(?:remove|delete|clean up|recycle)\b.{0,24}\b(?:backup|backups|old version|removed)\b", Options);
    private static readonly Regex Negative = new(
        @"不|别|禁止|仅查看|只读|只查|如何|怎么|能否|可以吗|[?？]|\b(?:not|never|don't|without|how|can you)\b", Options);

    internal bool Close { get; private set; }
    internal bool Recycle { get; private set; }
    internal bool Requested => Close || Recycle;
    internal (GameInstance Target, RepairBackupCandidate File)? Candidate { get; set; }

    internal void Read(string prompt)
    {
        if (prompt.Length > 256 || Negative.IsMatch(prompt))
            return;
        Close = CloseRequest.IsMatch(prompt);
        Recycle = CleanupRequest.IsMatch(prompt);
    }

    internal bool Permits(string name, AgentToolContext context)
    {
        var launch = context.LaunchState.Launch;
        return name switch
        {
            "read_launch_diagnostics" or "list_instances" => true,
            "close_game" => Close && launch is { State: "running", Session: not null },
            "recycle_repair_backup" => Recycle && (!Close || launch is not null) && launch?.State != "running" &&
                (context.LinkedInstance is not null || context.Instances is not null || launch is not null),
            _ => false
        };
    }

    internal string Instructions() => !Requested ? "" :
        "\n仅处理本轮明确要求的维护。先 read_launch_diagnostics 查本会话启动，必要时 list_instances 核对目标。" +
        (Close ? "运行中先申请 close_game，只有 exited 才能确认退出，close_requested 表示仍需等待。" : "") +
        (Recycle ? "游戏退出后，调用 recycle_repair_backup 单独申请将原修复备份移入回收站，不能删除当前模组。" : "");
}

public sealed class CloseGameTool(AgentLaunchTracker tracker, AgentLaunchScope scope)
    : AgentTool("close_game", "After reading current diagnostics, request a normal close of that exact game window. " +
        "Never kills a process. Only exited confirms termination.", true)
{
    private async Task<AgentLaunch> CheckAsync(AgentToolContext context, CancellationToken ct)
    {
        if (!context.Maintenance.Close || context.LaunchState.Launch is not { State: "running", Session: { } session } launch ||
            session.InstanceDirectory != launch.Instance.InstanceDirectory || session.InstanceName != launch.Instance.Name)
            throw new ToolException("no_active_game");
        var (instance, prefs) = await scope.CurrentAsync(launch.Instance, ct);
        if (launch.ChatId != context.ChatId || prefs.MinecraftDirectory != launch.Root ||
            context.LinkedInstance is { } link && !link.Matches(instance, prefs))
            throw new ToolException("instance_changed");
        tracker.EnsureLatest(launch);
        return launch;
    }

    public override async Task<ToolPreview?> PrepareAsync(JsonElement args, AgentToolContext context, CancellationToken ct)
    {
        var launch = await CheckAsync(context, ct);
        return new(launch.Instance.Name, Version: launch.LaunchId.ToString("N")[..8]);
    }

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var approved = context.ConsumeApproval(this);
        var launch = await CheckAsync(context, cancellationToken);
        var session = launch.Session!;
        if (approved.InstanceName != launch.Instance.Name || approved.Version != launch.LaunchId.ToString("N")[..8])
            throw new ToolException("stale_diagnosis");
        cancellationToken.ThrowIfCancellationRequested();
        if (session.RequestClose() == GameCloseRequestResult.Failed)
            throw new ToolException("close_unavailable");
        // Do not issue another request or infer that a busy game has finished saving.
        try
        {
            var exit = await session.ExitTask.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            context.LaunchState.Launch = launch with
            {
                Session = null, State = exit.IsFailure ? "failed" : "exited", ExitCode = exit.ExitCode,
                FinalEvidence = session.GetRuntimeEvidence()
            };
            if (exit.IsFailure || !context.Maintenance.Recycle)
                context.Lifetime.CloseTask();
            return ToolResult.Success(new { launch.LaunchId, state = "exited", exit.ExitCode, exit.IsFailure },
                new(launch.Instance.Name, []));
        }
        catch (TimeoutException) when (!session.ExitTask.IsFaulted)
        {
            context.Lifetime.CloseTask();
            return ToolResult.Success(new { launch.LaunchId, state = "close_requested" });
        }
    }
}

public sealed class RecycleRepairBackupTool(AgentLaunchScope scope, IRepairBackupCleanupService cleanup)
    : AgentTool("recycle_repair_backup", "With separate approval recycle one matching .removed backup created by " +
        "this chat's repair. The host selects the file from audited changes. Never supply paths.", true, Text("instanceName"))
{
    public override async Task<ToolPreview?> PrepareAsync(JsonElement args, AgentToolContext context, CancellationToken ct)
    {
        if (!context.Maintenance.Recycle || context.LaunchState.Launch?.State == "running")
            throw new ToolException("cleanup_unavailable");
        var name = Field(args, "instanceName");
        var instance = context.LaunchState.Launch is { } launch
            ? launch.Instance.Name == name ? launch.Instance : throw new ToolException("instance_changed")
            : await scope.TargetAsync(context, name, ct);
        var (current, prefs) = await scope.CurrentAsync(instance, ct);
        var files = await cleanup.PrepareAsync(context.ChatId, current, prefs, ct);
        if (files.Count == 0)
            throw new ToolException("no_repair_backup");
        var matches = files.Count == 1 && !context.UserText.Contains(".removed", StringComparison.OrdinalIgnoreCase)
            ? files : files.Where(f => context.UserText.Contains(f.FileName,
            StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Count != 1)
            throw new ToolException("choose_repair_backup", new { files = files.Take(10).Select(f => f.FileName) });
        var file = matches[0];
        context.Maintenance.Candidate = (current, file);
        return new(current.Name, Mod: file.FileName, Size: file.SizeBytes);
    }

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var approved = context.ConsumeApproval(this);
        var (target, file) = context.Maintenance.Candidate ?? throw new ToolException("cleanup_unavailable");
        context.Maintenance.Candidate = null;
        var (current, prefs) = await scope.CurrentAsync(target, cancellationToken);
        if (approved.InstanceName != current.Name || approved.Mod != file.FileName ||
            context.LinkedInstance is { } link && !link.Matches(current, prefs))
            throw new ToolException("instance_changed");
        await cleanup.RecycleAsync(context.ChatId, current, prefs, file.Id, cancellationToken);
        context.Lifetime.CloseTask();
        return ToolResult.Success(new { recycled = file.FileName }, new(current.Name, [file.FileName]));
    }
}
