/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.RegularExpressions;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

// Historical selections are hints for fresh discovery. They never restore a grant.
internal static class BuildPlanContinuity
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Unchanged = new(
        @"(?:其他|其余|剩余)(?:的)?(?:需求|模组|内容|配置|方案|部分)?(?:都)?(?:保持)?(?:不变|照旧|一样)|(?:keep|leave) (?:everything|the rest)(?: else)? (?:the same|unchanged|as is)", Options);
    private static readonly Regex RemovalStart = new(
        @"^(?:请|帮我)?(?:去掉|移除|删除|删掉|不要|不装)(.+?)(?:了)?$|^(?:please )?(?:remove|exclude) (.+)$", Options);
    private static readonly Regex RemovalEnd = new(
        @"^(.+?)(?:就|也|先)?(?:不要了|不需要了|去掉|移除|删除|删掉)$", Options);
    private static readonly Regex Clauses = new(@"[，。；,;！？!?\r\n]+", Options);
    private static readonly Regex Names = new(@"以及|、|和|及|\s+and\s+", Options);
    private static readonly Regex NonName = new(@"[^\p{L}\p{N}]+", Options);

    internal static IReadOnlyList<PlannedMod> Retained(ChatSession session, string userText)
    {
        if (!Unchanged.IsMatch(userText))
            return [];

        InstancePlan? plan = null;
        foreach (var message in session.Messages.Reverse())
        {
            if (message.Parts.Any(p => p.Kind is ChatPartKind.Verification or ChatPartKind.Rollback))
                break;
            if (message.Role != ChatRole.Tool ||
                !message.Parts.Any(p => p.Kind == ChatPartKind.Approval && p.Approval == ApprovalDecision.Rejected))
                continue;
            plan = message.Parts.Where(p => p.Kind == ChatPartKind.ToolExecution)
                .Select(p => p.Tool)
                .Where(t => t is { Name: "create_instance", Stage: ToolStage.Rejected, RequiresApproval: true })
                .Select(t => t!.Preview?.Plan)
                .FirstOrDefault(p => p is not null && PreparedBuild.IsValid(p));
            if (plan is not null)
                break;
        }
        if (plan is null)
            return [];
        return Remaining(plan, userText) ?? [];
    }

    internal static IReadOnlyList<PlannedMod>? Remaining(InstancePlan plan, string userText)
    {
        var removed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var clause in Clauses.Split(userText).Select(c => c.Trim()))
        {
            var match = RemovalStart.Match(clause);
            string name;
            if (match.Success)
                name = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            else if ((match = RemovalEnd.Match(clause)).Success)
                name = match.Groups[1].Value;
            else
                continue;

            foreach (var item in Names.Split(name))
            {
                var key = Normalize(item);
                if (key.Length == 0)
                    return null;
                var matches = plan.Mods.Where(m => Normalize(m.Title) == key || Normalize(m.ProjectId) == key ||
                    key == "小地图" && Normalize(m.Title).Contains("minimap", StringComparison.OrdinalIgnoreCase)).ToArray();
                // An ambiguous or unknown removal makes the whole hint unsafe to reuse.
                if (matches.Length != 1)
                    return null;
                removed.Add(matches[0].ProjectId);
            }
        }
        return plan.Mods.Where(m => !removed.Contains(m.ProjectId)).DistinctBy(m => m.ProjectId).ToArray();
    }

    private static string Normalize(string name) => NonName.Replace(name.Trim(), "").ToLowerInvariant();
}
