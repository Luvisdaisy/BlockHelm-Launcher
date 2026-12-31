/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Application.Services.Ai;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed partial class AgentToolTests
{
    private sealed class ModRequirements : IFabricLoaderRequirements
    {
        public bool Known { get; set; }
        public Task<string?> GetApiMinimumAsync(string minecraftVersion, string versionId, CancellationToken ct) =>
            Task.FromResult<string?>("0.15.6");
        public Task<string?> GetModMinimumAsync(string minecraftVersion, string projectId, string versionId, CancellationToken ct) =>
            Task.FromResult<string?>(versionId == "a" ? Known ? "0.19.4" : null : "0.15.11");
        public string? ReadInstalledMinimum(GameInstance instance, LocalMod mod) =>
            mod.FileName == "a.jar" ? "0.19.4" : null;
    }

    [Fact]
    public async Task RollbackRetryRestoresIntentRechecksFilesAndRequiresFreshApproval()
    {
        var requirements = new ModRequirements();
        script.Call("search_mods", new { query = "a" });
        script.Call("get_mod_versions", new { projectId = "a" });
        script.Call("create_instance", new { targetId = "t1", instanceName = "Potato-PC-V4", versionIds = new[] { "a", "lib" } });
        var history = await RunAsync(_ => ApprovalDecision.Once, requirements: requirements,
            prompt: "创建 Minecraft 1.20.1 实例，Fabric Loader 固定在 0.16.0，实例名称叫 Potato-PC-V4。");
        var previous = Assert.Single(Approvals).Tool!.Preview!;
        Assert.Equal(["Alpha"], previous.UnknownLoaderRequirements);
        Assert.Contains(history.Messages[^1].Parts, p => p.Kind == ChatPartKind.Rollback && p.Error == ChatError.RolledBack);
        Assert.Contains(history.Messages[^1].Parts, p => p.Kind == ChatPartKind.BuildStatus &&
            p.Text == "mod_rollback\n0.16.0\n0.19.4\na.jar");
        Assert.Empty(instances.CreatedInstances);
        requirements.Known = true;
        script.Call("create_instance", new { targetId = "t1", instanceName = "Potato-PC-V4", versionIds = new[] { "a-1" } });
        var retried = await RunAsync(_ => ApprovalDecision.Rejected, history: history, prompt: "重试一次", requirements: requirements);
        var revised = Assert.Single(Approvals.Skip(1)).Tool!.Preview!.Plan!;
        Assert.NotEqual(previous.Plan!.PlanId, revised.PlanId);
        Assert.Equal("0.16.0", revised.LoaderVersion);
        Assert.Equal("a-1", Assert.Single(revised.Mods).VersionId);
        Assert.Equal("rejected", retried.Messages[^1].Parts[0].Text);
        Assert.Empty(instances.CreatedInstances);
    }

    [Fact]
    public async Task RestoredChoiceCannotBypassLoaderPreflight()
    {
        var requirements = new ModRequirements();
        script.Call("search_mods", new { query = "a" });
        script.Call("get_mod_versions", new { projectId = "a" });
        script.Text("推荐 Alpha。");
        var history = await RunAsync(_ => throw new InvalidOperationException(), requirements: requirements,
            prompt: "Minecraft 1.20.1，Fabric Loader 固定在 0.16.0，先给方案，不要安装。");
        requirements.Known = true;
        script.Call("create_instance", new { targetId = "t1", instanceName = "Potato-PC", versionIds = new[] { "a" } });
        var result = await RunAsync(_ => throw new InvalidOperationException(), history: history,
            prompt: CreateRequest, requirements: requirements);
        Assert.Contains(Results, r => r.ErrorCode == "mod_incompatible");
        Assert.Contains(result.Messages[^1].Parts, p => p.Text.StartsWith("mod_incompatible"));
        Assert.Empty(Approvals);
        Assert.Empty(instances.CreatedInstances);
    }

    [Fact]
    public async Task ApprovalShowsEarlierSuggestionsButExcludesOptionalAndRemovedItems()
    {
        script.Text("### 推荐方案\n- **Sodium**\n- **Mod Menu**\n- **Xaero's Minimap**\n- AppleSkin（可选）\n### 排除项\n- JEI");
        var history = await RunAsync(_ => throw new InvalidOperationException(), prompt: AdviceRequest);
        script.Text("调整版本。");
        history = await RunAsync(_ => throw new InvalidOperationException(), history: history, prompt: LoaderRequest);
        catalog.ModATitle = "Sodium";
        QueueApproval();
        await RunAsync(_ => ApprovalDecision.Rejected, history: history, prompt: "小地图就不要了，" + CreateRequest);
        var preview = Assert.Single(Approvals).Tool!.Preview!;
        Assert.Equal(["Mod Menu"], preview.OmittedSuggestions);
        Assert.Equal("Sodium", Assert.Single(preview.Plan!.Mods).Title);
    }
}
