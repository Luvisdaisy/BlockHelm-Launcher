/*
 * BlockHelm Launcher
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Application.Services.Ai;
using Launcher.Domain.Models;

namespace Launcher.Tests.Application.Ai;

public sealed class FabricModVersionSelectionTests
{
    [Fact]
    public async Task SamplesOlderBetasWhenAllThreeReleasesRequireNewerLoader()
    {
        var target = new ResolvedTarget("t1", "1.20.1", LoaderKind.Fabric, "0.16.0", null);
        var versions = Enumerable.Range(0, 220).Select(i => new ResourceProjectVersion
        {
            VersionId = i.ToString(), VersionType = i < 3 ? "release" : "beta",
            PublishedAt = DateTimeOffset.UnixEpoch.AddDays(-i)
        }).ToArray();
        var checks = await FabricModVersionSelection.InspectAsync(target, "jei", versions, new Requirements(), default);
        Assert.InRange(checks.Count, 4, 18);
        Assert.All(checks.Take(3), check => Assert.True(check.Conflict));
        Assert.Contains(checks, check => check.Version.VersionType == "beta" && check.Status == "minimum_met");
    }

    [Fact]
    public async Task ExcludesKnownConflictAndKeepsUnknownDistinctFromNoBound()
    {
        var target = new ResolvedTarget("t1", "1.20.1", LoaderKind.Fabric, "0.16.0", null);
        ResourceProjectVersion[] versions = [new() { VersionId = "new" }, new() { VersionId = "old" },
            new() { VersionId = "unknown" }, new() { VersionId = "unbounded" }];
        var checks = await FabricModVersionSelection.InspectAsync(target, "jei", versions, new Requirements(), default);
        Assert.True(checks[0].Conflict);
        Assert.Equal("0.19.4", checks[0].Minimum);
        Assert.Equal("minimum_met", checks[1].Status);
        Assert.Equal("unverified", checks[2].Status);
        Assert.Equal("no_lower_bound", checks[3].Status);
    }

    [Fact]
    public async Task CancellationIsNotConvertedToUnverified()
    {
        var target = new ResolvedTarget("t1", "1.20.1", LoaderKind.Fabric, "0.16.0", null);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FabricModVersionSelection.InspectAsync(
            target, "jei", [new() { VersionId = "new" }], new Requirements(), cancellation.Token));
    }

    private sealed class Requirements : IFabricLoaderRequirements
    {
        public Task<string?> GetApiMinimumAsync(string minecraftVersion, string versionId, CancellationToken ct) =>
            Task.FromResult<string?>(null);
        public Task<string?> GetModMinimumAsync(string minecraftVersion, string projectId, string versionId, CancellationToken ct) =>
            Task.FromResult<string?>(versionId switch
            {
                "new" => "0.19.4", "old" => "0.15.0", "unbounded" => "",
                _ when int.TryParse(versionId, out var index) => index >= 150 ? "0.15.11" : "0.19.4",
                _ => null
            });
        public string? ReadInstalledMinimum(GameInstance instance, LocalMod mod) => null;
    }
}
