/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models;

namespace Launcher.Application.Services.Ai;

// The tools are singletons. Keep catalog snapshots on the turn so discovery, paging and
// resolution use the same data without sharing a user's settings or choices across runs.
public sealed class TargetVersionCatalog(IGameVersionService versions, IEnumerable<ILoaderProvider> loaders,
    IModrinthService modrinth, ISettingsService settings, IFabricLoaderRequirements? requirements = null)
{
    internal FabricApiSearch ApiSearch { get; } = new();

    private readonly Dictionary<string, ILoaderProvider> providers = loaders.Where(p => p.IsImplemented)
        .ToDictionary(p => p.Kind.ToString().ToLowerInvariant(), StringComparer.Ordinal);

    internal ILoaderProvider Provider(string? name) =>
        providers.GetValueOrDefault(name ?? "fabric") ?? throw new ToolException("unsupported_loader");

    internal async Task<MinecraftVersionInfo[]> GamesAsync(AgentToolContext context, CancellationToken ct)
    {
        if (context.Build.Games is not null)
            return context.Build.Games;
        var prefs = await settings.LoadAsync(ct);
        var games = await versions.GetVersionsAsync(prefs.DownloadSourcePreference, ct, prefs.DownloadSpeedLimitMbPerSecond);
        return context.Build.Games = games.OrderByDescending(game => game.ReleaseTime).ToArray();
    }

    internal async Task<IReadOnlyList<LoaderVersionInfo>> LoadersAsync(AgentToolContext context, string game,
        ILoaderProvider provider, CancellationToken ct)
    {
        if (provider.Kind == LoaderKind.Vanilla)
            return [];
        if (context.Build.Loaders.TryGetValue((game, provider.Kind), out var available))
            return available;
        var prefs = await settings.LoadAsync(ct);
        var choices = await provider.GetLoaderVersionsAsync(game,
            prefs.DownloadSourcePreference, ct, prefs.DownloadSpeedLimitMbPerSecond);
        return context.Build.Loaders[(game, provider.Kind)] = choices.Where(v => !string.IsNullOrWhiteSpace(v.Version)).ToArray();
    }

    internal async Task<ModrinthVersionInfo[]> ApisAsync(AgentToolContext context, string game, CancellationToken ct)
    {
        if (context.Build.FabricApis.TryGetValue(game, out var available))
            return available;
        var apis = await modrinth.GetFabricApiVersionsAsync(game, ct);
        return context.Build.FabricApis[game] = apis.Where(api => !string.IsNullOrWhiteSpace(api.VersionId)
            && !string.IsNullOrWhiteSpace(api.VersionNumber)).ToArray();
    }

    internal async Task<string?> ValidateAsync(ResolvedTarget target, CancellationToken ct)
    {
        if (requirements is null || target.LoaderKind != LoaderKind.Fabric || target.Api is null)
            return null;
        var minimum = await requirements.GetApiMinimumAsync(target.Minecraft, target.Api.VersionId, ct);
        if (!TryCompareLoader(target.LoaderVersion, minimum, out var comparison))
            return "api_unavailable";
        return comparison >= 0 ? null : $"loader_incompatible\n{target.LoaderVersion}\n{minimum}\nFabric API";
    }

    internal static bool TryCompareLoader(string? actual, string? minimum, out int comparison)
    {
        comparison = 0;
        if (!Parse(actual, out var a, out var ap) || !Parse(minimum, out var b, out var bp))
            return false;
        comparison = a!.CompareTo(b);
        if (comparison != 0 || ap == bp)
            return true;
        if (ap is null || bp is null)
        {
            comparison = ap is null ? 1 : -1;
            return true;
        }
        var left = ap.Split('.');
        var right = bp.Split('.');
        for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            var ln = left[i].All(char.IsAsciiDigit);
            var rn = right[i].All(char.IsAsciiDigit);
            comparison = ln && rn
                ? left[i].Length != right[i].Length ? left[i].Length.CompareTo(right[i].Length)
                    : string.CompareOrdinal(left[i], right[i])
                : ln != rn ? (ln ? -1 : 1) : string.CompareOrdinal(left[i], right[i]);
            if (comparison != 0)
                return true;
        }
        comparison = left.Length.CompareTo(right.Length);
        return true;

        static bool Parse(string? value, out Version? core, out string? prerelease)
        {
            core = null;
            prerelease = null;
            if (string.IsNullOrWhiteSpace(value))
                return false;
            var parts = value.Split('+', 2)[0].Split('-', 2);
            if (!Version.TryParse(parts[0], out var parsed))
                return false;
            prerelease = parts.Length == 2 ? parts[1] : null;
            if (prerelease is not null && prerelease.Split('.').Any(p => p.Length == 0 ||
                    p.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
                return false;
            core = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build), Math.Max(0, parsed.Revision));
            return true;
        }
    }

    internal static ToolResult UnknownGame(MinecraftVersionInfo[] games, string? requested)
    {
        var end = requested?.LastIndexOf('.') ?? -1;
        var prefix = end > 0 ? requested![..end] : requested;
        var candidates = games.OrderByDescending(g => prefix is not null && g.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(g => g.Type.Equals("release", StringComparison.OrdinalIgnoreCase))
                .Take(8).ToArray();
        return VersionLookupFailure.Create(requested is null ? "no_official_release" : "minecraft_version_not_found",
            candidates.Select(g => new { id = g.Name, g.Type }),
            new { minecraftVersion = candidates.FirstOrDefault()?.Name });
    }
}

