/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

public abstract class FabricTool(string name, string description, bool write, params string[] fields) : IAgentTool
{
    public string Name => name;
    public string Description => description;
    public bool RequiresApproval => write;
    public JsonElement Parameters { get; } = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = fields.ToDictionary(field => field, object (field) => field == "versionIds"
            ? new { type = "array", items = new { type = "string" }, maxItems = 32, uniqueItems = true }
            : new { type = "string", minLength = 1, maxLength = 128 }),
        required = fields,
        additionalProperties = false
    });

    public virtual ToolPreview? Preview(JsonElement args, AgentToolContext context) => null;

    public abstract Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken);

    protected static string Field(JsonElement args, string field) => args.GetProperty(field).GetString()!;

    internal static FabricTarget Target(AgentToolContext context) =>
        context.Target ?? throw new ToolException("get_latest_versions_first");

    internal static async Task EnsureCurrentAsync(IGameInstanceService instances, ISettingsService settings,
        GameInstance instance, CancellationToken ct)
    {
        var snapshot = await instances.GetStoredInstancesAsync(await settings.LoadAsync(ct), ct);
        if (!snapshot.Any(current => instances.CanReuseSettingsSnapshot(instance, current)))
            throw new ToolException("instance_changed");
    }
}

public sealed class LatestVersionsTool(IGameVersionService versions, IEnumerable<ILoaderProvider> loaders,
    IModrinthService modrinth, ISettingsService settings) : FabricTool("get_latest_versions",
        "First step. Resolve the latest official Minecraft release, stable Fabric Loader and compatible stable Fabric API.", false)
{
    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        if (context.Target is null)
        {
            var prefs = await settings.LoadAsync(cancellationToken);
            var games = await versions.GetVersionsAsync(prefs.DownloadSourcePreference, cancellationToken,
                prefs.DownloadSpeedLimitMbPerSecond);
            var game = games.Where(v => v.Type.Equals("release", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(v => v.ReleaseTime).FirstOrDefault()?.Name
                ?? throw new ToolException("no_official_release");
            var provider = loaders.Single(l => l.Kind == LoaderKind.Fabric);
            var available = await provider.GetLoaderVersionsAsync(game, prefs.DownloadSourcePreference,
                cancellationToken, prefs.DownloadSpeedLimitMbPerSecond);
            var loader = available.FirstOrDefault(v => v.IsStable)
                ?? throw new ToolException("no_stable_fabric");
            var api = (await modrinth.GetFabricApiVersionsAsync(game, cancellationToken))
                .FirstOrDefault(v => v.IsStable && v.VersionId.Length > 0)
                ?? throw new ToolException("no_stable_fabric_api");
            context.Target = new(game, loader.Version, api);
        }

        var target = context.Target;
        return ToolResult.Success(new
        {
            target.Minecraft, fabricLoader = target.Loader, fabricApi = target.Api.VersionNumber
        });
    }
}

public sealed class ListInstancesTool(IGameInstanceService instances, ISettingsService settings, IModService mods)
    : FabricTool("list_instances", "List local instances and mod counts to avoid duplicate names.", false)
{
    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var list = await instances.GetStoredInstancesAsync(await settings.LoadAsync(cancellationToken), cancellationToken);
        var items = new List<object>();
        foreach (var instance in list)
        {
            var installed = await mods.GetModsAsync(instance, cancellationToken);
            items.Add(new
            {
                instance.Name, instance.MinecraftVersion, loader = instance.Loader.ToString(),
                instance.LoaderVersion, modCount = installed.Count
            });
        }
        context.Instances = list;
        return ToolResult.Success(new { instances = items });
    }
}

