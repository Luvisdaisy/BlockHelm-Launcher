/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;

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
}
