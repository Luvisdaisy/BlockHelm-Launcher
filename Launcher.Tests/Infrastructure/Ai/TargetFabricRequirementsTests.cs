/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Application.Services;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models;
using Launcher.Tests.Fakes;
using Launcher.Tests.Helpers;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed partial class AgentToolTests
{
    private sealed class Requirements(Dictionary<string, string?> minimums) : IFabricLoaderRequirements
    {
        internal List<string> Read { get; } = [];
        public Task<string?> GetApiMinimumAsync(string minecraftVersion, string versionId, CancellationToken cancellationToken)
        {
            lock (Read)
                Read.Add(versionId);
            return Task.FromResult(minimums.GetValueOrDefault(versionId));
        }
        public string? ReadInstalledMinimum(GameInstance instance, LocalMod mod) => minimums.GetValueOrDefault(mod.FileName);
    }

    [Fact]
    public void InspectionSeparatesFileDifferencesFromLoaderConflict()
    {
        var state = new AgentBuildState(new AgentTaskLifetime()) { ExpectedInventory = ["api.jar", "jade.jar"] };
        var report = BuildInspection.Compare(state, new() { Name = "Fresh", Loader = LoaderKind.Fabric, LoaderVersion = "0.16.0" },
            [
                new() { FileName = "api.jar", IsEnabled = true, ModId = "fabric-api" },
                new() { FileName = "copy.jar", IsEnabled = true, ModId = "fabric-api" },
                new() { FileName = "jade.jar.disabled", IsEnabled = false }
            ], new Requirements(new() { ["api.jar"] = "0.16.10", ["jade.jar.disabled"] = "0.18.0" }), default);
        Assert.Equal(["jade.jar"], report.Missing);
        Assert.Equal(["copy.jar"], report.Extra);
        Assert.Equal(["fabric-api"], report.Duplicates);
        Assert.Equal(["jade.jar.disabled"], report.Disabled);
        Assert.Equal("0.16.10", report.Minimum);
        Assert.Equal("api.jar", report.ConflictMod);
    }

    private sealed class RequirementApis(int count) : IModrinthService
    {
        public Task<IReadOnlyList<ModrinthVersionInfo>> GetFabricApiVersionsAsync(string minecraftVersion,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ModrinthVersionInfo>>(
            Enumerable.Range(1, count).Select(i => new ModrinthVersionInfo
                { VersionId = $"api{i}", VersionNumber = $"0.{i}", IsStable = true }).ToArray());
        public Task<IReadOnlyList<ModrinthProject>> SearchModsAsync(string query, string minecraftVersion,
            LoaderKind loader, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ModrinthVersionInfo>> GetQuiltStandardLibraryVersionsAsync(string minecraftVersion,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> InstallLatestCompatibleAsync(ModrinthProject project, GameInstance instance,
            IProgress<LauncherProgress>? progress, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> InstallFabricApiAsync(GameInstance instance, IProgress<LauncherProgress>? progress,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> InstallFabricApiAsync(GameInstance instance, string versionId, IProgress<LauncherProgress>? progress,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> InstallQuiltStandardLibraryAsync(GameInstance instance, string versionId,
            IProgress<LauncherProgress>? progress, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private TargetVersionCatalog RequirementsCatalog(Requirements requirements, int count = 6) => new(catalog,
        [new FakeLoaderProvider { Kind = LoaderKind.Fabric, LoaderVersions = [new("0.16.0")] }],
        new RequirementApis(count), new TestSettingsService(settings), requirements);

    [Fact]
    public async Task DefaultApiFallsBackWithoutChangingPinnedLoader()
    {
        var requirements = new Requirements(new() { ["api1"] = "0.17.0", ["api2"] = "0.16.0" });
        var context = new AgentToolContext();
        context.Build.PendingIssue = "old";
        var result = await LookupAsync(new ResolveTargetVersionsTool(RequirementsCatalog(requirements)), context,
            new { minecraftVersion = "1.21.8", loaderVersion = "0.16.0" });
        Assert.Null(result.ErrorCode);
        Assert.Null(context.Build.PendingIssue);
        Assert.Equal("0.16.0", context.Build.Target!.LoaderVersion);
        Assert.Equal("api2", context.Build.Target.Api!.VersionId);
        Assert.Equal(new[] { "api1", "api2", "api3" }, requirements.Read.OrderBy(id => id));
    }

    [Fact]
    public async Task ExactApiRejectsIncompatibleLoaderWithoutFallback()
    {
        var requirements = new Requirements(new() { ["api1"] = "0.17.0", ["api2"] = "0.16.0" });
        var context = new AgentToolContext();
        var result = await LookupAsync(new ResolveTargetVersionsTool(RequirementsCatalog(requirements)), context,
            new { minecraftVersion = "1.21.8", loaderVersion = "0.16.0", fabricApiVersion = "api1" });
        Assert.Equal("loader_incompatible", result.ErrorCode);
        Assert.Equal("loader_incompatible\n0.16.0\n0.17.0\nFabric API", context.Build.PendingIssue);
        Assert.Null(context.Build.Target);
        Assert.Equal(new[] { "api1" }, requirements.Read);
    }

    [Fact]
    public async Task UnknownRequirementsDoNotApproveAndFallbackIsBounded()
    {
        var requirements = new Requirements(new());
        var context = new AgentToolContext();
        var target = RequirementsCatalog(requirements, 15);
        var result = await LookupAsync(new ResolveTargetVersionsTool(target), context,
            new { minecraftVersion = "1.21.8", loaderVersion = "0.16.0" });
        Assert.Equal("api_search_pending", result.ErrorCode);
        Assert.StartsWith("api_search_pending\n12\n15\n", context.Build.PendingIssue);
        Assert.Equal(12, requirements.Read.Count);
        result = await LookupAsync(new ResolveTargetVersionsTool(target), context,
            new { minecraftVersion = "1.21.8", loaderVersion = "0.16.0" });
        Assert.Equal("api_unavailable", result.ErrorCode);
        Assert.Equal("api_unavailable", context.Build.PendingIssue);
        Assert.Equal(15, requirements.Read.Count);
        Assert.Null(context.Build.Target);
        Assert.Equal("api_unavailable", await target.ValidateAsync(
            new ResolvedTarget("t1", "1.21.8", LoaderKind.Fabric, "0.16.0",
                new() { VersionId = "api1", VersionNumber = "0.1" }), CancellationToken.None));
    }

    [Fact]
    public async Task DefaultSearchFindsTenthReleaseAndCachesSuccess()
    {
        var minimums = Enumerable.Range(1, 10).ToDictionary(i => $"api{i}",
            i => (string?)(i == 10 ? "0.16.0" : "0.16.10"));
        var requirements = new Requirements(minimums);
        var target = RequirementsCatalog(requirements, 10);
        var context = new AgentToolContext();
        var tool = new ResolveTargetVersionsTool(target);
        var result = await LookupAsync(tool, context,
            new { minecraftVersion = "1.20.1", loaderVersion = "0.16.0" });
        Assert.Null(result.ErrorCode);
        Assert.Equal("api10", context.Build.Target!.Api!.VersionId);
        Assert.Equal("0.16.0", context.Build.Target.LoaderVersion);
        var reads = requirements.Read.Count;
        result = await LookupAsync(tool, context, new { fabricApiVersion = "latest_stable" });
        Assert.Null(result.ErrorCode);
        Assert.Equal(reads, requirements.Read.Count);
    }

    [Fact]
    public async Task RestoreRequiresVerifiedCheckpointAndPreservesUnknownEvidence()
    {
        var minimums = Enumerable.Range(1, 15).ToDictionary(i => $"api{i}", i => (string?)"0.17.0");
        minimums["api1"] = null;
        var requirements = new Requirements(minimums);
        var target = RequirementsCatalog(requirements, 15);
        var context = new AgentToolContext();
        var tool = new ResolveTargetVersionsTool(target);
        var args = new { minecraftVersion = "1.20.1", loaderVersion = "0.16.0" };
        var result = await LookupAsync(tool, context, args);
        Assert.Equal("api_search_pending", result.ErrorCode);
        var fingerprint = context.Build.PendingIssue!.Split('\n')[5];
        var next = new AgentToolContext();
        var apis = await target.ApisAsync(next, "1.20.1", default);
        Assert.False(target.ApiSearch.Restore(next.Build, "1.20.1", "0.16.0", apis, 12, "wrong"));
        Assert.False(target.ApiSearch.Restore(next.Build, "1.20.1", "0.17.0", apis, 12, fingerprint));
        next.Build.SearchCheckpoint = context.Build.PendingIssue;
        result = await LookupAsync(tool, next, args);
        Assert.Equal("api_unavailable", result.ErrorCode);
        Assert.Null(next.Build.SearchCheckpoint);
        Assert.Equal(15, requirements.Read.Count);
        Assert.Null(next.Build.Target);
    }

    [Fact]
    public async Task ExhaustedKnownConflictsAreReportedAsIncompatible()
    {
        var requirements = new Requirements(Enumerable.Range(1, 13)
            .ToDictionary(i => $"api{i}", _ => (string?)"0.16.10"));
        var target = RequirementsCatalog(requirements, 13);
        var context = new AgentToolContext();
        var tool = new ResolveTargetVersionsTool(target);
        var args = new { minecraftVersion = "1.20.1", loaderVersion = "0.16.0" };
        Assert.Equal("api_search_pending", (await LookupAsync(tool, context, args)).ErrorCode);
        Assert.Equal("loader_incompatible", (await LookupAsync(tool, context, args)).ErrorCode);
        Assert.Null(context.Build.Target);
    }
}
