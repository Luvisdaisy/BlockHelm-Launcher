/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using System.Text.Json.Nodes;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

internal sealed record ResolvedTarget(string TargetId, string Minecraft, LoaderKind LoaderKind,
    string? LoaderVersion, ModrinthVersionInfo? Api)
{
    internal string PlanLine => $"Minecraft {Minecraft} · {LoaderKind}" +
        (LoaderVersion is null ? "" : $" {LoaderVersion}") +
        (Api is null ? "" : $" · Fabric API {Api.VersionNumber}");

    internal object Details => new
    {
        TargetId, minecraftVersion = Minecraft, loader = LoaderKind.ToString().ToLowerInvariant(), LoaderVersion,
        fabricApiVersion = Api?.VersionId ?? "none", fabricApi = Api?.VersionNumber, PlanLine
    };

    internal bool IsFabricApi(ResourceProject project) => LoaderKind == LoaderKind.Fabric &&
        project.Slug.Equals("fabric-api", StringComparison.OrdinalIgnoreCase);
}

internal sealed record VisiblePlan(string TargetId, string Text);
internal sealed record ModChoice(ResourceProject Project, ResourceProjectVersion Version)
{
    internal string Label => $"{Project.Title} {Version.VersionNumber}";
}

// Per run only. Replaying JSONL cannot grant capabilities or supply a download URL.
public sealed class AgentToolContext
{
    internal Guid ChatId { get; init; }
    internal AgentInstanceContext? LinkedInstance { get; init; }
    internal string UserText { get; init; } = "";
    internal InstanceInspection? Inspection { get; set; }
    internal Dictionary<string, ModUpdateCandidate> Updates { get; } = new(StringComparer.Ordinal);
    internal LaunchIntent? Intent { get; set; }
    internal AgentLaunch? Launch { get; set; }
    internal bool InLaunchFlow => Intent is not null || Launch is not null;
    internal RepairCycle? Cycle { get; set; }
    internal RepairPlan? Repair { get; set; }
    private (IAgentTool Tool, ToolPreview Preview)? grant;

    internal void ApproveOnce(IAgentTool tool, ToolPreview preview) => grant = (tool, preview);

    internal ToolPreview ConsumeApproval(IAgentTool tool)
    {
        var current = grant;
        grant = null;
        if (Closed || current is null || current.Value.Tool != tool)
            throw new ToolException("approval_required");
        return current.Value.Preview;
    }

    internal MinecraftVersionInfo[]? Games { get; set; }
    internal Dictionary<(string Game, LoaderKind Loader), IReadOnlyList<LoaderVersionInfo>> Loaders { get; } = [];
    internal Dictionary<string, ModrinthVersionInfo[]> FabricApis { get; } = new(StringComparer.Ordinal);
    internal AgentDiscovery Discovery { get; } = new();
    internal ResolvedTarget? Target => Discovery.Target;
    internal Dictionary<string, ResourceProject> Projects => Discovery.Projects;
    internal Dictionary<string, ModChoice> Choices => Discovery.Choices;
    internal IReadOnlyList<GameInstance>? Instances { get; set; }
    internal PreparedBuild? Prepared { get; set; }
    internal PreparedBuild? Approved { get; private set; }
    internal IReadOnlyDictionary<string, ModChoice> Plan => Approved?.Choices ?? EmptyPlan;
    private static readonly IReadOnlyDictionary<string, ModChoice> EmptyPlan = new Dictionary<string, ModChoice>();
    internal HashSet<string> Installed { get; } = new(StringComparer.Ordinal);
    internal IEnumerable<string> RemainingVersionIds => Plan.Keys.Except(Installed);
    internal HashSet<string> ExpectedFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal GameInstance? Created { get; set; }
    internal Func<Task<bool>>? Rollback { get; set; }
    internal Func<Task<ToolEffect>>? InspectPartialEffect { get; set; }
    internal bool Verified { get; set; }
    internal VisiblePlan? ProposedPlan => Discovery.ProposedPlan;
    internal bool PlanFollowUp { get; set; }
    internal bool Closed { get; set; }
    internal string? RollbackStatus { get; set; }
    internal string? RollbackReason { get; set; }

