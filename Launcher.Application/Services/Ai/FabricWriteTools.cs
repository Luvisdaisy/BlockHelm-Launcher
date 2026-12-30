/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

public sealed class CreateInstanceTool(IGameInstanceService instances, ISettingsService settings, IModService mods)
    : AgentTool("create_instance",
        "Present the active planLine on its own line, instance name and each mod title + exact version number, " +
        "then request approval for a NEW instance. versionIds contains only selected mod IDs from get_mod_versions. " +
        "Exclude Minecraft, loader and bundled API.",
        true, Text("instanceName"), new ToolField("versionIds",
            new { type = "array", items = new { type = "string" }, maxItems = 32, uniqueItems = true }))
{
    public override ToolPreview Preview(JsonElement args, AgentToolContext context)
    {
        var target = Target(context);
        var name = Field(args, "instanceName");
        if (!VersionDirectoryName.IsSafeDirectoryName(name))
            throw new ToolException("invalid_instance_name");
        if (context.Created is not null)
            throw new ToolException("instance_already_created");
        if (context.Instances is null)
            throw new ToolException("list_instances_first");
        if (context.Instances.Any(instance => string.Equals(instance.Name, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(instance.VersionName, name, StringComparison.OrdinalIgnoreCase)))
            throw new ToolException("duplicate_instance");
        if (context.ProposedPlan is not { } plan)
            throw new ToolException("present_visible_plan_first", new { reason = "plan_not_presented" });
        if (plan.TargetId != target.TargetId || !context.HasVersions(plan.Text))
            throw new ToolException("present_visible_plan_first",
                new { reason = "plan_target_line_missing", expectedPlanLine = target.PlanLine });
        if (!plan.Text.Contains(name, StringComparison.OrdinalIgnoreCase))
            throw new ToolException("present_visible_plan_first",
                new { reason = "plan_missing_instance_name", instanceName = name });

        var planned = Choices(args, context);
        var missing = planned.Where(c => !VisiblePlanMatcher.ContainsLabel(plan.Text, c.Label))
            .Select(c => c.Label).ToArray();
        if (missing.Length > 0)
            throw new ToolException("present_visible_plan_first",
                new { reason = "plan_missing_mod_label", missing });
        if (planned.Select(c => c.Project.ProjectId).Distinct().Count() != planned.Length ||
            planned.Select(c => c.Version.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != planned.Length)
            throw new ToolException("duplicate_mod");
        if (planned.Any(c => target.IsFabricApi(c.Project)))
            throw new ToolException("select_fabric_api_in_target");
        if (target.Api is null && planned.Any(c => c.Version.RequiredDependencies.Any(d => target.IsFabricApi(d.Project))))
            throw new ToolException("fabric_api_disabled");
        return new(name, target.Minecraft, target.LoaderVersion, target.Api?.VersionNumber,
            PlannedMods: planned.Select(c => c.Label).ToArray(), LoaderKind: target.LoaderKind);
    }

    private static ModChoice[] Choices(JsonElement args, AgentToolContext context) =>
        args.GetProperty("versionIds").EnumerateArray().Select(id =>
            context.Choices.TryGetValue(id.GetString()!, out var choice) ? choice
                : throw new ToolException("unknown_version")).ToArray();

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var preview = Preview(args, context);
        var target = Target(context);
        var prefs = await settings.LoadAsync(cancellationToken);
        var instance = await instances.CreateInstanceAsync(target.Minecraft, target.LoaderKind, target.LoaderVersion,
            preview.InstanceName, new InlineProgress<LauncherProgress>(p => progress.Report(new(ToolStage.Installing, p.Percent))),
            cancellationToken, prefs.DownloadSourcePreference, prefs.DownloadSpeedLimitMbPerSecond,
            installFabricApi: target.Api is not null, fabricApiVersionId: target.Api?.VersionId);

        // Only the instance returned by this call can be rolled back. Never resolve a deletion by model-provided name.
        context.Created = instance;
        context.InspectPartialEffect = () => Task.FromResult(new ToolEffect(instance.Name, []));
        context.Rollback = async () =>
        {
            await EnsureCurrentAsync(instances, settings, instance, CancellationToken.None);
            return await instances.DeleteInstanceAsync(instance, CancellationToken.None);
        };
        foreach (var choice in Choices(args, context))
            context.Plan.Add(choice.Version.VersionId, choice);
        var initial = await mods.GetModsAsync(instance, cancellationToken);
        context.ExpectedFiles.UnionWith(initial.Where(m => m.IsEnabled).Select(m => m.FileName));
        if (target.Api is not null && context.ExpectedFiles.Count == 0)
            throw new ToolException("fabric_api_missing");

        return ToolResult.Success(new
        {
            created = instance.Name, target = target.Details,
            files = context.ExpectedFiles, pending = context.RemainingVersionIds
        }, new(instance.Name, initial.Select(m => target.Api is null
            ? m.FileName : $"{m.FileName} {target.Api.VersionNumber}").ToArray()));
    }
}

public sealed class InstallModTool(IGameInstanceService instances, ISettingsService settings, IModService mods,
    IResourceCatalogService catalog, IResourceDependencyPlanningService dependencies)
    : AgentTool("install_mod",
        "Install one planned versionId on the instance just created. Required dependencies are added automatically.",
        true, Text("instanceName"), Text("versionId"))
{
    public override ToolPreview Preview(JsonElement args, AgentToolContext context)
    {
        var name = Field(args, "instanceName");
        var versionId = Field(args, "versionId");
        if (context.Created is null || context.Created.Name != name || context.Verified)
            throw new ToolException("new_instance_required");
        if (!context.Plan.TryGetValue(versionId, out var choice))
            throw new ToolException("version_not_in_approved_plan");
        if (context.Installed.Contains(versionId))
            throw new ToolException("already_installed");
        return new(name, Mod: choice.Project.Title, Version: choice.Version.VersionNumber,
            Size: choice.Version.ExpectedFileSize);
    }

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var preview = Preview(args, context);
        var instance = context.Created!;
        var version = context.Plan[Field(args, "versionId")].Version;
        await EnsureCurrentAsync(instances, settings, instance, cancellationToken);
        var before = await mods.GetModsAsync(instance, cancellationToken);
        var present = before.Where(m => m.IsEnabled).Select(m => m.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ToolEffect Effect(IEnumerable<LocalMod> added) => new(instance.Name,
            added.Select(m => m.FileName.Equals(version.FileName, StringComparison.OrdinalIgnoreCase)
                ? $"{preview.Mod} {preview.Version}" : $"{m.Name} {m.Version} ({m.FileName})").ToArray());

        // A dependency can succeed before the requested mod fails. Observe the actual delta before rollback.
        context.InspectPartialEffect = async () =>
        {
            await EnsureCurrentAsync(instances, settings, instance, CancellationToken.None);
            var current = await mods.GetModsAsync(instance, CancellationToken.None);
            return Effect(current.Where(m => m.IsEnabled && !present.Contains(m.FileName)));
        };

        progress.Report(new(ToolStage.Dependencies));
        var plan = await dependencies.CreatePlanAsync(version, instance, cancellationToken);
        // The general dependency planner can recommend newer releases. An explicitly
        // selected project is already handled by creation or its own approved install.
        var target = Target(context);
        var automaticDependencies = plan.MissingDependencies.Where(candidate =>
        {
            var dependency = candidate.Dependency;
            var project = dependency.Project;
            var selected = target.IsFabricApi(project)
                ? target.Api?.VersionId ?? throw new ToolException("fabric_api_disabled")
                : context.Plan.Values.FirstOrDefault(c => c.Project.ProjectId == project.ProjectId)?.Version.VersionId;
            if (selected is null)
                return true;
            if (!string.IsNullOrEmpty(dependency.VersionId) && dependency.VersionId != selected)
                throw new ToolException("dependency_version_conflict");
            return false;
        }).ToArray();
        if (automaticDependencies.Length > 0)
        {
            await EnsureCurrentAsync(instances, settings, instance, cancellationToken);
            await dependencies.InstallRequiredDependenciesAsync(automaticDependencies, instance,
                cancellationToken: cancellationToken);
        }

        progress.Report(new(ToolStage.Installing));
        await EnsureCurrentAsync(instances, settings, instance, cancellationToken);
        // A previous mod may already have brought in this exact version as a required dependency.
        var existing = present.Contains(version.FileName);
        if (!existing)
            await catalog.InstallProjectVersionAsync(version, instance, cancellationToken);

        progress.Report(new(ToolStage.Verifying));
        var after = await mods.GetModsAsync(instance, cancellationToken);
        var enabled = after.Where(m => m.IsEnabled).ToArray();
        if (!enabled.Any(m => m.FileName.Equals(version.FileName, StringComparison.OrdinalIgnoreCase)))
            throw new ToolException("mod_file_missing");

        var added = enabled.Where(m => !present.Contains(m.FileName)).ToArray();
        // A transitive dependency may have introduced another API file behind the planner.
        if (target.LoaderKind == LoaderKind.Fabric && added.Any(m => m.ModId == "fabric-api"))
            throw new ToolException(target.Api is null ? "fabric_api_disabled" : "fabric_api_version_conflict");
        context.ExpectedFiles.UnionWith(added.Select(m => m.FileName));
        context.Installed.Add(version.VersionId);
        var automatic = added.Where(m => !m.FileName.Equals(version.FileName, StringComparison.OrdinalIgnoreCase))
            .Select(m => new { m.Name, m.Version, m.FileName }).ToArray();
        return ToolResult.Success(new
        {
            instance = instance.Name, installed = preview.Mod, version.VersionNumber, version.FileName,
            alreadyPresent = existing, dependencies = automatic, pending = context.RemainingVersionIds
        }, Effect(added));
    }
}
