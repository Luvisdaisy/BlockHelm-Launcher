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
    : FabricTool("create_instance",
        "After presenting a visible plan, create a NEW instance with the resolved versions and Fabric API. " +
        "versionIds contains ONLY mod latestCompatibleId values from get_mod_versions. Exclude Minecraft, Loader and API. " +
        "This function requests approval and waits for the user.",
        true, "instanceName", "versionIds")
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
        if (!context.ProposedPlan.Contains(name, StringComparison.OrdinalIgnoreCase) || !context.HasVersions(context.ProposedPlan))
            throw new ToolException("present_visible_plan_first");

        var planned = Choices(args, context);
        if (planned.Any(c => !context.ProposedPlan.Contains(c.Project.Title, StringComparison.OrdinalIgnoreCase)))
            throw new ToolException("present_visible_plan_first");
        if (planned.Select(c => c.Project.ProjectId).Distinct().Count() != planned.Length ||
            planned.Select(c => c.Version.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != planned.Length)
            throw new ToolException("duplicate_mod");
        return new(name, target.Minecraft, target.Loader, target.Api.VersionNumber,
            PlannedMods: planned.Select(c => $"{c.Project.Title} {c.Version.VersionNumber}").ToArray());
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
        var instance = await instances.CreateInstanceAsync(target.Minecraft, LoaderKind.Fabric, target.Loader,
            preview.InstanceName, new InlineProgress<LauncherProgress>(p => progress.Report(new(ToolStage.Installing, p.Percent))),
            cancellationToken, prefs.DownloadSourcePreference, prefs.DownloadSpeedLimitMbPerSecond,
            installFabricApi: true, fabricApiVersionId: target.Api.VersionId);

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
        if (context.ExpectedFiles.Count == 0)
            throw new ToolException("fabric_api_missing");

        return ToolResult.Success(new
        {
            created = instance.Name, target.Minecraft, target.Loader, fabricApi = target.Api.VersionNumber,
            files = context.ExpectedFiles, pending = context.RemainingVersionIds
        }, new(instance.Name, initial.Select(m => $"{m.FileName} {target.Api.VersionNumber}").ToArray()));
    }
}

public sealed class InstallModTool(IGameInstanceService instances, ISettingsService settings, IModService mods,
    IResourceCatalogService catalog, IResourceDependencyPlanningService dependencies)
    : FabricTool("install_mod",
        "Install one planned versionId on the instance just created. Required dependencies are added automatically.",
        true, "instanceName", "versionId")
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
        if (plan.MissingDependencies.Count > 0)
        {
            await EnsureCurrentAsync(instances, settings, instance, cancellationToken);
            await dependencies.InstallRequiredDependenciesAsync(plan.MissingDependencies, instance,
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
