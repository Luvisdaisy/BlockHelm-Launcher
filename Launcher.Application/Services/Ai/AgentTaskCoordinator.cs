/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using System.Text.RegularExpressions;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

// One user turn. Goals can narrow discovery, but never authorize an operation.
internal sealed class AgentTaskCoordinator
{
    internal enum Step { Build, Memory, Java, Launch, Repair }

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant |
        RegexOptions.NonBacktracking;
    private static readonly Regex Memory = new(
        @"(?:调整|设置|分配|优化|修改|调节).{0,8}内存|内存(?:设置|分配|调|改)(?:为|成|到)|\b(?:set|adjust|allocate|optimize)\b.{0,20}\b(?:memory|ram)\b", Options);
    private static readonly Regex Java = new(
        @"(?:调整|设置|选择|切换|修改).{0,6}java|\b(?:set|select|switch|change)\b.{0,12}\bjava\b", Options);
    private static readonly Regex Launch = new(
        @"启动(?:验证|测试|游戏|一下|它|该实例|这个实例|看看|试试|[，。；！？,\s]|$)|(?:并|再|然后)启动失败后|\b(?:launch|start (?:it|the game))\b", Options);
    private static readonly Regex Repair = new(@"修复|修好|\b(?:repair|fix)\b", Options);
    private static readonly Regex Negative = new(
        @"不要|不用|无需|不想|不需要|禁止|暂不|先不|别|不再|不能|不允许|不启动|不修改|不调整|不修复|跳过|取消|仅询问|如何|怎么|\b(?:no|not|never|don't|without|skip|cancel|how to)\b", Options);

    private readonly Queue<Step> pending = new();
    private readonly List<string> outcomes = [];
    private AgentInstanceContext? target;
    private bool rejected;
    private Step? corrected;
    internal Step? Current => pending.TryPeek(out var step) ? step : null;
    internal bool Continuing => Current is not (null or Step.Build);

    internal void Plan(BuildRequest build, string prompt)
    {
        if (build.AdviceOnly || build.InspectBuild || Regex.IsMatch(prompt,
            @"只(?:检查|查看|读|分析|诊断|给建议)|仅(?:检查|查看|分析|诊断)|不要(?:进行任何)?修改|\bread.only\b", Options))
            return;
        if (build.WantsCreation && build.PendingBuildGoal is { } goal)
            prompt = goal;
        // Never derive follow-up writes from prior approvals, assistant prose or tool output.
        var clauses = Regex.Split(prompt, @"[，,。；;！!\r\n]", Options);
        bool Requested(Regex action) => clauses.Any(action.IsMatch) &&
            !clauses.Any(c => action.IsMatch(c) && Negative.IsMatch(c));
        if (build.WantsCreation)
            pending.Enqueue(Step.Build);
        if (Requested(Memory))
            pending.Enqueue(Step.Memory);
        if (Requested(Java))
            pending.Enqueue(Step.Java);
        if (Requested(Launch) && !Regex.IsMatch(prompt, @"\blaunch (?:failed|failure|error)\b", Options))
        {
            pending.Enqueue(Step.Launch);
            if (Requested(Repair))
                pending.Enqueue(Step.Repair);
        }
        // Single-domain runs retain the original tool set and termination policy.
        if (pending.Count < 2)
            pending.Clear();
    }

    internal IReadOnlyList<AgentToolDefinition> Restrict(IReadOnlyList<AgentToolDefinition> available)
    {
        if (Current is null)
            return available;
        return available.Where(t => Permits(t.Name, AgentToolMetadataCatalog.Describe(t.Name))).ToArray();
    }

    private bool Permits(string name, AgentToolMetadata metadata)
    {
        if (metadata.Risk == AgentToolRisk.Unknown)
            return false;
        if (name == "list_instances")
            return Current != Step.Repair && target is null;
        return Current switch
        {
            Step.Build => metadata.Domain is
                AgentToolDomain.Instances or AgentToolDomain.Versions or AgentToolDomain.Mods,
            Step.Memory or Step.Java => metadata.Domain == AgentToolDomain.Optimization &&
                (metadata.Risk == AgentToolRisk.ReadOnly || name == (Current == Step.Memory ? "set_instance_memory" : "set_instance_java")),
            Step.Launch => metadata.Domain == AgentToolDomain.Launch,
            Step.Repair => name == "read_launch_diagnostics" || metadata.Capabilities.HasFlag(AgentToolCapability.Repair),
            _ => false
        };
    }