public sealed class ListMinecraftVersionsTool(TargetVersionCatalog catalog)
    : AgentTool("list_minecraft_versions",
        "Find official Minecraft IDs by substring and type, newest first. Pass nextOffset as offset for more. Does not change the target.",
        false, Text("query", optional: true), Text("type", optional: true, values: ["release", "snapshot", "old_beta", "old_alpha"]),
        Integer("limit", 1, 50), Integer("offset", 0, 100000))
{
    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var games = await catalog.GamesAsync(context, cancellationToken);
        var query = Optional(args, "query");
        var type = Optional(args, "type");
        var offset = args.TryGetProperty("offset", out var start) ? start.GetInt32() : 0;
        var limit = args.TryGetProperty("limit", out var count) ? count.GetInt32() : 20;
        var matches = games.Where(g => (query is null || g.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            && (type is null || g.Type.Equals(type, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(g => g.Name == query).ToArray();
        return ToolResult.Success(new
        {
            versions = matches.Skip(offset).Take(limit).Select(g => new { id = g.Name, g.Type }),
            nextOffset = offset + limit < matches.Length ? offset + limit : (int?)null
        });
    }
}

public sealed class GetLoaderVersionsTool(TargetVersionCatalog catalog)
    : AgentTool("get_loader_versions",
        "List loader versions (default fabric) and applicable Fabric API IDs for an exact Minecraft ID. " +
        "Use loaderVersion to find an exact loader version across the full catalog regardless of offset. For ranges choose a satisfying concrete version. " +
        "Pass nextOffset as offset for more. A non-null nextOffset means results are not exhausted. Does not change the target.",
        false, Text("minecraftVersion"), LoaderField(), Text("loaderVersion", optional: true), Integer("limit", 1, 20), Integer("offset", 0, 100000))
{
    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var provider = catalog.Provider(Optional(args, "loader"));
        var game = Field(args, "minecraftVersion");
        var games = await catalog.GamesAsync(context, cancellationToken);
        if (!games.Any(g => g.Name == game))
            return TargetVersionCatalog.UnknownGame(games, game);
        var available = await catalog.LoadersAsync(context, game, provider, cancellationToken);
        var requestedLoader = Optional(args, "loaderVersion") ??
            (context.Build.Request.Active ? context.Build.Request.LoaderVersion : null);
        var matchingLoaders = requestedLoader is null ? available : available.Where(v => v.Version == requestedLoader).ToArray();
        if (requestedLoader is not null && matchingLoaders.Count == 0)
            return VersionLookupFailure.Create("loader_version_not_found", available.Take(10),
                new { minecraftVersion = game, loader = provider.Kind.ToString().ToLowerInvariant(),
                    loaderVersion = available.FirstOrDefault()?.Version });
        ModrinthVersionInfo[] apis = provider.Kind == LoaderKind.Fabric
            ? await catalog.ApisAsync(context, game, cancellationToken) : [];
        var offset = args.TryGetProperty("offset", out var start) ? start.GetInt32() : 0;
        var limit = args.TryGetProperty("limit", out var count) ? count.GetInt32() : 16;
        return ToolResult.Success(new
        {
            minecraftVersion = game, loader = provider.Kind.ToString().ToLowerInvariant(),
            loaderVersions = requestedLoader is null ? matchingLoaders.Skip(offset).Take(limit) : matchingLoaders,
            fabricApiVersions = apis.Skip(offset).Take(limit).Select(a => new { a.VersionId, a.VersionNumber, a.IsStable }),
            nextOffset = offset + limit < Math.Max(requestedLoader is null ? matchingLoaders.Count : 0, apis.Length)
                ? offset + limit : (int?)null
        });
    }
}

internal static class VersionLookupFailure
{
    internal static ToolResult Create(string error, object candidates, object retry) => new(
        JsonSerializer.Serialize(new { error, candidates, retry }, AgentPrompt.Json), error);
}

public sealed class ResolveTargetVersionsTool(TargetVersionCatalog catalog)
    : AgentTool("resolve_target_versions",
        "Resolve and activate exact Minecraft and loader versions. Defaults: newest release, fabric, first stable loader. " +
        "fabricApiVersion (Fabric only): exact compatible version ID or unique exact version number, latest_stable (default) or none. " +
        "Empty arguments reuse an active target. Only a changed target resets mod choices. " +
        "Honor explicit pins. Look up ranges first. On failure offer candidates, never silently change versions.",
        false, Text("minecraftVersion", optional: true), LoaderField(), Text("loaderVersion", optional: true),
        Text("fabricApiVersion", optional: true))
{
    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var current = context.Build.Target;
        if (current is not null && context.Build.Discovery.ResolutionFailed && !args.EnumerateObject().Any())
            throw new ToolException("explicit_target_required", new { previous = current.Details });
        var pins = context.Build.Request.Active ? context.Build.Request : null;
        var requested = Optional(args, "minecraftVersion") ?? pins?.Minecraft ?? current?.Minecraft;
        var sameGame = current is not null && requested == current.Minecraft;
        var provider = catalog.Provider(Optional(args, "loader") ?? (pins?.LoaderVersion is not null ? "fabric" : null) ??
            (sameGame ? current!.LoaderKind.ToString().ToLowerInvariant() : null));
        var reuse = sameGame && current!.LoaderKind == provider.Kind;
        var games = await catalog.GamesAsync(context, cancellationToken);
        var game = games.FirstOrDefault(g => requested is null
            ? g.Type.Equals("release", StringComparison.OrdinalIgnoreCase) : g.Name == requested)?.Name;
        if (game is null)
            return TargetVersionCatalog.UnknownGame(games, requested);

        var loaderVersion = Optional(args, "loaderVersion") ?? pins?.LoaderVersion ?? (reuse ? current!.LoaderVersion : null);
        var available = await catalog.LoadersAsync(context, game, provider, cancellationToken);
        var loader = available.FirstOrDefault(v => loaderVersion is null ? v.IsStable : v.Version == loaderVersion);
        if (loader is null && (provider.Kind != LoaderKind.Vanilla || loaderVersion is not null))
            return VersionLookupFailure.Create(loaderVersion is null ? "no_stable_loader" : "loader_version_not_found",
                available.Take(10), new { minecraftVersion = game, loader = provider.Kind.ToString().ToLowerInvariant(),
                    loaderVersion = available.FirstOrDefault(v => v.IsStable)?.Version ?? available.FirstOrDefault()?.Version });

        ModrinthVersionInfo? api = null;
        var sameLoader = reuse && current!.LoaderVersion == loader?.Version;
        var apiId = Optional(args, "fabricApiVersion") ?? (sameLoader && !context.Build.Discovery.ResolutionFailed
            ? current!.Api?.VersionId ?? "none" : null);
        if (provider.Kind != LoaderKind.Fabric && apiId is not (null or "none"))
            return VersionLookupFailure.Create("fabric_api_requires_fabric", new[] { "none" },
                new { minecraftVersion = game, loader = provider.Kind.ToString().ToLowerInvariant(),
                    loaderVersion = loader?.Version, fabricApiVersion = "none" });
        if (provider.Kind == LoaderKind.Fabric && apiId != "none")
        {
            var apis = await catalog.ApisAsync(context, game, cancellationToken);
            var stable = apiId is null or "latest_stable";
            api = apis.FirstOrDefault(a => stable ? a.IsStable : a.VersionId == apiId);
            if (api is null && !stable)
            {
                var exactNumbers = apis.Where(a => a.VersionNumber == apiId).ToArray();
                if (exactNumbers.Length == 1)
                    api = exactNumbers[0];
                else if (exactNumbers.Length > 1)
                    return VersionLookupFailure.Create("fabric_api_version_ambiguous",
                        exactNumbers.Select(a => new { a.VersionId, a.VersionNumber, a.IsStable }),
                        new { minecraftVersion = game, loader = "fabric", loaderVersion = loader?.Version,
                            fabricApiVersion = exactNumbers[0].VersionId });
            }
            if (api is null)
                return VersionLookupFailure.Create(stable ? "no_stable_fabric_api" : "fabric_api_version_not_found",
                    apis.Take(8).Select(a => new { a.VersionId, a.VersionNumber, a.IsStable }),
                    new { minecraftVersion = game, loader = "fabric", loaderVersion = loader?.Version,
                        fabricApiVersion = apis.FirstOrDefault(a => a.IsStable)?.VersionId ?? apis.FirstOrDefault()?.VersionId });

            // Only the default may fall back. Exact API and loader pins remain unchanged.
            if (stable)
            {
                if (context.Build.SearchCheckpoint is { } pending)
                {
                    var parts = pending.Split('\n');
                    if (parts.Length == 6 && parts[0] == "api_search_pending" && parts[3] == game
                        && parts[4] == loader!.Version && int.TryParse(parts[1], out var checkedCount)
                        && int.TryParse(parts[2], out var total) && total == apis.Count(a => a.IsStable)
                        && catalog.ApiSearch.Restore(context.Build, game, loader.Version, apis, checkedCount, parts[5]))
                        context.Build.SearchCheckpoint = null;
                }
                var search = await catalog.ApiSearch.SearchAsync(context.Build, game, loader!.Version, apis,
                    candidate => catalog.ValidateAsync(new("", game, provider.Kind, loader.Version, candidate),
                        cancellationToken), cancellationToken);
                if (search.Pending)
                {
                    context.Build.PendingIssue = $"api_search_pending\n{search.Checked}\n{search.Total}\n{game}\n{loader.Version}\n{search.Fingerprint}";
                    return ToolResult.FailureWithDetails("api_search_pending", new
                    {
                        minecraftVersion = game, loaderVersion = loader.Version, checkedCount = search.Checked,
                        total = search.Total, fingerprint = search.Fingerprint
                    });
                }
                if (search.Api is null)
                    return SearchFailure(context, search.Issue ?? "api_unavailable", game, loader.Version);
                api = search.Api;
            }
            else
            {
                var issue = await catalog.ValidateAsync(new("", game, provider.Kind, loader?.Version, api), cancellationToken);
                if (issue is not null)
                    return SearchFailure(context, issue, game, loader?.Version);
            }
        }

        var target = context.Build.Discovery.Activate(game, provider.Kind, loader?.Version, api);
        context.Build.PendingIssue = null;
        return ToolResult.Success(target.Details);
    }

    private static ToolResult SearchFailure(AgentToolContext context, string issue, string game, string? loader)
    {
        context.Build.PendingIssue = issue;
        return ToolResult.FailureWithDetails(issue.Split('\n')[0],
            new { issue, minecraftVersion = game, loaderVersion = loader });
    }
}
