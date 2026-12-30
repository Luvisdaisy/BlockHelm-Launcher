/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

public sealed class DisableRepairModTool(IModService mods, IRepairBoundary boundary, InstanceActivityCoordinator activity)
    : ChangeRepairModTool("disable_mod", "Disable one installed jar by its exact fileName.", mods, boundary, activity);

public sealed class RemoveRepairModTool(IModService mods, IRepairBoundary boundary, InstanceActivityCoordinator activity)
    : ChangeRepairModTool("remove_mod", "Remove an installed jar by exact fileName, retaining a .removed backup. Prefer disable.",
        mods, boundary, activity);

public abstract class ChangeRepairModTool(string name, string description, IModService mods,
    IRepairBoundary boundary, InstanceActivityCoordinator activity) : AgentTool(name, description, true, Text("fileName"))
{
    private async Task<(LocalMod Mod, string Hash, ToolPreview Preview)> ResolveAsync(
        JsonElement args, AgentToolContext context, CancellationToken ct)
    {
        var instance = context.Instances!.Single();
        var file = Field(args, "fileName");
        if (context.RepairState.Cycle is null || !VersionDirectoryName.IsSafeDirectoryName(file))
            throw new ToolException("invalid_mod_target");
        var mod = (await mods.GetModsAsync(instance, ct)).SingleOrDefault(m => m.FileName == file);
        if (mod is null || (Name == "disable_mod" && !mod.IsEnabled))
            throw new ToolException("unknown_mod");
        return (mod, await boundary.FingerprintAsync(instance, mod, ct),
            new(instance.Name, Mod: file, Version: mod.Version, Size: mod.SizeBytes));
    }

    public override async Task<ToolPreview?> PrepareAsync(JsonElement args, AgentToolContext context, CancellationToken ct)
    {
        var target = await ResolveAsync(args, context, ct);
        context.RepairState.Cycle!.ModFingerprint = target.Hash;
        return target.Preview;
    }

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var preview = context.ConsumeApproval(this);
        var instance = context.Instances!.Single();
        using var lease = activity.EnterCleanup(instance.InstanceDirectory);
        var target = await ResolveAsync(args, context, cancellationToken);
        if (preview != target.Preview || context.RepairState.Cycle!.ModFingerprint != target.Hash)
            throw new ToolException("mod_changed");
        cancellationToken.ThrowIfCancellationRequested();
        if (Name == "disable_mod")
            await mods.SetEnabledAsync(target.Mod, false, cancellationToken);
        else
            boundary.Remove(instance, target.Mod);
        return ToolResult.Success(new { preview.Mod, action = Name }, new(instance.Name, [preview.Mod!]));
    }
}

public sealed class AddRepairModTool(IResourceCatalogService catalog, IModService mods, InstanceActivityCoordinator activity)
    : AgentTool("add_repair_mod", "Add one compatible Modrinth release, including a required dependency. " +
        "Use a known project slug, optionally an exact versionId. Never provide a path or URL.", true,
        Text("slug"), Text("versionId", optional: true))
{
    private async Task<RepairPlan> ResolveAsync(JsonElement args, AgentToolContext context, CancellationToken ct)
    {
        var instance = context.Instances!.Single();
        var slug = Field(args, "slug");
        var id = Optional(args, "versionId");
        if (context.RepairState.Cycle is null || instance.Loader == LoaderKind.Vanilla ||
            slug.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ToolException("invalid_mod_target");
        var project = await catalog.GetProjectAsync(new(ResourceProjectKind.Mod, ResourceProjectSource.Modrinth, slug), ct);
        if (project is not { Kind: ResourceProjectKind.Mod, Source: ResourceProjectSource.Modrinth } ||
            project.Slug != slug || string.IsNullOrWhiteSpace(project.ProjectId))
            throw new ToolException("dependency_unverified");
        var versions = await ModVersionsTool.CompatibleAsync(catalog,
            new("", instance.MinecraftVersion, instance.Loader, instance.LoaderVersion, null), project, ct);
        var version = versions.FirstOrDefault(v => (id is null || id == v.VersionId) && v.VersionType == "release" &&
            VersionDirectoryName.IsSafeDirectoryName(v.FileName) && v.FileHashes.Any(h =>
                h.Algorithm == ResourceFileHashAlgorithm.Sha512 && h.Value.Length == 128 && h.Value.All(Uri.IsHexDigit)))
            ?? throw new ToolException("no_verified_dependency_version");
        if ((await mods.GetModsAsync(instance, ct)).Any(m => m.ProjectReference?.ProjectId == project.ProjectId ||
            string.Equals(m.FileName, version.FileName, StringComparison.OrdinalIgnoreCase)) ||
            await catalog.ProjectVersionInstallExistsAsync(version, instance, ct))
            throw new ToolException("dependency_already_present");
        return new(new(instance.Name, Mod: $"{project.Title} ({project.ProjectId}/{version.VersionId})",
            Version: version.VersionNumber, Size: version.ExpectedFileSize),
            PreparedBuild.Digest(new { version.FileName, version.FileHashes, version.PrimaryDownloadUrl, version.FallbackDownloadUrls }),
            version.VersionId, Mod: version);
    }

    public override async Task<ToolPreview?> PrepareAsync(JsonElement args, AgentToolContext context, CancellationToken ct)
    {
        context.RepairState.Plan = await ResolveAsync(args, context, ct);
        return context.RepairState.Plan.Preview;
    }

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var preview = context.ConsumeApproval(this);
        var instance = context.Instances!.Single();
        using var lease = activity.EnterCleanup(instance.InstanceDirectory);
        var plan = await ResolveAsync(args, context, cancellationToken);
        if (preview != plan.Preview || context.RepairState.Plan?.Fingerprint != plan.Fingerprint)
            throw new ToolException("repair_plan_changed");
        await catalog.InstallProjectVersionAsync(plan.Mod!, instance, cancellationToken);
        return ToolResult.Success(new { plan.VersionId }, new(instance.Name, [plan.Mod!.FileName]));
    }
}
