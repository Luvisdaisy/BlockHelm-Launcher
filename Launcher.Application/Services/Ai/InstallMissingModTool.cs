/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Domain.Models;

namespace Launcher.Application.Services.Ai;

public sealed class InstallMissingModTool(AgentLaunchScope scope, AgentLaunchTracker tracker,
    InstanceActivityCoordinator activity, IModNameLocalizationService names, IResourceCatalogService catalog, IModService mods,
    IRepairBoundary boundary)
    : AgentRepairTool("install_missing_mod", "Resolve a missing dependency from the diagnostic. Enable a uniquely " +
        "matching disabled mod when compatible, or ask to install one verified release. Never replace a mod.",
        scope, tracker, activity)
{
    private protected override async Task<RepairPlan> ResolveAsync(GameInstance instance, LauncherSettings prefs,
        AgentFailure failure, CancellationToken ct)
    {
        var installed = await mods.GetModsAsync(instance, ct);
        if (DisabledRepairDependency.Find(failure, null, installed) is { } disabled)
        {
            boundary.Validate(instance, prefs);
            return await DisabledRepairDependency.PlanAsync(instance, disabled, boundary, ct);
        }
        var missing = failure.Details.Where(d => d.Kind == LaunchFailureDetailKind.MissingDependency).ToArray();
        var id = missing.FirstOrDefault()?.DependencyId ?? missing.FirstOrDefault()?.DependencyName;
        if (instance.Loader == LoaderKind.Vanilla || string.IsNullOrWhiteSpace(id) ||
            missing.Any(d => (d.DependencyId ?? d.DependencyName) != id || d.RequiredVersion is null) ||
            names.FindUniqueModrinthSlug(id) is not { Length: > 0 } slug)
            throw new ToolException("dependency_unverified");
        var project = await catalog.GetProjectAsync(new(ResourceProjectKind.Mod, ResourceProjectSource.Modrinth, slug), ct);
        if (project is not { Kind: ResourceProjectKind.Mod, Source: ResourceProjectSource.Modrinth } ||
            project.Slug != slug || string.IsNullOrWhiteSpace(project.ProjectId))
            throw new ToolException("dependency_unverified");

        var target = new ResolvedTarget("", instance.MinecraftVersion, instance.Loader, instance.LoaderVersion, null);
        var versions = await ModVersionsTool.CompatibleAsync(catalog, target, project, ct);
        var version = versions.FirstOrDefault(v => v.VersionType == "release" &&
            v.FileHashes.Any(h => h.Algorithm == ResourceFileHashAlgorithm.Sha512 && h.Value.Length == 128 &&
                h.Value.All(Uri.IsHexDigit)) && missing.All(d => Matches(d.RequiredVersion!, v.VersionNumber)));
        if (version is null || version.RequiredDependencies.Count > 0 ||
            !VersionDirectoryName.IsSafeDirectoryName(version.FileName))
            throw new ToolException("no_verified_dependency_version");

        if (missing.Any(d => string.IsNullOrWhiteSpace(d.ModName) || !installed.Any(m =>
                m.IsEnabled && (m.ModId == d.ModName || m.Name == d.ModName) &&
                (d.ModVersion is null || m.Version == d.ModVersion))))
            throw new ToolException("dependency_requester_changed");
        if (installed.Any(m => string.Equals(m.ModId, id, StringComparison.OrdinalIgnoreCase) ||
                m.ProjectReference?.ProjectId == project.ProjectId ||
                string.Equals(m.FileName, version.FileName, StringComparison.OrdinalIgnoreCase)) ||
            await catalog.ProjectVersionInstallExistsAsync(version, instance, ct))
            throw new ToolException("dependency_already_present");

        return new(new(instance.Name, Mod: $"{project.Title} ({project.ProjectId}/{version.VersionId})",
            Version: version.VersionNumber, Size: version.ExpectedFileSize),
            PreparedBuild.Digest(new { project.ProjectId, version.FileName, version.FileHashes, version.PrimaryDownloadUrl }),
            version.VersionId, Mod: version, ModId: id);
    }

    // Reject ambiguous ranges, prereleases and non-numeric bounds. Metadata after
    // '+' is not a SemVer precedence component; game compatibility was checked separately.
    internal static bool Matches(string required, string candidate)
    {
        if (required.Equals("any version", StringComparison.OrdinalIgnoreCase) || required == "*")
            return true;
        if (required == candidate)
            return true;
        const string suffix = " or later";
        var minimum = required.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? required[..^suffix.Length]
            : required.StartsWith(">=", StringComparison.Ordinal) ? required[2..].Trim() : null;
        return minimum is not null && Version.TryParse(minimum, out var bound) &&
            Version.TryParse(candidate.Split('+')[0], out var actual) && actual >= bound;
    }

    private protected override async Task<ToolResult> ApplyAsync(GameInstance instance, LauncherSettings prefs,
        RepairPlan plan, IProgress<LauncherProgress> progress, CancellationToken ct)
    {
        if (plan.Enable is not null)
            return await DisabledRepairDependency.EnableAsync(instance, plan, mods, ct);
        var version = plan.Mod!;
        await catalog.InstallProjectVersionAsync(version, instance, ct);
        var effect = new ToolEffect(instance.Name, [version.FileName]);
        var installed = await mods.GetModsAsync(instance, CancellationToken.None);
        if (!installed.Any(m => m.IsEnabled && m.FileName == version.FileName && m.ModId == plan.ModId))
            return ToolResult.Failure("mod_installed_but_unverified") with { Effect = effect };
        return ToolResult.Success(new { version.VersionId, version.VersionNumber, verified = true }, effect);
    }
}
