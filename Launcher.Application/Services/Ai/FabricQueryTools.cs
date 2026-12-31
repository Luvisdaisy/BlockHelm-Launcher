/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

public sealed record ToolField(string Name, object Schema, bool Optional = false);

public abstract class AgentTool(string name, string description, bool write, params ToolField[] fields) : IAgentTool
{
    public string Name => name;
    public string Description => description;
    public bool RequiresApproval => write;
    public JsonElement Parameters { get; } = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = fields.ToDictionary(field => field.Name, field => field.Schema),
        required = fields.Where(field => !field.Optional).Select(field => field.Name),
        additionalProperties = false
    }, AgentPrompt.Json);

    protected static ToolField Text(string name, bool optional = false, string[]? values = null) =>
        new(name, new { type = "string", minLength = 1, maxLength = 128, @enum = values }, optional);

    protected static ToolField Integer(string name, int minimum, int maximum) =>
        new(name, new { type = "integer", minimum, maximum }, Optional: true);

    protected static ToolField VersionIds(bool optional = false) => new("versionIds",
        new { type = "array", items = new { type = "string" }, maxItems = 32, uniqueItems = true }, optional);

    protected static ToolField LoaderField() => Text("loader", optional: true,
        values: Enum.GetNames<LoaderKind>().Select(name => name.ToLowerInvariant()).ToArray());

    public virtual ToolPreview? Preview(JsonElement args, AgentToolContext context) => null;

    public virtual Task<ToolPreview?> PrepareAsync(JsonElement args, AgentToolContext context, CancellationToken ct) =>
        Task.FromResult(Preview(args, context));

    public abstract Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken);

    protected static string Field(JsonElement args, string field) => args.GetProperty(field).GetString()!;

    protected static string? Optional(JsonElement args, string field) =>
        args.TryGetProperty(field, out var value) ? value.GetString() : null;

    internal static ResolvedTarget Target(AgentToolContext context) =>
        context.Build.Target ?? throw new ToolException("resolve_target_versions_first");

    internal static async Task EnsureCurrentAsync(IGameInstanceService instances, ISettingsService settings,
        GameInstance instance, CancellationToken ct)
    {
        var snapshot = await instances.GetStoredInstancesAsync(await settings.LoadAsync(ct), ct);
        if (!snapshot.Any(current => instances.CanReuseSettingsSnapshot(instance, current)))
            throw new ToolException("instance_changed");
    }
}

public sealed class ListInstancesTool(IGameInstanceService instances, ISettingsService settings, IModService mods)
    : AgentTool("list_instances", "List local instances and mod counts before building or launching. Use the exact name with inspect_launch before launch or inspect_instance for optimization.", false)
{
    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        context.Instances = null;
        var prefs = await settings.LoadAsync(cancellationToken);
        var list = await instances.GetStoredInstancesAsync(prefs, cancellationToken);
        if (context.LinkedInstance is { } linked)
            list = list.Where(i => linked.Matches(i, prefs)).ToArray();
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
        context.Build.InstanceRootHash = PreparedBuild.Digest(prefs.MinecraftDirectory);
        context.Instances = list;
        return ToolResult.Success(new { instances = items });
    }
}

