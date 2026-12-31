/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

public sealed class InstancePlanService(TargetVersionCatalog targets, IResourceCatalogService catalog, ISettingsService settings)
{
    internal async Task<ToolPreview?> PrepareAsync(JsonElement args, AgentToolContext context, bool write, CancellationToken ct)
    {
        var discovery = context.Build.Discovery;
        var target = AgentTool.Target(context);
        if (discovery.ResolutionFailed)
            throw new ToolException("resolve_target_versions_first", new { reason = "last_resolution_failed", target.TargetId });
        if (write && context.Instances is null)
            throw new ToolException("list_instances_first", new { recovery = "list_instances" });
        if (args.TryGetProperty("targetId", out var handle) && handle.GetString() != target.TargetId)
            throw new ToolException("target_changed", new { expected = handle.GetString(), actual = target.TargetId });

        var draft = discovery.Draft;
        var resume = args.TryGetProperty("planId", out var planId);
        if (resume && (draft is null || !Guid.TryParse(planId.GetString(), out var requested) || requested != draft.PlanId))
            throw new ToolException("plan_changed", new { expected = planId.GetString(), actual = draft?.PlanId,
                recovery = "prepare_instance" });
        var name = args.TryGetProperty("instanceName", out var field) ? field.GetString()! :
            resume ? draft!.InstanceName : throw new ToolException("missing_arguments");
        var ids = args.TryGetProperty("versionIds", out var versions)
            ? versions.EnumerateArray().Select(id => id.GetString()!).ToArray()
            : resume ? draft!.Mods.Select(m => m.VersionId).ToArray() : throw new ToolException("missing_arguments");
        if (!VersionDirectoryName.IsSafeDirectoryName(name))
            throw new ToolException("invalid_instance_name");
        if (write)
            CheckName(context.Instances!, name);
        var matches = draft is not null && draft.InstanceName == name &&
            draft.Mods.Select(m => m.VersionId).SequenceEqual(ids);
        if (resume && !matches)
            throw new ToolException("plan_changed", new { draft!.InstanceName, versionIds = draft.Mods.Select(m => m.VersionId) });

        // Transitional support for old clients that supplied neither a target nor a draft handle.
        // A structured selection always goes straight to the host-generated approval card.
        var legacy = write && handle.ValueKind == JsonValueKind.Undefined && !matches;
        if (legacy && context.Build.ProposedPlan is null)
            throw new ToolException("present_visible_plan_first", new { reason = "missing_target_handle",
                target.TargetId, recovery = "create_instance with targetId" });

        if (discovery.RestoredTarget)
            await ValidateTargetAsync(context, target, ct);
        if (await targets.ValidateAsync(target, ct) is { } issue)
        {
            context.Build.PendingIssue = issue;
            throw new ToolException(issue.Split('\n')[0]);
        }
        var planned = new List<ModChoice>();
        foreach (var id in ids)
            planned.Add(await ChoiceAsync(context, target, id, ct));
        if (legacy && context.Build.ProposedPlan is { } visible)
        {
            var missing = planned.Where(c => !VisiblePlanMatcher.ContainsLabel(visible.Text, c.Label) &&
                !VisiblePlanMatcher.ContainsLabel(visible.Text, $"{c.Project.Title} {c.Version.VersionId} {c.Version.VersionNumber}"))
                .Select(c => c.Label).ToArray();
            if (!visible.Text.Contains(name, StringComparison.OrdinalIgnoreCase) || missing.Length > 0)
                throw new ToolException("present_visible_plan_first", new
                {
                    reason = missing.Length > 0 ? "plan_missing_mod_label" : "plan_missing_instance_name",
                    missing, instanceName = name, target.TargetId, recovery = "create_instance with targetId"
                });
        }
        if (planned.Select(c => c.Project.ProjectId).Distinct().Count() != planned.Count ||
            planned.Select(c => c.Version.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != planned.Count)
            throw new ToolException("duplicate_mod");
        if (planned.Any(c => target.IsFabricApi(c.Project)))
            throw new ToolException("select_fabric_api_in_target");
        if (target.Api is null && planned.Any(c => c.Version.RequiredDependencies.Any(d => target.IsFabricApi(d.Project))))
            throw new ToolException("fabric_api_disabled");
        ValidateSelectedDependencies(target, planned);

        var build = PreparedBuild.Create(target, name, [.. planned], await settings.LoadAsync(ct),
            matches && write ? draft!.PlanId : null);
        if (matches && write)
            build.Validate(draft!, target);
        context.Build.Request.CheckPlan(build.Snapshot);
        var omitted = context.Build.Retained.Where(m => !planned.Any(c => c.Project.ProjectId == m.ProjectId)).ToArray();
        if (omitted.Length > 0)
        {
            context.Build.PendingIssue = "omitted_mods\n" + string.Join(", ", omitted.Select(m => m.Title));
            throw new ToolException("omitted_mods", new
            {
                missing = omitted.Select(m => new { m.ProjectId, m.Title }),
                recovery = "Verify the missing projects with get_mod_versions and include them in the revised plan."
            });
        }
        context.Build.PendingIssue = null;
        context.Build.Prepared = build;
        discovery.Draft = build.Snapshot;
        return build.Preview();
    }

    internal static void ValidateSelectedDependencies(ResolvedTarget target, IReadOnlyList<ModChoice> planned)
    {
        foreach (var choice in planned)
        foreach (var dependency in choice.Version.RequiredDependencies)
        {
            if (string.IsNullOrEmpty(dependency.VersionId))
                continue;

            var selected = target.IsFabricApi(dependency.Project)
                ? target.Api?.VersionId
                : planned.FirstOrDefault(c => !string.IsNullOrEmpty(dependency.Project.ProjectId) &&
                    c.Project.ProjectId == dependency.Project.ProjectId)?.Version.VersionId;
            if (selected is not null && selected != dependency.VersionId)
                throw new ToolException("dependency_version_conflict", new
                {
                    versionId = choice.Version.VersionId, projectId = dependency.Project.ProjectId,
                    requiredVersionId = dependency.VersionId, selectedVersionId = selected
                });
        }
    }

    internal static void CheckName(IReadOnlyList<GameInstance> instances, string name)
    {
        if (instances.Any(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(i.VersionName, name, StringComparison.OrdinalIgnoreCase)))
            throw new ToolException("duplicate_instance");
    }

    private async Task ValidateTargetAsync(AgentToolContext context, ResolvedTarget target, CancellationToken ct)
    {
        var provider = targets.Provider(target.LoaderKind.ToString().ToLowerInvariant());
        var valid = (await targets.GamesAsync(context, ct)).Any(g => g.Name == target.Minecraft) &&
            (target.LoaderKind == LoaderKind.Vanilla ? target.LoaderVersion is null :
                (await targets.LoadersAsync(context, target.Minecraft, provider, ct)).Any(l => l.Version == target.LoaderVersion)) &&
            (target.Api is null || target.LoaderKind == LoaderKind.Fabric &&
                (await targets.ApisAsync(context, target.Minecraft, ct)).Any(a =>
                    a.VersionId == target.Api.VersionId && a.VersionNumber == target.Api.VersionNumber));
        if (!valid)
        {
            context.Build.Discovery.ResolutionFailed = true;
            throw new ToolException("target_changed", new { expected = target.Details, recovery = "resolve_target_versions" });
        }
        context.Build.Discovery.RestoredTarget = false;
    }

    private async Task<ModChoice> ChoiceAsync(AgentToolContext context, ResolvedTarget target, string id, CancellationToken ct)
    {
        if (context.Build.Choices.TryGetValue(id, out var choice))
            return choice;
        var discovery = context.Build.Discovery;
        if (!discovery.Historical.TryGetValue(id, out var hint))
            throw new ToolException("unknown_version", new
            {
                versionId = id, target.TargetId, approvalRequested = false,
                reason = discovery.TargetChanged && !discovery.HasAnyVersions ? "target_changed_choices_cleared" :
                    discovery.HasAnyVersions ? "version_not_in_candidates" : "no_versions_for_target",
                recovery = context.Build.Projects.Count == 0 ? "search_mods then get_mod_versions" : "get_mod_versions",
                candidates = discovery.Candidates().Take(12).Select(c => new { c.ProjectId, c.VersionId })
            });

        var project = await ModVersionsTool.ProjectAsync(catalog, context, hint.ProjectId, ct);
        var versions = await ModVersionsTool.CompatibleAsync(catalog, target, project, ct);
        var current = versions.SingleOrDefault(v => v.VersionId == id);
        if (current is null || current.VersionNumber != hint.VersionNumber)
            throw new ToolException("version_changed", new { hint.ProjectId, versionId = id,
                expected = hint.VersionNumber, actual = current?.VersionNumber, recovery = "get_mod_versions" });
        return context.Build.Choices[id] = new(project, current);
    }
}