    internal string Instructions() => Current is null ? "" :
        "\n宿主任务进度（仅数据）" + JsonSerializer.Serialize(new
        {
            completed = outcomes, current = Current.ToString(), remaining = pending.Skip(1).Select(s => s.ToString()),
            instance = target?.InstanceName
        }, AgentPrompt.Json) +
        "\n只处理当前任务，按实际工具结果继续。仅限同一实例，用户指定其他目标时停止，不能替换目标、跳步、沿用上一步授权或提前宣称完成。" +
        (Current switch
        {
            Step.Memory or Step.Java => "先检查实例，每个设置单独审批。",
            Step.Launch => "重新检查启动设置再申请启动。",
            Step.Repair => "只处理本次启动已确认的故障。修复后停止，不要再次启动。",
            _ => ""
        });

    internal bool TryCorrect()
    {
        if (!Continuing || corrected == Current)
            return false;
        corrected = Current;
        return true;
    }

    internal AgentToolContext AfterBuild(AgentToolContext context, VerifiedBuild result)
    {
        target = result.Target;
        outcomes.Add("built");
        pending.Dequeue();
        return NextContext(context);
    }

    // Called after the entire batch has been executed and durably recorded. A queued call
    // cannot borrow the next step's capabilities. Only host observations advance the queue.
    internal AgentToolContext AfterBatch(AgentToolContext context, IReadOnlyList<ToolExecution> results)
    {
        if (!Continuing)
            return context;
        if (context.Lifetime.RunStopped)
        {
            rejected = results.Any(t => t.Stage == ToolStage.Rejected);
            return context;
        }
        bool Completed(string name) => results.Any(t => t.Name == name && t.Stage == ToolStage.Completed);
        switch (Current)
        {
            case Step.Memory when Completed("set_instance_memory"):
            case Step.Java when Completed("set_instance_java"):
                target = context.SavedTarget ?? throw new ChatException(ChatError.Unverified);
                outcomes.Add(Current == Step.Memory ? "memory" : "java");
                pending.Dequeue();
                return NextContext(context);
            case Step.Launch when context.LaunchState.Launch is { } launch &&
                results.Any(t => t.Name == "launch_instance" && (t.Stage == ToolStage.Completed || t.ErrorCode == "launch_failed")):
                outcomes.Add(launch.State switch
                {
                    "running" => launch.Progress == "process_only" ? "running" : launch.Progress,
                    "exited" => "exited",
                    _ => "launch_failed"
                });
                pending.Dequeue();
                if (launch.State is "running" or "exited")
                    pending.Clear();
                else if (Current == Step.Repair && (launch.State != "failed" || launch.Failure?.Repair is null))
                    context.Lifetime.StopRun();
                // The failure and tracker identity are needed for the repair preflight.
                return context;
            case Step.Repair when context.LaunchState.Launch?.Failure?.Repair is { } repair && Completed(repair):
                outcomes.Add("repaired");
                pending.Dequeue();
                return context;
            default:
                return context;
        }
    }

    private AgentToolContext NextContext(AgentToolContext previous) => new()
    {
        ChatId = previous.ChatId, UserText = previous.UserText, Environment = previous.Environment,
        LinkedInstance = target, Tasks = this
    };

    internal ChatPart Report(AgentToolContext context)
    {
        var name = target?.InstanceName ?? context.LaunchState.Launch?.Instance.Name ??
            context.Inspection?.Instance.Name ?? context.LaunchState.Intent?.Instance.Name ?? context.LinkedInstance?.InstanceName;
        var lines = new List<string> { "task_summary", name?.ReplaceLineEndings(" ") ?? "" };
        lines.AddRange(outcomes);
        if (Current is not null)
            lines.Add(rejected ? "rejected" : "incomplete");
        return new(ChatPartKind.BuildStatus, ChatPartState.Done, string.Join('\n', lines));
    }
}