public sealed class SearchModsTool(IResourceCatalogService catalog)
    : AgentTool("search_mods", "Search Modrinth by English title on the active Minecraft and loader target. " +
        "Specify query or queries (up to 5 distinct titles). Check title, description and downloads. " +
        "Skip unavailable projects, avoid unrelated add-ons. Batch results reference indices in projects.",
        false, Text("query", optional: true), new ToolField("queries", new
        {
            type = "array", items = new { type = "string", minLength = 1, maxLength = 128 },
            minItems = 1, maxItems = 5, uniqueItems = true
        }, Optional: true))
{
    public override ToolPreview? Preview(JsonElement args, AgentToolContext context) =>
        args.TryGetProperty("query", out var query) ? new(string.Empty, Mod: query.GetString()) :
        args.TryGetProperty("queries", out var queries) && queries.ValueKind == JsonValueKind.Array
            ? new(string.Empty, Mod: string.Join(", ", queries.EnumerateArray().Select(q => q.GetString()))) : null;

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var target = Target(context);
        if (target.LoaderKind == LoaderKind.Vanilla)
            throw new ToolException("vanilla_has_no_mods");
        var single = args.TryGetProperty("query", out var query);
        var batch = args.TryGetProperty("queries", out var queries);
        if (single == batch)
            throw new ToolException("specify_one_search_query");
        if (batch)
            return await SearchBatchAsync(queries, target, context, cancellationToken);

        var result = await catalog.SearchModsAsync(new ResourceCatalogSearchRequest
        {
            Query = query.GetString()!, Source = ResourceProjectSource.Modrinth,
            MinecraftVersion = target.Minecraft, Loader = target.LoaderKind, PageSize = 5
        }, cancellationToken);
        if (result.IsModrinthUnavailable)
            throw new ToolException("modrinth_unavailable");

        var matches = result.Projects.Where(p => p.Source == ResourceProjectSource.Modrinth &&
            p.Kind == ResourceProjectKind.Mod && p.ProjectId.Length > 0).Take(5).ToArray();
        foreach (var project in matches)
        {
            context.Build.Projects[project.ProjectId] = project;
            context.Build.Discovery.RestoredProjects.Remove(project.ProjectId);
        }
        return ToolResult.Success(new
        {
            projects = matches.Select(p => new
            {
                p.ProjectId, p.Slug, p.Title, description = AgentPrompt.Limit(p.Description, 150), p.Downloads
            })
        });
    }

    private async Task<ToolResult> SearchBatchAsync(JsonElement queries, ResolvedTarget target,
        AgentToolContext context, CancellationToken ct)
    {
        if (queries.ValueKind != JsonValueKind.Array || queries.GetArrayLength() is < 1 or > 5)
            throw new ToolException("invalid_arguments");
        var names = queries.EnumerateArray().Select(q => q.ValueKind == JsonValueKind.String ? q.GetString() : null).ToArray();
        if (names.Any(q => q is not { Length: > 0 and <= 128 } || string.IsNullOrWhiteSpace(q) || q.Any(char.IsControl)) ||
            names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw new ToolException("invalid_arguments");

        // Collect results before changing discovery state. Cancellation or a failed search leaves it untouched.
        var found = new List<ResourceProject[]>();
        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            var result = await catalog.SearchModsAsync(new ResourceCatalogSearchRequest
            {
                Query = name!, Source = ResourceProjectSource.Modrinth,
                MinecraftVersion = target.Minecraft, Loader = target.LoaderKind, PageSize = 5
            }, ct);
            if (result.IsModrinthUnavailable)
                throw new ToolException("modrinth_unavailable");
            found.Add(result.Projects.Where(p => p.Source == ResourceProjectSource.Modrinth &&
                p.Kind == ResourceProjectKind.Mod && p.ProjectId.Length is > 0 and <= 128 &&
                !p.ProjectId.Any(char.IsControl)).DistinctBy(p => p.ProjectId).Take(2).ToArray());
        }

        // Interleave queries so that the first result of each query survives the output budget.
        var projects = new List<ResourceProject>();
        var indices = found.Select(_ => new List<int>()).ToArray();
        for (var rank = 0; rank < 2; rank++)
        for (var i = 0; i < found.Count; i++)
        {
            if (found[i].Length <= rank)
                continue;
            var project = found[i][rank];
            var index = projects.FindIndex(p => p.ProjectId == project.ProjectId);
            if (index < 0)
            {
                index = projects.Count;
                projects.Add(project);
            }
            indices[i].Add(index);
        }

        ToolResult Describe(bool compact) => ToolResult.Success(new
        {
            queries = names.Select((name, i) => new
            {
                query = compact ? null : name,
                queryIndex = i,
                projectIndices = indices[i].Where(index => index < projects.Count).ToArray()
            }),
            projects = projects.Select(p => new
            {
                p.ProjectId, slug = compact ? null : AgentPrompt.Limit(p.Slug, 64),
                title = AgentPrompt.Limit(p.Title, 64),
                description = compact ? null : AgentPrompt.Limit(p.Description, 100), p.Downloads
            })
        });

        var output = Describe(false);
        if (output.Content.Length > AgentPrompt.ToolCharacters)
            output = Describe(true);
        while (output.Content.Length > AgentPrompt.ToolCharacters && projects.Count > 0)
        {
            projects.RemoveAt(projects.Count - 1);
            output = Describe(true);
        }
        ct.ThrowIfCancellationRequested();
        foreach (var project in projects)
        {
            context.Build.Projects[project.ProjectId] = project;
            context.Build.Discovery.RestoredProjects.Remove(project.ProjectId);
        }
        return output;
    }
}

