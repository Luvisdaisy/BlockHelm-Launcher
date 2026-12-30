/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed partial class AgentToolTests
{
    [Fact]
    public async Task SearchModsBatchKeepsQueryMappingAndRegistersReturnedProjects()
    {
        var context = new AgentToolContext();
        context.Build.Discovery.Activate("1.20.1", LoaderKind.Fabric, "0.17.0", null);
        var tool = new SearchModsTool(catalog);
        using var args = JsonDocument.Parse("""{"queries":["first a","second b","third a"]}""");
        var result = await tool.ExecuteAsync(args.RootElement, context, new Progress<ToolProgress>(), CancellationToken.None);
        using var output = JsonDocument.Parse(result.Content);
        var root = output.RootElement;
        Assert.InRange(result.Content.Length, 1, AgentPrompt.ToolCharacters);
        Assert.Equal(new[] { "a", "b" }, root.GetProperty("projects").EnumerateArray()
            .Select(p => p.GetProperty("projectId").GetString()));
        Assert.Equal(new[] { 0, 1, 0 }, root.GetProperty("queries").EnumerateArray()
            .Select(q => q.GetProperty("projectIndices")[0].GetInt32()));
        Assert.True(context.Build.Projects.ContainsKey("a"));
        Assert.True(context.Build.Projects.ContainsKey("b"));
    }

    [Fact]
    public async Task SearchModsSingleKeepsOriginalResultShape()
    {
        var context = new AgentToolContext();
        context.Build.Discovery.Activate("1.20.1", LoaderKind.Fabric, "0.17.0", null);
        using var args = JsonDocument.Parse("""{"query":"first a"}""");
        var result = await new SearchModsTool(catalog).ExecuteAsync(args.RootElement, context,
            new Progress<ToolProgress>(), CancellationToken.None);
        using var output = JsonDocument.Parse(result.Content);
        Assert.False(output.RootElement.TryGetProperty("queries", out _));
        Assert.Equal("a", output.RootElement.GetProperty("projects")[0].GetProperty("projectId").GetString());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"query":"a","queries":["b"]}""")]
    [InlineData("""{"queries":[]}""")]
    [InlineData("""{"queries":["a","A"]}""")]
    [InlineData("""{"queries":["a","b","c","d","e","f"]}""")]
    [InlineData("""{"queries":[" "]}""")]
    public async Task SearchModsRejectsInvalidBatchBeforeUpdatingDiscovery(string json)
    {
        var context = new AgentToolContext();
        context.Build.Discovery.Activate("1.20.1", LoaderKind.Fabric, "0.17.0", null);
        using var args = JsonDocument.Parse(json);
        await Assert.ThrowsAsync<ToolException>(() => new SearchModsTool(catalog).ExecuteAsync(
            args.RootElement, context, new Progress<ToolProgress>(), CancellationToken.None));
        Assert.Empty(context.Build.Projects);
    }

    [Fact]
    public async Task SearchModsBatchCancellationLeavesDiscoveryUntouched()
    {
        var context = new AgentToolContext();
        context.Build.Discovery.Activate("1.20.1", LoaderKind.Fabric, "0.17.0", null);
        using var args = JsonDocument.Parse("""{"queries":["a","b"]}""");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SearchModsTool(catalog).ExecuteAsync(
            args.RootElement, context, new Progress<ToolProgress>(), cancellation.Token));
        Assert.Empty(context.Build.Projects);
    }
}
