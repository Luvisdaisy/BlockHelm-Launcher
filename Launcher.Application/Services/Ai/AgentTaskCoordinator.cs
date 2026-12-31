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
        @"(?:核验|验证|测试|验收)(?:一下|一次)?启动|启动(?:并|验证|测试|游戏|一下|它|该实例|这个实例|看看|试试|[，。；！？,\s]|$)|(?:并|再|然后)启动失败后|\b(?:launch|start (?:it|the game))\b", Options);
    private static readonly Regex Validation = new(
        @"进入(?:测试|临时)?世界|进世界|启动.{0,16}(?:验收|核验|验证|测试|进入世界|进世界)|(?:验收|核验|验证|测试)(?:一下|一次)?启动|\b(?:test|verify|validate)\b.{0,20}\blaunch\b|\blaunch\b.{0,20}\b(?:test|verify|validate)\b", Options);
    private static readonly Regex FixedMemory = new(
        @"\d+(?:\.\d+)?\s*(?:[gm](?:i?b)?\b|兆|吉)|(?:内存|memory|ram).{0,6}\d|(?:自动|手动).{0,5}内存|内存.{0,5}(?:自动|手动)", Options);
    private static readonly Regex Repair = new(@"修复|修好|\b(?:repair|fix)\b", Options);
    private static readonly Regex Negative = new(
        @"不要|不用|无需|不想|不需要|禁止|暂不|先不|别|不再|不能|不允许|不启动|不修改|不调整|不修复|跳过|取消|仅询问|如何|怎么|什么是|为什么|解释一下|是否支持|有办法|能不能|[?？]|\b(?:no|not|never|don't|without|skip|cancel|how to)\b", Options);

    private readonly Queue<Step> pending = new();
    private readonly List<string> outcomes = [];
    private AgentInstanceContext? target;
    private bool rejected;
    private Step? corrected;
    internal Step? Current => pending.TryPeek(out var step) ? step : null;
    internal bool Continuing => Current is not (null or Step.Build);

    internal bool VerifyWorld { get; private set; }
    internal RepairOptions VerificationOptions { get; private set; } = new();
    private bool recommendedMemory;

    internal void Plan(BuildRequest build, string prompt, RepairOptions? options = null)
    {
        if (build.AdviceOnly || build.InspectBuild || Regex.IsMatch(prompt,
            @"只(?:检查|查看|读|分析|诊断|给建议|解释)|仅(?:检查|查看|分析|诊断|解释)|不要(?:进行任何)?(?:修改|改动)|\bread.only\b", Options))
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
        {
            pending.Enqueue(Step.Memory);
            recommendedMemory = !clauses.Any(c => Memory.IsMatch(c) && FixedMemory.IsMatch(c));
        }
        if (Requested(Java))
            pending.Enqueue(Step.Java);
        if (Requested(Launch) && !Regex.IsMatch(prompt, @"已(?:经)?启动|已经在运行|\blaunch (?:failed|failure|error)\b", Options))
        {
            pending.Enqueue(Step.Launch);
            VerifyWorld = (Requested(Validation) || Requested(Repair)) && !Regex.IsMatch(prompt,
                @"(?:不要|不许|不用|别|无需|禁止|不|勿).{0,6}(?:退出|关掉|关闭|进世界|进入世界)|保持运行|只启动|仅启动|keep (?:it )?running|do not close", Options);
            if (VerifyWorld && !clauses.Any(c => Repair.IsMatch(c) && Negative.IsMatch(c)))
                pending.Enqueue(Step.Repair);
        }
        VerificationOptions = options is { IsValid: true } ? options : new();
        // Keep standalone explicit verification and recommended-memory requests focused too.
        if (pending.Count < 2 && !VerifyWorld && !recommendedMemory)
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
            Step.Launch => metadata.Domain == AgentToolDomain.Launch && (!VerifyWorld || name != "authorize_launch_option"),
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
            Step.Repair => "仅处理本次启动已确认的故障，批准后由宿主重新验证。",
            _ => ""
        });

    // Once a task has a verified target, the next mechanical step no longer depends
    // on another model response. The executor still validates, previews and audits it.
    internal ToolExecution? NextHostCall(AgentToolContext context)
    {
        if (context.Closed)
            return null;
        static ToolExecution Call(string name, bool write, object args) => new($"host_{Guid.NewGuid():N}",
            name, write, JsonSerializer.Serialize(args, AgentPrompt.Json));
        if (Current == Step.Memory && recommendedMemory)
        {
            if (context.Inspection is { } inspected)
                return Call("set_instance_memory", true, new { mode = "manual", memoryMb = inspected.RecommendedMb });
            if ((target ?? context.LinkedInstance) is { } linked)
                return Call("inspect_instance", false, new { instanceName = linked.InstanceName });
        }
        if (Current == Step.Launch && VerifyWorld)
        {
            if (context.LaunchState.Intent is not null)
                return Call("launch_instance", true, new { });
            if ((target ?? context.LinkedInstance) is { } linked)
                return Call("inspect_launch", false, new { instanceName = linked.InstanceName });
        }
        return null;
    }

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
                var probe = context.LaunchState.Verification;
                outcomes.Add(probe?.Outcome ?? launch.State switch
                {
                    "running" => launch.Progress == "process_only" ? "running" : launch.Progress,
                    "exited" => "exited",
                    _ => "launch_failed"
                });
                pending.Dequeue();
                if (Current == Step.Repair && probe?.Diagnosis is { HasFailure: true } diagnosis &&
                    launch.State == "failed")
                {
                    pending.Dequeue();
                    target = diagnosis;
                    // Start a separate repair scope. The failed launch carries evidence only,
                    // never the grant to change files, settings or the installed runtime.
                    var repair = new AgentToolContext
                    {
                        ChatId = context.ChatId, UserText = context.UserText, Environment = context.Environment,
                        LinkedInstance = diagnosis
                    };
                    repair.RepairState.Cycle = new(diagnosis, VerificationOptions, launch);
                    return repair;
                }
                pending.Clear();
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
