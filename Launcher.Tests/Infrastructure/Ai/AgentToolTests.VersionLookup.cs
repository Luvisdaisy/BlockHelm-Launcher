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
    private TargetVersionCatalog VersionLookupCatalog() => new(catalog,
        [new FakeLoaderProvider
        {
            Kind = LoaderKind.Fabric,
            LoaderVersions = [.. Enumerable.Range(1, 25).Select(i => new LoaderVersionInfo($"0.20.{i}")),
                new LoaderVersionInfo("0.16.0")]
        }], new VersionLookupModrinth(), new TestSettingsService(settings));

    private static async Task<ToolResult> LookupAsync(IAgentTool tool, AgentToolContext context, object args)
    {
        var json = JsonSerializer.SerializeToElement(args);
        return await tool.ExecuteAsync(json, context, new Progress<ToolProgress>(), CancellationToken.None);
    }

    [Fact]
    public async Task LoaderExactLookupSearchesBeyondFirstPageAndIgnoresOffset()
    {
        var tool = new GetLoaderVersionsTool(VersionLookupCatalog());
        var context = new AgentToolContext();
        var first = await LookupAsync(tool, context, new { minecraftVersion = "1.21.8", limit = 20 });
        using var page = JsonDocument.Parse(first.Content);
        Assert.Equal(20, page.RootElement.GetProperty("nextOffset").GetInt32());
        var result = await LookupAsync(tool, context, new
        {
            minecraftVersion = "1.21.8", loaderVersion = "0.16.0", offset = 20, limit = 1
        });
        using var found = JsonDocument.Parse(result.Content);
        Assert.Null(result.ErrorCode);
        Assert.Equal("0.16.0", Assert.Single(found.RootElement.GetProperty("loaderVersions").EnumerateArray())
            .GetProperty("version").GetString());
        var missing = await LookupAsync(tool, context, new { minecraftVersion = "1.21.8", loaderVersion = "0.16" });
        using var failure = JsonDocument.Parse(missing.Content);
        Assert.Equal("loader_version_not_found", missing.ErrorCode);
        Assert.NotEmpty(failure.RootElement.GetProperty("candidates").EnumerateArray());
        Assert.Equal("1.21.8", failure.RootElement.GetProperty("retry").GetProperty("minecraftVersion").GetString());
    }

    [Theory]
    [InlineData("api-id", "api-id")]
    [InlineData("0.129+1.21.8", "api-id")]
    [InlineData("latest_stable", "stable-id")]
    [InlineData("none", "none")]
    public async Task FabricApiAcceptsExactIdUniqueNumberAndKeywords(string input, string expected)
    {
        var result = await LookupAsync(new ResolveTargetVersionsTool(VersionLookupCatalog()), new(),
            new { minecraftVersion = "1.21.8", fabricApiVersion = input });
        using var output = JsonDocument.Parse(result.Content);
        Assert.Null(result.ErrorCode);
        Assert.Equal(expected, output.RootElement.GetProperty("fabricApiVersion").GetString());
    }

    [Theory]
    [InlineData("0.129", "fabric_api_version_not_found")]
    [InlineData("duplicate", "fabric_api_version_ambiguous")]
    public async Task FabricApiRejectsPartialAndAmbiguousNumbersWithRetryCandidates(string input, string error)
    {
        var context = new AgentToolContext();
        var result = await LookupAsync(new ResolveTargetVersionsTool(VersionLookupCatalog()), context,
            new { minecraftVersion = "1.21.8", fabricApiVersion = input });
        using var output = JsonDocument.Parse(result.Content);
        Assert.Equal(error, result.ErrorCode);
        Assert.NotEmpty(output.RootElement.GetProperty("candidates").EnumerateArray());
        var retry = output.RootElement.GetProperty("retry");
        Assert.Equal("1.21.8", retry.GetProperty("minecraftVersion").GetString());
        Assert.False(string.IsNullOrWhiteSpace(retry.GetProperty("fabricApiVersion").GetString()));
        Assert.Null(context.Build.Target);
    }

    private sealed class VersionLookupModrinth : IModrinthService
    {
        public Task<IReadOnlyList<ModrinthVersionInfo>> GetFabricApiVersionsAsync(string minecraftVersion,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ModrinthVersionInfo>>(
            [new() { VersionId = "api-id", VersionNumber = "0.129+1.21.8" },
             new() { VersionId = "stable-id", VersionNumber = "0.128", IsStable = true },
             new() { VersionId = "dup-a", VersionNumber = "duplicate" },
             new() { VersionId = "dup-b", VersionNumber = "duplicate" }]);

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
}
