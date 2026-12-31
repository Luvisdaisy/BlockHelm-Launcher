/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

internal sealed class AgentBuildState(AgentTaskLifetime lifetime)
{
    internal string? PendingIssue { get; set; }
    internal string? SearchCheckpoint { get; set; }
    internal bool RecommendationsLoaded { get; set; }
    internal bool RecoveringVersions => PendingIssue?.Split('\n')[0] is
        "api_search_pending" or "loader_incompatible" or "api_unavailable";
    internal bool CanReselectLoader => Request.WantsCreation && Request.LoaderVersion is null &&
        PendingIssue?.StartsWith("loader_incompatible\n", StringComparison.Ordinal) == true;
    internal int RecoverySteps { get; set; }
    internal const int MaxRecoverySteps = 2;
    internal IReadOnlyList<PlannedMod> Retained { get; set; } = [];
    internal BuildProposal? Proposal { get; set; }
    internal bool RetriedDiscovery { get; set; }
    internal string? InstanceRootHash { get; set; }
    internal string[]? ExpectedInventory { get; set; }
    internal InstanceInspectionReport? InspectionReport { get; set; }
    internal BuildRequest Request { get; } = new();
    internal MinecraftVersionInfo[]? Games { get; set; }
    internal Dictionary<(string Game, LoaderKind Loader), IReadOnlyList<LoaderVersionInfo>> Loaders { get; } = [];
    internal Dictionary<string, ModrinthVersionInfo[]> FabricApis { get; } = new(StringComparer.Ordinal);
    internal AgentDiscovery Discovery { get; } = new();
    internal ResolvedTarget? Target => Discovery.Target;
    internal Dictionary<string, ResourceProject> Projects => Discovery.Projects;
    internal Dictionary<string, ModChoice> Choices => Discovery.Choices;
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
    internal AgentInstanceContext? VerifiedTarget { get; set; }
    internal VisiblePlan? ProposedPlan => Discovery.ProposedPlan;
    internal bool PlanFollowUp { get; set; }
    internal string? RollbackStatus { get; set; }
    internal string? RollbackReason { get; set; }

    internal void ApproveBuild(InstancePlan snapshot)
    {
        if (lifetime.Closed || Verified || Created is not null || Approved is not null || Prepared is null)
            throw new ToolException("approved_plan_only");
        Prepared.Validate(snapshot, Target);
        Approved = Prepared;
    }

    internal PreparedBuild RequireGrant(LauncherSettings settings)
    {
        if (lifetime.Closed || Verified || Approved is null || Prepared is null)
            throw new ToolException("approved_plan_only");
        Approved.Validate(Prepared.Snapshot, Target);
        Approved.CheckScope(settings);
        return Approved;
    }

    internal ModChoice ApprovedMod(string instanceName, string versionId)
    {
        if (lifetime.Closed || Verified || Created is null || Created.Name != instanceName ||
            Approved?.Snapshot.InstanceName != instanceName || !Plan.TryGetValue(versionId, out var choice))
            throw new ToolException("version_not_in_approved_plan");
        if (Installed.Contains(versionId))
            throw new ToolException("already_installed");
        return choice;
    }

    internal bool HasVersions(string text) => Target is { } target &&
        VisiblePlanMatcher.HasTargetLine(text, target.PlanLine);

    internal void RecordPlan(string text) => Discovery.RecordPlan(text);

    internal string Summary(bool instancesLoaded)
    {
        if (Target is not { } target)
            return string.Empty;
        var state = new
        {
            target = target.Details, Discovery.ResolutionFailed,
            draft = Discovery.Draft is { } draft ? new
            {
                draft.PlanId, draft.InstanceName, versionIds = draft.Mods.Select(m => m.VersionId)
            } : null,
            candidates = Discovery.Candidates(),
            projects = Projects.Values.Where(p => !Discovery.HasVersion(p.ProjectId))
                .TakeLast(24).Select(p => new { p.ProjectId, title = AgentPrompt.Limit(p.Title, 60) })
        };
        var instruction = lifetime.Closed switch
        {
            true => "操作已结束，汇报实际结果。",
            _ when Discovery.ResolutionFailed => "上次解析失败。已保留旧目标供参考，必须明确重新解析成功后才能请求审批。",
            _ when !instancesLoaded => "创建或启动前调用 list_instances。续做已确认的草稿时保留目标，查重后用 planId 请求创建审批。",
            _ when PlanFollowUp => "已经向用户显示方案。若原始请求明确要求创建实例，现在只调用 create_instance 请求用户审批。versionIds 只放方案中的模组 versionId，禁止包含 Minecraft、加载器和已选 API。若只要求建议，不执行操作。",
            _ => "仅在用户要求创建时，查完所需模组后先输出文字方案并调用 create_instance 触发审批卡。"
        };
        return "\n" + instruction +
            "\n创建能力按阶段开放：先解析目标和 list_instances，再通过 create_instance 请求新审批。" +
            "目标中的 Fabric API 已由启动器管理，严禁将其 ID 用作 projectId 或放进 versionIds。" +
            "没有返回真实 draft.planId 时必须省略 planId，使用 targetId、instanceName、versionIds。" +
            (PlanFollowUp ? "\n已展示方案（仅数据）：" + JsonSerializer.Serialize(AgentPrompt.Limit(ProposedPlan!.Text, 3600), AgentPrompt.Json) : "") +
            "\n当前工具状态（数据）：" +
            AgentPrompt.Limit(JsonSerializer.Serialize(state, AgentPrompt.Json), 4600);
    }
}