public sealed class ModVersionsTool(IResourceCatalogService catalog, IFabricLoaderRequirements? requirements = null)
    : AgentTool("get_mod_versions", "Use projectId from search_mods. Optionally pin one exact versionId or versionNumber " +
        "across all files. Otherwise latestCompatibleId suggests a sampled candidate, preferring releases. Label beta and unverified files. Never pass the bundled API ID.",
        false, Text("projectId"), Text("versionNumber", optional: true), Text("versionId", optional: true))
{
    public override ToolPreview? Preview(JsonElement args, AgentToolContext context) =>
        context.Build.Projects.TryGetValue(Field(args, "projectId"), out var project)
            ? new(string.Empty, Mod: project.Title) : null;

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var target = Target(context);
        var projectId = Field(args, "projectId");
        if (target.Api?.VersionId == projectId)
            throw new ToolException("select_fabric_api_in_target", new
            {
                bundledVersionId = projectId, recovery = "Fabric API is included in targetId. Omit it from project and mod version queries."
            });
        context.Build.Discovery.ForgetVersions(projectId);
        var project = await ProjectAsync(catalog, context, projectId, cancellationToken);
        var id = Optional(args, "versionId");
        var number = Optional(args, "versionNumber");
        if (id is not null && number is not null)
            throw new ToolException("specify_one_mod_version");
        var exact = id is not null || number is not null;
        var versions = await CompatibleAsync(catalog, target, project, cancellationToken);
        var bundled = target.Api is not null && versions.Any(v => v.VersionId == target.Api.VersionId);
        var candidates = exact
            ? versions.Where(v => id is not null ? v.VersionId == id : v.VersionNumber == number).ToArray()
            : versions.Where(v => v.VersionType.Equals("release", StringComparison.OrdinalIgnoreCase)
                || v.VersionType.Equals("beta", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (exact && candidates.Length != 1)
            return ToolResult.Failure(candidates.Length == 0 ? "mod_version_not_found" : "ambiguous_mod_version",
                (candidates.Length == 0 ? versions : candidates).Take(8)
                    .Select(v => new { v.VersionId, v.VersionNumber, v.VersionType }));
        if (bundled && exact && candidates[0].VersionId != target.Api!.VersionId)
            return ToolResult.Failure("fabric_api_version_conflict", new[] { target.Api.VersionId });

        var checks = bundled ? Array.Empty<FabricModCheck>() :
            (await FabricModVersionSelection.InspectAsync(target, projectId, candidates, requirements, cancellationToken)).ToArray();
        var excluded = checks.Where(c => c.Conflict).ToList();
        if (excluded.Count != 0 && (exact || excluded.Count == checks.Length))
            context.Build.PendingIssue = $"mod_incompatible\n{target.LoaderVersion}\n{excluded[0].Minimum}\n{project.Title}";
        else if (checks.Any(c => !c.Conflict) && context.Build.PendingIssue is { } issue &&
            issue.StartsWith("mod_incompatible\n", StringComparison.Ordinal) &&
            issue.EndsWith("\n" + project.Title, StringComparison.Ordinal))
            context.Build.PendingIssue = null;
        if (exact && excluded.Count > 0)
        {
            // Only inspect older releases after an explicitly requested version is known to conflict.
            // The caller must select a replacement explicitly.
            var index = Array.FindIndex(versions, v => v.VersionId == candidates[0].VersionId);
            var older = versions.Skip(index + 1).Where(v => v.VersionType.Equals("release", StringComparison.OrdinalIgnoreCase)
                || v.VersionType.Equals("beta", StringComparison.OrdinalIgnoreCase)).ToArray();
            var alternatives = await FabricModVersionSelection.InspectAsync(target, projectId, older, requirements, cancellationToken);
            excluded.AddRange(alternatives.Where(c => c.Conflict));
            var available = alternatives.Where(c => !c.Conflict).OrderBy(c => c.Minimum is null).Take(6).ToArray();
            foreach (var candidate in available)
                context.Build.Choices[candidate.Version.VersionId] = new(project, candidate.Version);
            return ToolResult.FailureWithDetails("mod_incompatible", new
            {
                projectId, current = target.LoaderVersion, versionId = candidates[0].VersionId,
                versionNumber = candidates[0].VersionNumber, minimum = checks[0].Minimum,
                excludedLoaderConflicts = excluded.Take(6).Select(ConflictDetails),
                alternatives = available.Select(CheckDetails),
                olderCandidates = Unchecked(older, alternatives),
                recovery = "Choose an older version explicitly with get_mod_versions."
            });
        }
        var selected = checks.Where(c => !c.Conflict).OrderBy(c => c.Minimum is null).Take(6).ToArray();
        var compatible = bundled ? candidates.Take(6).ToArray() : selected.Select(c => c.Version).ToArray();
        if (!bundled && compatible.Length == 0 && excluded.Count > 0)
            return ToolResult.FailureWithDetails("mod_incompatible", new
            {
                projectId, current = target.LoaderVersion, excludedLoaderConflicts = excluded.Take(6).Select(ConflictDetails),
                olderCandidates = Unchecked(candidates, checks),
                recovery = "Select an older version explicitly with get_mod_versions, or choose a newer Fabric Loader."
            });
        // Keep the selected ID and compatibility metadata replayable even for dependency-heavy results.
        ToolResult Describe(bool compact) => ToolResult.Success(new
        {
            project.Title, project.ProjectId, alreadyIncluded = bundled,
            latestCompatibleId = bundled || exact ? null : compatible.FirstOrDefault()?.VersionId,
            selectedVersionId = !bundled && exact ? compatible[0].VersionId : null,
            excludedLoaderConflicts = excluded.Take(6).Select(ConflictDetails),
            olderCandidates = !compact && excluded.Count > 0 ? Unchecked(candidates, checks) : null,
            versions = compatible.Select(v => new
            {
                v.VersionId, v.VersionNumber, v.VersionType,
                loaderCheck = checks.FirstOrDefault(c => c.Version.VersionId == v.VersionId)?.Status,
                loaderMinimum = checks.FirstOrDefault(c => c.Version.VersionId == v.VersionId)?.Minimum,
                gameVersions = compact ? [target.Minecraft] : v.GameVersions,
                loaders = compact ? [target.LoaderKind.ToString().ToLowerInvariant()] : v.Loaders,
                fileName = compact ? null : v.FileName, size = v.ExpectedFileSize,
                required = compact ? null : v.RequiredDependencies.Select(d => new { d.Project.Title, d.VersionId })
            }),
            targetOnly = compact
        });
        var output = Describe(false);
        if (output.Content.Length > AgentPrompt.ToolCharacters)
            output = Describe(true);
        if (!bundled && compatible.Length > 0)
        {
            context.Build.Discovery.Prefer(projectId, compatible[0].VersionId);
            foreach (var version in compatible)
                context.Build.Choices[version.VersionId] = new(project, version);
        }
        return output;
    }

    private static IEnumerable<object> Unchecked(IEnumerable<ResourceProjectVersion> versions,
        IReadOnlyList<FabricModCheck> checks) => versions.Where(v => !checks.Any(c => c.Version.VersionId == v.VersionId))
        .Take(6).Select(VersionDetails);

    private static object VersionDetails(ResourceProjectVersion version) => new { version.VersionId, version.VersionNumber };
    private static object ConflictDetails(FabricModCheck check) => new
    {
        check.Version.VersionId, check.Version.VersionNumber, minimum = check.Minimum
    };
    private static object CheckDetails(FabricModCheck check) => new
    {
        check.Version.VersionId, check.Version.VersionNumber, loaderCheck = check.Status, minimum = check.Minimum
    };

    internal static async Task<ResourceProject> ProjectAsync(IResourceCatalogService catalog, AgentToolContext context,
        string projectId, CancellationToken ct)
    {
        if (!context.Build.Projects.TryGetValue(projectId, out var project))
            throw new ToolException("search_project_first", new { projectId, recovery = "search_mods" });
        if (!context.Build.Discovery.RestoredProjects.Contains(projectId))
            return project;
        var live = await catalog.GetProjectAsync(new ResourceProjectReference(ResourceProjectKind.Mod,
            ResourceProjectSource.Modrinth, projectId), ct);
        if (live is not { Kind: ResourceProjectKind.Mod, Source: ResourceProjectSource.Modrinth } || live.ProjectId != projectId)
            throw new ToolException("project_changed", new { projectId, recovery = "search_mods" });
        context.Build.Discovery.RestoredProjects.Remove(projectId);
        return context.Build.Projects[projectId] = live;
    }

    internal static async Task<ResourceProjectVersion[]> CompatibleAsync(IResourceCatalogService catalog,
        ResolvedTarget target, ResourceProject project, CancellationToken cancellationToken)
    {
        var result = await catalog.GetProjectVersionsAsync(new ResourceProjectVersionsRequest
        {
            ProjectId = project.ProjectId, Slug = project.Slug, Source = ResourceProjectSource.Modrinth,
            MinecraftVersion = target.Minecraft, Loader = target.LoaderKind, IncludeDependencies = true
        }, cancellationToken);

        return result.Versions.Where(v => v.Kind == ResourceProjectKind.Mod
                && v.GameVersions.Contains(target.Minecraft, StringComparer.OrdinalIgnoreCase)
                && v.Loaders.Contains(target.LoaderKind.ToString(), StringComparer.OrdinalIgnoreCase)
                && v.VersionId.Length > 0 && v.VersionNumber.Length > 0
                && v.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(v => v.PublishedAt).ToArray();
    }
}

public sealed class InstanceModsTool(IGameInstanceService instances, ISettingsService settings, IModService mods,
    IFabricLoaderRequirements? requirements = null)
    : AgentTool("get_instance_mods", "List installed mod files and enabled flags. Verify the new instance after all installs.",
        false, Text("instanceName"))
{
    public override ToolPreview Preview(JsonElement args, AgentToolContext context) => new(Field(args, "instanceName"));

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        progress.Report(new(ToolStage.Verifying));
        var name = Field(args, "instanceName");
        var instance = context.Build.Created ?? context.Instances?.SingleOrDefault(i => i.Name == name);
        if (instance is null || instance.Name != name)
            throw new ToolException("unknown_instance");

        await EnsureCurrentAsync(instances, settings, instance, cancellationToken);
        var installed = await mods.GetModsAsync(instance, cancellationToken);
        if (context.Build.Request.InspectBuild || context.Build.Created is not null)
        {
            var report = BuildInspection.Compare(context.Build, instance, installed, requirements, cancellationToken);
            if (context.Build.Created is not null && report.ConflictMod is not null)
                throw new ToolException("loader_incompatible", new { report.Loader, report.Minimum, report.ConflictMod });
            context.Build.InspectionReport = report;
        }
        if (context.Build.Created is not null)
        {
            var prefs = await settings.LoadAsync(cancellationToken);
            context.Build.RequireGrant(prefs);
            var enabled = installed.Where(m => m.IsEnabled).Select(m => m.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!context.Build.Installed.SetEquals(context.Build.Plan.Keys) || !context.Build.ExpectedFiles.IsSubsetOf(enabled))
                throw new ToolException("verification_failed");
            context.Build.Verified = true;
            context.Build.VerifiedTarget = AgentInstanceContext.Create(instance, prefs);
        }
        return ToolResult.Success(new
        {
            instance.Name, context.Build.Verified, mods = installed.Select(m => new { m.FileName, m.IsEnabled })
        });
    }
}

public sealed class ModRecommendationsTool()
    : AgentTool("get_mod_recommendations",
        "Look up default performance and convenience sets before recommending mods. Only include onRequest mods " +
        "when explicitly requested. Verify each candidate with search_mods and get_mod_versions before planning.", false)
{
    public override Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken) =>
        Task.FromResult(ToolResult.Success(new
        {
            ModRecommendations.Performance, ModRecommendations.Convenience, ModRecommendations.OnRequest
        }));
}
