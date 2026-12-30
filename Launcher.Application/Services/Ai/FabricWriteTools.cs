/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

public sealed class PrepareInstanceTool(InstancePlanService plans)
    : AgentTool("prepare_instance",
        "For advice only, save a read-only draft for later approval. Do not request approval. Pass active targetId, instanceName and selected mod versionIds.",
        false, Text("targetId"), Text("instanceName"), VersionIds())
{
    public override Task<ToolPreview?> PrepareAsync(JsonElement args, AgentToolContext context, CancellationToken ct) =>
        plans.PrepareAsync(args, context, false, ct);

    public override Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var plan = context.Build.Prepared!.Snapshot;
        return Task.FromResult(ToolResult.Success(new
        {
            plan.PlanId, plan.Hash, plan.TargetId, plan.InstanceName, plan.Scope,
            mods = plan.Mods.Select(m => new { m.ProjectId, m.VersionId, m.Title, m.VersionNumber })
        }));
    }
}

public sealed class CreateInstanceTool(IGameInstanceService instances, ISettingsService settings, IModService mods,
    InstancePlanService plans)
    : AgentTool("create_instance",
        "After list_instances, request approval for a NEW instance. Pass planId alone to resume a draft, or " +
        "targetId + instanceName + versionIds from get_mod_versions. Exclude Minecraft, loader and bundled API. " +
        "Show the name, planLine, mods, versions and omissions with this call. One approval covers only this build. The launcher installs and verifies it automatically. " +
        "Preflight failures are not rejection. Follow details.recovery. Never change pins to bypass conflicts.",
        true, Text("planId", optional: true), Text("targetId", optional: true),
        Text("instanceName", optional: true), VersionIds(optional: true))
{
    public override Task<ToolPreview?> PrepareAsync(JsonElement args, AgentToolContext context, CancellationToken ct) =>
        plans.PrepareAsync(args, context, true, ct);

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var prefs = await settings.LoadAsync(cancellationToken);
        var build = context.Build.RequireGrant(prefs);
        if (context.Build.Created is not null)
            throw new ToolException("instance_already_created");
        var preview = build.Snapshot;
        var target = Target(context);
        var root = prefs.MinecraftDirectory;
        InstancePlanService.CheckName(await instances.GetStoredInstancesAsync(prefs, cancellationToken), preview.InstanceName);
        var instance = await instances.CreateInstanceAsync(target.Minecraft, target.LoaderKind, target.LoaderVersion,
            preview.InstanceName, new InlineProgress<LauncherProgress>(p => progress.Report(new(ToolStage.Installing, p.Percent))),
            cancellationToken, prefs.DownloadSourcePreference, prefs.DownloadSpeedLimitMbPerSecond,
            installFabricApi: target.Api is not null, fabricApiVersionId: target.Api?.VersionId,
            expectedMinecraftDirectory: root);

        // Only the instance returned by this call can be rolled back. Never resolve a deletion by model-provided name.
        context.Build.Created = instance;
        context.Build.InspectPartialEffect = () => Task.FromResult(new ToolEffect(instance.Name, []));
        context.Build.Rollback = async () =>
        {
            await EnsureCurrentAsync(instances, settings, instance, CancellationToken.None);
            return await instances.DeleteInstanceAsync(instance, CancellationToken.None);
        };
        if (instance.Name != preview.InstanceName || instance.MinecraftVersion != preview.Minecraft ||
            instance.Loader != preview.LoaderKind || instance.LoaderVersion != preview.LoaderVersion)
            throw new ToolException("instance_changed");
        var initial = await mods.GetModsAsync(instance, cancellationToken);
        context.Build.ExpectedFiles.UnionWith(initial.Where(m => m.IsEnabled).Select(m => m.FileName));
        if (target.Api is not null && context.Build.ExpectedFiles.Count == 0)
            throw new ToolException("fabric_api_missing");

        return ToolResult.Success(new
        {
            created = instance.Name, preview.PlanId, preview.Hash, target = target.Details,
            files = context.Build.ExpectedFiles, pending = context.Build.RemainingVersionIds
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
        var choice = context.Build.ApprovedMod(name, versionId);
        return new(name, Mod: choice.Project.Title, Version: choice.Version.VersionNumber,
            Size: choice.Version.ExpectedFileSize, Plan: context.Build.Approved!.Snapshot);
    }

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var preview = Preview(args, context);
        var instance = context.Build.Created!;
        var build = context.Build.RequireGrant(await settings.LoadAsync(cancellationToken));
        var version = build.Choices[Field(args, "versionId")].Version;
        await EnsureCurrentAsync(instances, settings, instance, cancellationToken);
        var before = await mods.GetModsAsync(instance, cancellationToken);
        var present = before.Where(m => m.IsEnabled).Select(m => m.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ToolEffect Effect(IEnumerable<LocalMod> added) => new(instance.Name,
            added.Select(m => m.FileName.Equals(version.FileName, StringComparison.OrdinalIgnoreCase)
                ? $"{preview.Mod} {preview.Version}" : $"{m.Name} {m.Version} ({m.FileName})").ToArray());

        // A dependency can succeed before the requested mod fails. Observe the actual delta before rollback.
        context.Build.InspectPartialEffect = async () =>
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
                : context.Build.Plan.Values.FirstOrDefault(c => c.Project.ProjectId == project.ProjectId)?.Version.VersionId;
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
        context.Build.ExpectedFiles.UnionWith(added.Select(m => m.FileName));
        context.Build.Installed.Add(version.VersionId);
        var automatic = added.Where(m => !m.FileName.Equals(version.FileName, StringComparison.OrdinalIgnoreCase))
            .Select(m => new { m.Name, m.Version, m.FileName }).ToArray();
        return ToolResult.Success(new
        {
            instance = instance.Name, installed = preview.Mod, version.VersionNumber, version.FileName,
            alreadyPresent = existing, dependencies = automatic, pending = context.Build.RemainingVersionIds
        }, Effect(added));
    }
}
