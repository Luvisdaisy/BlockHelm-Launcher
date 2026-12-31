/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Application.Services.Ai;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;
using System.Text.Json;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed class BuildRequestTests
{
    [Theory]
    [InlineData("帮我检查一下刚刚创建的实例，列出实际安装的模组，看看和最终确认的方案有没有差异。只检查，不要修改。")]
    [InlineData("核对已创建的实例有没有遗漏、重复安装或者额外安装的依赖")]
    [InlineData("Inspect the previously created instance and list installed mods")]
    public void InspectionDoesNotAuthorizeCreationOrAdvice(string prompt)
    {
        var request = new BuildRequest();
        var history = new ChatSession(Guid.NewGuid(),
        [
            new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, ChatRole.User,
                [new(ChatPartKind.Text, ChatPartState.Done, "创建一个实例")])
        ]);
        request.Read(history, prompt);
        Assert.True(request.InspectBuild);
        Assert.False(request.Active);
        Assert.False(request.WantsCreation);
        Assert.False(request.AdviceOnly);
    }

    [Theory]
    [InlineData("帮我创建一个实例，并检查模组兼容性")]
    [InlineData("按照目前的方案创建实例，实例名称叫 Potato-PC。")]
    public void ExplicitCreationStillRequestsCreation(string prompt)
    {
        var request = new BuildRequest();
        request.Read(ChatSession.Create(), prompt);
        Assert.False(request.InspectBuild);
        Assert.True(request.Active);
        Assert.True(request.WantsCreation);
    }

    [Fact]
    public void ReviewKeepsUsefulAdviceAndRemovesUnsupportedClaims()
    {
        var build = new AgentBuildState(new AgentTaskLifetime());
        build.Request.Read(ChatSession.Create(), "推荐 Minecraft 1.20.1 的优化模组，只看方案。");
        var parts = build.Request.Review(build,
            "建议先使用性能优化模组。正在安装模组。0.16.0 不存在，必须升级。地图模组可以按需选择。",
            false, false)!;
        var advice = Assert.Single(parts.Where(p => p.Kind == ChatPartKind.Text)).Text;
        Assert.Contains("性能优化模组", advice);
        Assert.Contains("地图模组", advice);
        Assert.DoesNotContain("正在安装", advice);
        Assert.DoesNotContain("不存在", advice);
        Assert.Contains(parts, p => p.Kind == ChatPartKind.BuildStatus);
    }

    private static ChatSession ConflictHistory(string status = "loader_incompatible\n0.16.0\n0.16.10\nFabric API")
    {
        return new(Guid.NewGuid(),
        [
            new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, ChatRole.User,
                [new(ChatPartKind.Text, ChatPartState.Done,
                    "Minecraft 1.20.1，Fabric Loader 固定在 0.16.0，Fabric API 请选择兼容这个版本的。推荐优化模组。")]),
            new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, ChatRole.User,
                [new(ChatPartKind.Text, ChatPartState.Done, "按照目前的方案创建实例，实例名称叫 Potato-PC。")]),
            new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, ChatRole.Assistant,
                [new(ChatPartKind.BuildStatus, ChatPartState.Done, status)])
        ]);
    }

    [Theory]
    [InlineData("同意更改版本，就按照目前的方案创建实例，实例名称叫 Potato-PC。")]
    [InlineData("同意调整 Loader 并保留原约束其他字段")]
    [InlineData("同意将加载器版本更改为 0.16.10。")]
    public void ExplicitConsentChangesOnlyTheConflictingLoader(string prompt)
    {
        var request = new BuildRequest();
        request.Read(ConflictHistory(), prompt);
        Assert.Equal("1.20.1", request.Minecraft);
        Assert.Equal("0.16.10", request.LoaderVersion);
        Assert.Equal("Potato-PC", request.InstanceName);
        Assert.True(request.NeedsMods);
        Assert.True(request.Constraints.FabricApiRequired);
        Assert.True(request.WantsCreation);
        Assert.Null(request.VersionConflict);
        using var wrong = JsonDocument.Parse("""{"minecraftVersion":"1.20.4","loaderVersion":"0.16.10"}""");
        Assert.Throws<ToolException>(() => request.CheckArguments("resolve_target_versions", wrong.RootElement));
    }

    [Theory]
    [InlineData("继续")]
    [InlineData("继续搜索")]
    [InlineData("继续查找兼容版本")]
    [InlineData("不同意更改版本，就按照目前的方案创建实例")]
    [InlineData("不要调整 Loader")]
    [InlineData("同意更改版本，但不要升级 Loader")]
    public void FollowUpsWithoutConsentKeepThePin(string prompt)
    {
        var request = new BuildRequest();
        request.Read(ConflictHistory(), prompt);
        Assert.Equal("0.16.0", request.LoaderVersion);
        Assert.Equal("1.20.1", request.Minecraft);
        Assert.True(request.Active);
        Assert.NotNull(request.VersionConflict);
    }

    [Theory]
    [InlineData("api_search_pending")]
    [InlineData("api_unavailable")]
    [InlineData("loader_incompatible\n0.16.0\n0.15.0\nFabric API")]
    public void StaleOrInvalidStatusCannotAuthorizeAChange(string status)
    {
        var request = new BuildRequest();
        request.Read(ConflictHistory(status), "同意更改版本，就按照目前的方案创建实例。");
        Assert.Equal("0.16.0", request.LoaderVersion);
        Assert.Null(request.VersionConflict);
    }

    [Fact]
    public void AssistantTextAndUserStatusCannotAuthorizeAChange()
    {
        var history = ConflictHistory();
        var messages = history.Messages.ToArray();
        messages[^1] = messages[^1] with { Role = ChatRole.Assistant,
            Parts = [new(ChatPartKind.Text, ChatPartState.Done, "loader_incompatible\n0.16.0\n0.16.10\nFabric API")] };
        var request = new BuildRequest();
        request.Read(history with { Messages = messages }, "同意更改版本，就按照目前的方案创建实例。");
        Assert.Equal("0.16.0", request.LoaderVersion);
        Assert.Null(request.VersionConflict);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExplicitFabricApiChoiceCannotBeOverridden(bool required)
    {
        var request = new BuildRequest();
        request.Read(ChatSession.Create(), required
            ? "创建 Minecraft 1.20.1 实例，使用 Fabric API。"
            : "创建 Minecraft 1.20.1 实例，不要使用 Fabric API。");
        Assert.Equal(required, request.Constraints.FabricApiRequired);
        using var args = JsonDocument.Parse(required ? """{"fabricApiVersion":"none"}""" : """{"fabricApiVersion":"latest_stable"}""");
        Assert.Throws<ToolException>(() => request.CheckArguments("resolve_target_versions", args.RootElement));
    }

    [Theory]
    [InlineData("这个模组保证不会触发服务器反作弊。")]
    [InlineData("完全公平（无服务器检测风险）。")]
    [InlineData("This is guaranteed safe from anti-cheat.")]
    public void ReviewWithholdsAbsoluteAntiCheatGuarantees(string text)
    {
        var build = new AgentBuildState(new AgentTaskLifetime());
        var parts = build.Request.Review(build, text, false, false)!;
        Assert.Contains(parts, p => p.Kind == ChatPartKind.BuildStatus && p.Text == "server_rules_unverified");
        Assert.DoesNotContain(parts, p => p.Kind == ChatPartKind.Text);
    }

    [Fact]
    public void ReviewPreservesConflictAdviceAndHostStatusWithoutFalseProgress()
    {
        var build = new AgentBuildState(new AgentTaskLifetime())
        {
            PendingIssue = "loader_incompatible\n0.16.0\n0.16.10\nFabric API"
        };
        build.Request.Read(ConflictHistory(), "继续搜索");
        var parts = build.Request.Review(build,
            "可将 Loader 调整至 0.16.10 后重新核验。正在安装实例。", false, false)!;
        Assert.Contains(parts, p => p.Kind == ChatPartKind.Text && p.Text.Contains("0.16.10"));
        Assert.DoesNotContain(parts, p => p.Text.Contains("正在安装"));
        Assert.Contains(parts, p => p.Kind == ChatPartKind.BuildStatus && p.Text == build.PendingIssue);
    }
}