    internal void ApproveBuild(InstancePlan snapshot)
    {
        if (Closed || Verified || Created is not null || Approved is not null || Prepared is null)
            throw new ToolException("approved_plan_only");
        Prepared.Validate(snapshot, Target);
        Approved = Prepared;
    }

    internal PreparedBuild RequireGrant(LauncherSettings settings)
    {
        if (Closed || Verified || Approved is null || Prepared is null)
            throw new ToolException("approved_plan_only");
        Approved.Validate(Prepared.Snapshot, Target);
        Approved.CheckScope(settings);
        return Approved;
    }

    internal ModChoice ApprovedMod(string instanceName, string versionId)
    {
        if (Closed || Verified || Created is null || Created.Name != instanceName ||
            Approved?.Snapshot.InstanceName != instanceName || !Plan.TryGetValue(versionId, out var choice))
            throw new ToolException("version_not_in_approved_plan");
        if (Installed.Contains(versionId))
            throw new ToolException("already_installed");
        return choice;
    }

    internal bool HasVersions(string text) => Target is { } target &&
        VisiblePlanMatcher.HasTargetLine(text, target.PlanLine);

    internal void RecordPlan(string text) => Discovery.RecordPlan(text);

    internal IReadOnlyList<AgentToolDefinition> Available(IReadOnlyList<AgentToolDefinition> tools)
    {
        if (Closed || Verified)
            return [];
        if (Cycle is { } cycle)
            return tools.Where(t => cycle.Permits(t.Name, this)).ToArray();
        if (Created is not null)
        {
            var next = Installed.Count < Plan.Count ? "install_mod" : "get_instance_mods";
            return tools.Where(t => t.Name == next).Select(tool =>
            {
                // Narrow the advertised schema without mutating the shared registry.
                var schema = JsonNode.Parse(tool.Parameters.GetRawText())!;
                var properties = schema["properties"]!;
                properties["instanceName"]!["enum"] = new JsonArray(Created.Name);
                if (next == "install_mod")
                    properties["versionId"]!["enum"] = JsonSerializer.SerializeToNode(RemainingVersionIds);
                return tool with { Parameters = JsonSerializer.SerializeToElement(schema) };
            }).ToArray();
        }
        if (PlanFollowUp)
            return tools.Where(t => t.Name == (Instances is null ? "list_instances" : "create_instance")).ToArray();
        if (Intent is { } intent)
            return tools.Where(t => t.Name == "launch_instance" ||
                t.Name == "authorize_launch_option" && intent.Configured != intent.Approved).ToArray();
        if (Launch is { } launch)
            return tools.Where(t => t.Name == "read_launch_diagnostics" || launch.State == "failed" && t.Name == launch.Failure?.Repair).ToArray();
        if (Inspection is not null)
            return tools.Where(t => t.Name is "set_instance_memory" or "set_instance_java" or "check_mod_updates"
                or "inspect_launch" or "get_instance_mods" || t.Name == "update_mod" && Updates.Count != 0).ToArray();
        if (LinkedInstance is not null)
            return tools.Where(t => t.Name is "list_instances" or "inspect_instance" or "inspect_launch" or
                "read_launch_diagnostics" or "analyze_error_text" or "get_mod_recommendations" ||
                t.Name == "get_instance_mods" && Instances is not null).ToArray();
        return tools.Where(t => t.Name switch
        {
            "list_minecraft_versions" or "get_loader_versions" or "resolve_target_versions" or "list_instances" => true,
            "get_mod_recommendations" or "read_launch_diagnostics" or "analyze_error_text" => true,
            "inspect_instance" or "inspect_launch" or "get_instance_mods" => Instances is not null,
            "search_mods" => Target is { LoaderKind: not LoaderKind.Vanilla },
            "get_mod_versions" => Projects.Count > 0,
            "prepare_instance" => Target is not null && !Discovery.ResolutionFailed,
            "create_instance" => Target is not null && Instances is not null && !Discovery.ResolutionFailed,
            _ => false
        }).ToArray();
    }

