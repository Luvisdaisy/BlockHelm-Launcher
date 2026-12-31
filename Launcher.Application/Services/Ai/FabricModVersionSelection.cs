/*
 * BlockHelm Launcher
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Domain.Models;

namespace Launcher.Application.Services.Ai;

internal sealed record FabricModCheck(ResourceProjectVersion Version, string? Minimum, string Status)
{
    internal bool Conflict => Status == "incompatible";
}

internal static class FabricModVersionSelection
{
    private const int MaxProbes = 18;
    private const int BatchSize = 3;
    private const int MaxProbeBytes = 96 * 1024 * 1024;

    internal static async Task<IReadOnlyList<FabricModCheck>> InspectAsync(ResolvedTarget target, string projectId,
        IReadOnlyList<ResourceProjectVersion> versions, IFabricLoaderRequirements? requirements, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (target.LoaderKind != LoaderKind.Fabric || requirements is null ||
            !TargetVersionCatalog.TryCompareLoader(target.LoaderVersion, target.LoaderVersion, out _))
            return versions.Take(6).Select(v => new FabricModCheck(v, null, "unverified")).ToArray();

        var results = new List<FabricModCheck>();
        var budget = new FabricModProbeBudget(MaxProbeBytes);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var probes = ProbeOrder(versions).ToArray();
        foreach (var batch in probes.Chunk(BatchSize))
        {
            if (results.Count(r => !r.Conflict) >= 6 ||
                results.Any(r => r.Minimum is not null && !r.Conflict &&
                    r.Version.VersionType.Equals("release", StringComparison.OrdinalIgnoreCase)))
                break;
            try
            {
                var checkedBatch = await Task.WhenAll(batch.Select(async version =>
                {
                    var minimum = await requirements.GetModMinimumAsync(target.Minecraft, projectId,
                        version.VersionId, budget, deadline.Token).ConfigureAwait(false);
                    var status = minimum is null ? "unverified" : minimum.Length == 0 ? "no_lower_bound" :
                        TargetVersionCatalog.TryCompareLoader(target.LoaderVersion, minimum, out var order)
                            ? order < 0 ? "incompatible" : "minimum_met" : "unverified";
                    return new FabricModCheck(version, minimum, status);
                })).ConfigureAwait(false);
                results.AddRange(checkedBatch);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                results.AddRange(probes.Skip(results.Count).Take(Math.Max(0, 6 - results.Count(r => !r.Conflict)))
                    .Select(v => new FabricModCheck(v, null, "unverified")));
                break;
            }
        }
        ct.ThrowIfCancellationRequested();
        return results.OrderBy(r => !r.Version.VersionType.Equals("release", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(r => r.Version.PublishedAt).ToArray();
    }

    // Adjacent betas can share the same Loader floor for hundreds of releases.
    // Check recent releases first, then sample older files without assuming monotonicity.
    private static IEnumerable<ResourceProjectVersion> ProbeOrder(IReadOnlyList<ResourceProjectVersion> versions)
    {
        if (versions.Count <= MaxProbes)
            return versions.OrderBy(v => !v.VersionType.Equals("release", StringComparison.OrdinalIgnoreCase));
        var releases = versions.Where(v => v.VersionType.Equals("release", StringComparison.OrdinalIgnoreCase)).ToArray();
        var others = versions.Where(v => !v.VersionType.Equals("release", StringComparison.OrdinalIgnoreCase)).ToArray();
        var releaseCount = Math.Min(releases.Length, Math.Max(MaxProbes / 2, MaxProbes - others.Length));
        return Sample(releases, releaseCount).Concat(Sample(others, MaxProbes - releaseCount));

        static IEnumerable<ResourceProjectVersion> Sample(ResourceProjectVersion[] source, int limit)
        {
            if (source.Length <= limit)
                return source;
            var recent = Math.Min(3, limit);
            return source.Take(recent).Concat(Enumerable.Range(1, limit - recent)
                .Select(i => source[recent - 1 + (source.Length - recent) * i / (limit - recent)]));
        }
    }
}
