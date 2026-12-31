/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.App.Resources;
using Launcher.Application.Services;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed partial class AgentToolTests
{
    private readonly BackupCleanup backupCleanup = new();

    private sealed class BackupCleanup : IRepairBackupCleanupService
    {
        internal readonly RepairBackupCandidate File = new(Guid.NewGuid(), "old.jar.disabled.removed", 42);
        internal bool Recycled;

        public Task<IReadOnlyList<RepairBackupCandidate>> PrepareAsync(Guid sessionId, GameInstance instance,
            LauncherSettings settings, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RepairBackupCandidate>>([File]);

        public Task RecycleAsync(Guid sessionId, GameInstance instance, LauncherSettings settings, Guid candidateId,
            CancellationToken ct)
        {
            Assert.Equal(File.Id, candidateId);
            Recycled = true;
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("close_game")]
    [InlineData("recycle_repair_backup")]
    public async Task ClosingAndRecyclingRequireDistinctApprovalsAndConfirmedExit(string? reject)
    {
        InspectPack();
        var closed = false;
        host.Close = () =>
        {
            closed = true;
            host.Exit.SetResult(new(null, 0));
            return GameCloseRequestResult.Requested;
        };
        script.Call("launch_instance", new { });
        var history = await RunAsync(_ => ApprovalDecision.Once);
        host.Evidence = new(true, true, true);
        script.Call("read_launch_diagnostics", Pack);
        script.Call("recycle_repair_backup", Pack);
        script.Call("close_game", new { });
        script.Call("recycle_repair_backup", Pack);
        await RunAsync(e => e.Tool!.Name == reject ? ApprovalDecision.Rejected : ApprovalDecision.Once,
            history: history, prompt: "删除旧版本，关掉游戏进程");

        Assert.Contains("world_entered", Results.Single(t => t.Name == "read_launch_diagnostics").Result);
        Assert.Equal("tools_disabled", Results.First(t => t.Name == "recycle_repair_backup").ErrorCode);
        Assert.Equal(reject != "close_game", closed);
        Assert.Equal(reject is null, backupCleanup.Recycled);
        Assert.Equal(reject == "close_game" ? new[] { "launch_instance", "close_game" }
            : new[] { "launch_instance", "close_game", "recycle_repair_backup" }, Approvals.Select(e => e.Tool!.Name));
        if (closed)
        {
            Assert.Equal(backupCleanup.File.FileName, Approvals.Last().Tool!.Preview!.Mod);
            Assert.Contains("\"state\":\"exited\"", Results.Single(t => t.Name == "close_game").Result);
        }
    }

    [Fact]
    public async Task MaintenanceCannotTargetAnotherChatOrInheritHistoricalRequests()
    {
        InspectPack();
        var closed = false;
        host.Close = () => { closed = true; return GameCloseRequestResult.Failed; };
        script.Call("launch_instance", new { });
        var history = await RunAsync(_ => ApprovalDecision.Once);
        script.Call("read_launch_diagnostics", Pack);
        script.Call("close_game", new { });
        await RunAsync(_ => ApprovalDecision.Once, prompt: "关掉游戏进程");
        Assert.Contains(Results, t => t.ErrorCode == "no_launch_in_this_chat");
        script.Call("read_launch_diagnostics", Pack);
        script.Call("close_game", new { });
        script.Call("recycle_repair_backup", Pack);
        await RunAsync(_ => ApprovalDecision.Once, history: history, prompt: "只检查，不关闭游戏或清理备份");
        Assert.False(closed);
        Assert.False(backupCleanup.Recycled);
        Assert.Single(Approvals);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NormalExitDuringObservationStopsFurtherAutomaticChanges(bool entered)
    {
        CrashPack();
        host.Evidence = new(false, entered, entered);
        host.Exit.SetResult(new(null, 0));
        PlanMemory(5120);
        PlanMemory(5632);
        var saved = await RunAsync(_ => ApprovalDecision.Once, repair: new(3, 0, 5));
        Assert.Equal(1, host.Started);
        Assert.Contains(entered ? Strings.Ai_WorldExited : Strings.Ai_CleanExit, saved.Messages.Last().Parts[0].Text);
        Assert.DoesNotContain(Strings.Ai_RepairFailed, saved.Messages.Last().Parts[0].Text);
    }

    [Fact]
    public async Task UnpinnedLoaderConflictCanBeResolvedBeforeRequestingApproval()
    {
        ReplayCatalog(3, null);
        script.Call("resolve_target_versions", new { minecraftVersion = "1.20.1", loader = "fabric", loaderVersion = "0.16.0" });
        script.Call("resolve_target_versions", new { minecraftVersion = "1.20.1", loader = "fabric", loaderVersion = "0.16.10" });
        QueueApproval();
        await RunAsync(_ => ApprovalDecision.Rejected, prompt: "创建一个轻量实例，安装必要模组，调整内存，启动验证，失败的话尝试修复。",
            requirements: new ReplayRequirements());
        Assert.Contains(Results, r => r.ErrorCode == "loader_incompatible");
        Assert.Equal("0.16.10", Assert.Single(Approvals).Tool!.Preview!.Plan!.LoaderVersion);
        Assert.Empty(instances.CreatedInstances);
        Assert.Equal(0, host.Started);
    }

    [Fact]
    public async Task UnfinishedBuildRetainsRequestedFollowUpsThroughExplicitPlanContinuations()
    {
        var session = ChatSession.Create();
        foreach (var text in new[] { CompositionRequest, "按照方案1开始执行", "按你的建议走" })
        {
            var user = session.Next(ChatRole.User, [new(ChatPartKind.Text, ChatPartState.Done, text)]);
            await History.AppendAsync(session.Id, user, default);
            session = session with { Messages = [.. session.Messages, user] };
        }
        QueueComposition();
        await RunAsync(_ => ApprovalDecision.Once, history: session, prompt: "继续，开始构建");
        Assert.Equal(new[] { "create_instance", "set_instance_memory", "launch_instance" },
            Approvals.Select(e => e.Tool!.Name));
    }
}