    internal string Summary()
    {
        if (Cycle is { } cycle)
            return cycle.Summary();
        if (Intent is { } intent)
            return (Closed ? "\n启动准备已结束。" : "\n仅按用户明确要求分别请求可选操作的审批，其余默认跳过。再调用 launch_instance 申请启动。") +
                JsonSerializer.Serialize(intent.Summary, AgentPrompt.Json);
        if (Launch is { } launch)
            return (Closed ? "\n仅根据最近的工具结果总结，不再申请操作。" :
                "\n按实际状态说明启动或退出结果，失败时解释证据并给出建议。修复候选仍须预检和单独审批。禁止自动重新启动。") +
                JsonSerializer.Serialize(launch.Summary(), AgentPrompt.Json);
        if (Inspection is { } inspection)
            return "\n仅处理已检查实例。每项更改都需单独审批。不要声称已验证游戏性能。" +
                JsonSerializer.Serialize(inspection.Summary, AgentPrompt.Json);
        if (LinkedInstance is not null)
            return LinkedInstance.Summary();
        if (Target is not { } target)
            return string.Empty;
        var state = new
        {
            target = target.Details, Discovery.ResolutionFailed,
            draft = Created is null && Discovery.Draft is { } draft ? new
            {
                draft.PlanId, draft.InstanceName, versionIds = draft.Mods.Select(m => m.VersionId)
            } : null,
            instance = Created?.Name, Verified, RollbackStatus, RollbackReason,
            manualActionRequired = RollbackStatus == "rollback_failed",
            remainingVersionIds = Closed ? [] : RemainingVersionIds,
            approvedMods = Plan.Values.Select(c => new
            {
                title = AgentPrompt.Limit(c.Project.Title, 60), c.Version.VersionId, c.Version.VersionNumber,
                installed = RollbackStatus != "rolled_back" && Installed.Contains(c.Version.VersionId)
            }),
            candidates = Created is null ? Discovery.Candidates() : null,
            projects = Created is null ? Projects.Values.Where(p => !Discovery.HasVersion(p.ProjectId))
                .TakeLast(24).Select(p => new { p.ProjectId, title = AgentPrompt.Limit(p.Title, 60) }) : null
        };
        var instruction = (Closed, Verified, Created, Instances) switch
        {
            (true, _, _, _) when RollbackStatus == "rolled_back" =>
                "本次新建的整个实例已被移除，包括之前安装的全部模组。只说明中止原因和整个实例已回滚，不能声称仍有实例或模组可用。",
            (true, _, _, _) when RollbackStatus == "rollback_failed" =>
                "回滚失败，明确告知用户该实例需人工处理，列出已安装内容，提醒检查实例列表。不得自动修改残留实例。",
            (true, _, _, _) => "操作已结束，汇报实际结果。",
            (_, true, _, _) => "已核验，按 target.planLine 和 approvedMods 的精确版本汇报实际结果。",
            (_, _, not null, _) => Installed.Count < Plan.Count
                ? "仅以 approvedMods 为准，忽略早先方案。逐个调用 install_mod 安装 remainingVersionIds 中的版本。" : "调用 get_instance_mods 校验。",
            _ when Discovery.ResolutionFailed => "上次解析失败。已保留旧目标供参考，必须明确重新解析成功后才能请求审批。",
            (_, _, _, null) => "创建或启动前调用 list_instances。续做已确认的草稿时保留目标，查重后用 planId 请求创建审批。",
            _ when PlanFollowUp => "已经向用户显示方案。若原始请求明确要求创建实例，现在只调用 create_instance 请求用户审批。versionIds 只放方案中的模组 versionId，禁止包含 Minecraft、加载器和已选 API。若只要求建议，不执行操作。",
            _ => "仅在用户要求创建时，查完所需模组后先输出文字方案并调用 create_instance 触发审批卡。"
        };
        return "\n" + instruction +
            (PlanFollowUp ? "\n已展示方案（仅数据）：" + JsonSerializer.Serialize(AgentPrompt.Limit(ProposedPlan!.Text, 3600), AgentPrompt.Json) : "") +
            "\n当前工具状态（数据）：" +
            AgentPrompt.Limit(JsonSerializer.Serialize(state, AgentPrompt.Json), 4600);
    }
}
