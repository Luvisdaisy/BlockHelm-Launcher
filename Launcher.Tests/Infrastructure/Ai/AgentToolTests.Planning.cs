/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed partial class AgentToolTests
{
    private const string AdviceRequest = "8GB 内存，核显，想玩 Minecraft 1.20.1。推荐优化模组，先给我看看方案，不要安装。";
    private const string LoaderRequest = "加载器我想用 Fabric，Fabric Loader 固定在 0.16.0，Fabric API 请选择兼容这个版本的。所有模组尽量使用正式版。";
    private const string CreateRequest = "好的，就按照目前的方案创建实例，实例名称叫 Potato-PC。";

    private async Task<ChatSession> PlanWithPinsAsync()
    {
        script.Text("建议使用 Alpha。");
        var first = await RunAsync(_ => throw new InvalidOperationException(), prompt: AdviceRequest);
        Assert.Contains(first.Messages.Last().Parts, p => p.Kind == ChatPartKind.BuildStatus && p.Text == "unverified_advice");
        script.Text("建议使用 Alpha 并添加地图。");
        var second = await RunAsync(_ => throw new InvalidOperationException(), history: first,
            prompt: "还想要小地图和方块信息，帮我重新整理方案。");
        script.Call("get_loader_versions", new { minecraftVersion = "1.20.1", loader = "fabric", limit = 1 });
        script.Text("经核实，0.16.0 不存在，必须升级到 1.20.4。");
        var third = await RunAsync(_ => throw new InvalidOperationException(), history: second, prompt: LoaderRequest);
        var status = Assert.Single(third.Messages.Last().Parts);
        Assert.Equal(ChatPartKind.BuildStatus, status.Kind);
        Assert.Contains("Minecraft 1.20.1 · Fabric 0.16.0", status.Text);
        Assert.Contains("0.16.0", Results.Last().Result);
        Assert.DoesNotContain("必须升级", JsonSerializer.Serialize(third, AgentPrompt.Json));
        return third;
    }

    [Theory]
    [InlineData("1.20.4", "0.16.0", "0.93.0+")]
    [InlineData("1.20.1", "0.20.1", "0.92.13+1.20.1")]
    public async Task IncorrectModelTargetAndTextOnlyRetriesCannotReportCreation(string game, string loader, string api)
    {
        var history = await PlanWithPinsAsync();
        script.Call("resolve_target_versions", new { minecraftVersion = game, loaderVersion = loader, fabricApiVersion = api });
        script.Text("实例创建成功。");
        script.Text("正在安装模组。");
        script.Text("已完成。");
        var failed = await RunAsync(_ => throw new InvalidOperationException(), history: history, prompt: CreateRequest);
        Assert.Equal("user_version_conflict", Results.Last().ErrorCode);
        Assert.Equal("version_conflict", Assert.Single(failed.Messages.Last().Parts).Text);
        foreach (var prompt in new[] { "重试", "是", "开始" })
        {
            var count = script.Requests.Count;
            script.Text("正在重新创建实例，请稍候。");
            failed = await RunAsync(_ => throw new InvalidOperationException(), history: failed, prompt: prompt);
            Assert.Equal("mods_missing", Assert.Single(failed.Messages.Last().Parts).Text);
            Assert.InRange(script.Requests.Count - count, 1, 3);
        }
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.MessageUpdate && e.Delta?.Contains("创建") == true);
        Assert.Empty(Approvals);
        Assert.Empty(instances.CreatedInstances);
    }

    [Fact]
    public async Task CorrectionCanReachActualApprovalWithOriginalPinsAndRejectWithoutWriting()
    {
        var history = await PlanWithPinsAsync();
        script.Text("正在创建 Potato-PC。");
        script.Call("search_mods", new { query = "a" });
        script.Call("get_mod_versions", new { projectId = "a" });
        script.Call("create_instance", new { instanceName = "Potato-PC", targetId = "t1", versionIds = new[] { "a" } });
        await RunAsync(_ => ApprovalDecision.Rejected, history: history, prompt: CreateRequest);
        var plan = Assert.Single(Approvals).Tool!.Preview!.Plan!;
        Assert.Equal("Potato-PC", plan.InstanceName);
        Assert.Equal("1.20.1", plan.Minecraft);
        Assert.Equal("0.16.0", plan.LoaderVersion);
        Assert.Equal("a", Assert.Single(plan.Mods).VersionId);
        Assert.Empty(instances.CreatedInstances);
    }

    [Fact]
    public async Task ExplicitPinChangeSurvivesShortRepliesButAnAssistantSuggestionDoesNot()
    {
        var history = await PlanWithPinsAsync();
        foreach (var answer in new[] { "B", "A" })
        {
            script.Text("0.16.0 不存在，请使用 0.17.0。");
            history = await RunAsync(_ => throw new InvalidOperationException(), history: history, prompt: answer);
            Assert.Contains("Fabric 0.16.0", history.Messages.Last().Parts.Last().Text);
        }
        script.Text("建议使用 Alpha。");
        var updated = await RunAsync(_ => throw new InvalidOperationException(), history: history,
            prompt: "Fabric Loader 改为 0.17.0");
        Assert.Contains("Fabric 0.17.0", updated.Messages.Last().Parts.Last().Text);
    }

    [Fact]
    public async Task AdviceOnlyAndMissingModSelectionCannotCreateAnEmptyInstance()
    {
        var history = await PlanWithPinsAsync();
        var empty = new { instanceName = "Potato-PC", targetId = "t1", versionIds = Array.Empty<string>() };
        script.Call("create_instance", empty);
        var advice = await RunAsync(_ => throw new InvalidOperationException(), history: history, prompt: "只看方案，不要安装");
        Assert.Equal("tools_disabled", Results.Last().ErrorCode);
        script.Call("create_instance", empty);
        await RunAsync(_ => throw new InvalidOperationException(), history: advice, prompt: CreateRequest);
        Assert.Equal("mod_selection_required", Results.Last().ErrorCode);
        Assert.Empty(Approvals);
        Assert.Empty(instances.CreatedInstances);
    }

    [Fact]
    public async Task NewBuildWhileLinkedExplainsScopeAndCannotModifyTheLinkedInstance()
    {
        var pack = LinkPack();
        var history = await RunAsync(_ => throw new InvalidOperationException(), prompt: CreateRequest);
        Assert.Equal("linked_instance", Assert.Single(history.Messages.Last().Parts).Text);
        Assert.Empty(script.Requests);
        Assert.Same(pack, Assert.Single(instances.CreatedInstances));
    }
}
