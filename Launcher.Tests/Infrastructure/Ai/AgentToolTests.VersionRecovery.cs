/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed partial class AgentToolTests
{
    private sealed class ReplayRequirements : IFabricLoaderRequirements
    {
        public Task<string?> GetApiMinimumAsync(string minecraftVersion, string versionId, CancellationToken ct) =>
            Task.FromResult<string?>(versionId == "SKPWumQf" ? "0.15.6" : "0.16.10");

        public string? ReadInstalledMinimum(GameInstance instance, LocalMod mod) => null;
    }

    private void ReplayCatalog(int count, int? compatibleAt)
    {
        script.FabricApiCatalog = JsonSerializer.Serialize(Enumerable.Range(1, count).Select(index => new
        {
            id = index == compatibleAt ? "SKPWumQf" : $"api{index}",
            version_number = index == compatibleAt ? "0.92.3+1.20.1" : $"release{index}",
            version_type = "release", files = new[] { new { } }
        }));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(16)]
    public async Task ReplayedPinsFindHistoricalApiAndReachApprovalWithNoSilentUpgrade(int compatibleAt)
    {
        ReplayCatalog(29, compatibleAt);
        var requirements = new ReplayRequirements();
        script.Text("建议使用优化模组。");
        var history = await RunAsync(_ => throw new InvalidOperationException(), prompt: AdviceRequest);
        var before = Results.Count();
        script.Call("get_mod_recommendations", new { });
        script.Text("可选地图和方块信息。");
        history = await RunAsync(_ => throw new InvalidOperationException(), history: history,
            prompt: "我还想要一个小地图和一个能查看方块信息的功能。帮我重新整理一下方案。");
        Assert.Single(Results.Skip(before).Where(t => t.Name == "get_mod_recommendations"));
        if (compatibleAt > 12)
            script.Call("resolve_target_versions", new { minecraftVersion = "1.20.1", loaderVersion = "0.16.0" });
        script.Text("建议使用已匹配的正式版。");
        history = await RunAsync(_ => throw new InvalidOperationException(), history: history,
            prompt: LoaderRequest, requirements: requirements);
        Assert.Contains("0.92.3+1.20.1", Results.Last().Result);
        QueueApproval();
        await RunAsync(_ => ApprovalDecision.Rejected, history: history, prompt: CreateRequest, requirements: requirements);
        var plan = Assert.Single(Approvals).Tool!.Preview!.Plan!;
        Assert.Equal("SKPWumQf", plan.FabricApiId);
        Assert.Equal("0.16.0", plan.LoaderVersion);
        Assert.Empty(instances.CreatedInstances);
    }

    [Fact]
    public async Task ConflictReachesModelAndExplicitConsentChangesOnlyTheSuggestedLoader()
    {
        ReplayCatalog(3, null);
        var requirements = new ReplayRequirements();
        script.Text("可以保留游戏版本，调整加载器。");
        var history = await RunAsync(_ => throw new InvalidOperationException(),
            prompt: "Minecraft 1.20.1，" + LoaderRequest + CreateRequest, requirements: requirements);
        Assert.Contains("loader_incompatible", Assert.Single(script.Requests).GetRawText());
        Assert.Contains(history.Messages[^1].Parts, p => p.Kind == ChatPartKind.BuildStatus && p.Text.StartsWith("loader_incompatible"));
        Assert.Contains(history.Messages[^1].Parts, p => p.Kind == ChatPartKind.Text && p.Text.Contains("保留游戏版本"));
        Assert.Empty(Approvals);
        QueueApproval();
        await RunAsync(_ => ApprovalDecision.Rejected, history: history, requirements: requirements,
            prompt: "同意更改版本，就按照目前的方案创建实例，实例名称叫 Potato-PC。");
        var plan = Assert.Single(Approvals).Tool!.Preview!.Plan!;
        Assert.Equal("1.20.1", plan.Minecraft);
        Assert.Equal("0.16.10", plan.LoaderVersion);
        Assert.Equal("Potato-PC", plan.InstanceName);
        Assert.Empty(instances.CreatedInstances);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingSearchRemainsReadOnlyWhenModelIsOfflineOrIgnoresTheBudget(bool offline)
    {
        ReplayCatalog(50, null);
        script.Offline = offline;
        for (var i = 0; i < 4; i++)
            script.Call("resolve_target_versions", new { minecraftVersion = "1.20.1", loaderVersion = "0.16.0" });
        var history = await RunAsync(_ => throw new InvalidOperationException(),
            prompt: "Minecraft 1.20.1，" + LoaderRequest + CreateRequest, requirements: new ReplayRequirements());
        var status = Assert.Single(history.Messages[^1].Parts);
        Assert.Equal(ChatPartKind.BuildStatus, status.Kind);
        Assert.StartsWith(offline ? "api_search_pending\n12\n50" : "api_search_pending\n36\n50", status.Text);
        Assert.Empty(Approvals);
        Assert.Empty(instances.CreatedInstances);
    }

    private void QueueApproval()
    {
        script.Call("search_mods", new { query = "a" });
        script.Call("get_mod_versions", new { projectId = "a" });
        script.Call("create_instance", new { instanceName = "Potato-PC", targetId = "t1", versionIds = new[] { "a" } });
    }
}