public sealed class SearchModsTool(IResourceCatalogService catalog)
    : FabricTool("search_mods", "Search Modrinth for one mod by English title on the resolved Minecraft + Fabric target.",
        false, "query")
{
    public override ToolPreview Preview(JsonElement args, AgentToolContext context) =>
        new(string.Empty, Mod: Field(args, "query"));

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var target = Target(context);
        if (context.Instances is null)
            throw new ToolException("list_instances_first");
        var result = await catalog.SearchModsAsync(new ResourceCatalogSearchRequest
        {
            Query = Field(args, "query"), Source = ResourceProjectSource.Modrinth,
            MinecraftVersion = target.Minecraft, Loader = LoaderKind.Fabric, PageSize = 5
        }, cancellationToken);
        if (result.IsModrinthUnavailable)
            throw new ToolException("modrinth_unavailable");

        var matches = result.Projects.Where(p => p.Source == ResourceProjectSource.Modrinth &&
            p.Kind == ResourceProjectKind.Mod && p.ProjectId.Length > 0).Take(5).ToArray();
        foreach (var project in matches)
            context.Projects[project.ProjectId] = project;
        return ToolResult.Success(new
        {
            projects = matches.Select(p => new
            {
                p.ProjectId, p.Slug, p.Title, description = AgentPrompt.Limit(p.Description, 150), p.Downloads
            })
        });
    }
}

public sealed class ModVersionsTool(IResourceCatalogService catalog)
    : FabricTool("get_mod_versions", "Look up projectId from search_mods. Use latestCompatibleId (release or beta). Skip when absent.",
        false, "projectId")
{
    public override ToolPreview? Preview(JsonElement args, AgentToolContext context) =>
        context.Projects.TryGetValue(Field(args, "projectId"), out var project)
            ? new(string.Empty, Mod: project.Title) : null;

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var target = Target(context);
        if (!context.Projects.TryGetValue(Field(args, "projectId"), out var project))
            throw new ToolException("search_project_first");
        var result = await catalog.GetProjectVersionsAsync(new ResourceProjectVersionsRequest
        {
            ProjectId = project.ProjectId, Slug = project.Slug, Source = ResourceProjectSource.Modrinth,
            MinecraftVersion = target.Minecraft, Loader = LoaderKind.Fabric, IncludeDependencies = true
        }, cancellationToken);

        var versions = result.Versions.Where(v => v.Kind == ResourceProjectKind.Mod
                && v.GameVersions.Contains(target.Minecraft, StringComparer.OrdinalIgnoreCase)
                && v.Loaders.Contains("fabric", StringComparer.OrdinalIgnoreCase)
                && v.VersionId.Length > 0 && v.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var bundled = versions.Any(v => v.VersionId == target.Api.VersionId);
        var compatible = versions.Where(v => v.VersionType.Equals("release", StringComparison.OrdinalIgnoreCase)
                || v.VersionType.Equals("beta", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(v => v.PublishedAt).Take(6).ToArray();
        foreach (var prior in context.Choices.Where(x => x.Value.Project.ProjectId == project.ProjectId).ToArray())
            context.Choices.Remove(prior.Key);
        if (!bundled)
            foreach (var version in compatible)
                context.Choices[version.VersionId] = new(project, version);
        return ToolResult.Success(new
        {
            project.Title, project.ProjectId, alreadyIncluded = bundled,
            latestCompatibleId = bundled ? null : compatible.FirstOrDefault()?.VersionId,
            versions = compatible.Select(v => new
            {
                v.VersionId, v.VersionNumber, v.VersionType, v.FileName, size = v.ExpectedFileSize,
                required = v.RequiredDependencies.Select(d => new { d.Project.Title, d.VersionId })
            })
        });
    }
}

public sealed class InstanceModsTool(IGameInstanceService instances, ISettingsService settings, IModService mods)
    : FabricTool("get_instance_mods", "List installed mod files and enabled flags. Verify the new instance after all installs.",
        false, "instanceName")
{
    public override ToolPreview Preview(JsonElement args, AgentToolContext context) => new(Field(args, "instanceName"));

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        progress.Report(new(ToolStage.Verifying));
        var name = Field(args, "instanceName");
        var instance = context.Created ?? context.Instances?.SingleOrDefault(i => i.Name == name);
        if (instance is null || instance.Name != name)
            throw new ToolException("unknown_instance");

        await EnsureCurrentAsync(instances, settings, instance, cancellationToken);
        var installed = await mods.GetModsAsync(instance, cancellationToken);
        if (context.Created is not null)
        {
            var enabled = installed.Where(m => m.IsEnabled).Select(m => m.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!context.Installed.SetEquals(context.Plan.Keys) || !context.ExpectedFiles.IsSubsetOf(enabled))
                throw new ToolException("verification_failed");
            context.Verified = true;
        }
        return ToolResult.Success(new
        {
            instance.Name, context.Verified, mods = installed.Select(m => new { m.FileName, m.IsEnabled })
        });
    }
}
