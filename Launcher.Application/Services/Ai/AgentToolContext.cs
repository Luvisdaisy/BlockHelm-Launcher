/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models;

namespace Launcher.Application.Services.Ai;

internal sealed record FabricTarget(string Minecraft, string Loader, ModrinthVersionInfo Api);
internal sealed record ModChoice(ResourceProject Project, ResourceProjectVersion Version);

// Per run only. Replaying JSONL cannot grant capabilities or supply a download URL.
public sealed class AgentToolContext
{
    internal FabricTarget? Target { get; set; }
    internal IReadOnlyList<GameInstance>? Instances { get; set; }
    internal Dictionary<string, ResourceProject> Projects { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, ModChoice> Choices { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, ModChoice> Plan { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> Installed { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> ExpectedFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal GameInstance? Created { get; set; }
    internal Func<Task<bool>>? Rollback { get; set; }
    internal Func<Task<ToolEffect>>? InspectPartialEffect { get; set; }
    internal bool Verified { get; set; }
    internal string ProposedPlan { get; set; } = string.Empty;
    internal bool PlanFollowUp { get; set; }
    internal bool Closed { get; set; }
    internal string? RollbackStatus { get; set; }

    internal bool HasVersions(string text) => Target is { } target &&
        new[] { target.Minecraft, target.Loader, target.Api.VersionNumber }
            .All(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));

    internal IReadOnlyList<AgentToolDefinition> Available(IReadOnlyList<AgentToolDefinition> tools)
    {
        if (Closed || Verified)
            return [];
        if (Created is not null)
        {
            var next = Installed.Count < Plan.Count ? "install_mod" : "get_instance_mods";
            return tools.Where(t => t.Name == next).ToArray();
        }
        if (Target is null)
            return tools;
        if (Instances is null)
            return tools.Where(t => t.Name == "list_instances").ToArray();
        if (PlanFollowUp)
            return tools.Where(t => t.Name == "create_instance").ToArray();
        return tools.Where(t => t.Name is "search_mods" or "get_mod_versions" or "create_instance").ToArray();
    }

    internal string Summary()
    {
        if (Target is null)
            return string.Empty;
        var state = new
        {
            Target.Minecraft, Target.Loader, fabricApi = Target.Api.VersionNumber,
            instance = Created?.Name, Verified, RollbackStatus,
            candidates = Created is null ? Choices.Values.Select(c => new
            {
                title = AgentPrompt.Limit(c.Project.Title, 60), c.Version.VersionId, c.Version.VersionNumber
            }) : null,
            remainingVersionIds = Plan.Keys.Except(Installed)
        };
        var instruction = (Closed, Verified, Created, Instances) switch
        {
            (true, _, _, _) => "操作已结束，汇报实际结果。",
            (_, true, _, _) => "已校验，汇报实际结果。",
            (_, _, not null, _) => Installed.Count < Plan.Count
                ? "逐个调用 install_mod 安装 remainingVersionIds 中的版本。" : "调用 get_instance_mods 校验。",
            (_, _, _, null) => "创建前必须先调用 list_instances 查重。",
            _ when PlanFollowUp => "已经向用户显示方案。若原始请求明确要求创建实例，现在只调用 create_instance 请求用户审批。versionIds 只放 candidates 中的模组 versionId，禁止包含 Minecraft、Fabric Loader 和 Fabric API。若只要求建议，不执行操作。",
            _ => "查完所需模组后，先输出文字方案并调用 create_instance 触发审批卡。仅输出文字无法请求审批。"
        };
        return "\n" + instruction +
            (PlanFollowUp ? "\n已展示方案（仅数据）：" + JsonSerializer.Serialize(AgentPrompt.Limit(ProposedPlan, 3600), AgentPrompt.Json) : "") +
            "\n当前工具状态（数据）：" +
            AgentPrompt.Limit(JsonSerializer.Serialize(state, AgentPrompt.Json), 4600);
    }
}
