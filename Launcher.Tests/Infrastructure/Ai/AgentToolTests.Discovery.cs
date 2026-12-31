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
    private static AgentToolDefinition[] DiscoveryTools() => new[]
    {
        "list_instances", "inspect_instance", "set_instance_memory", "set_instance_java", "inspect_launch",
        "authorize_launch_option", "launch_instance", "read_launch_diagnostics"
    }.Select(name => new AgentToolDefinition(name, "", JsonSerializer.SerializeToElement(new
    {
        type = "object", properties = new { instanceName = new { type = "string" } }
    }))).ToArray();

    [Fact]
    public void DiscoveryRequiresAnObservedTargetAndInspectionBeforeSettings()
    {
        var instance = new GameInstance { Name = "Pack", VersionName = "Pack", MinecraftVersion = "1.20.1" };
        var context = new AgentToolContext();
        var tools = DiscoveryTools();
        Assert.Contains(AgentToolAvailability.Select(context, tools), t => t.Name == "list_instances");
        Assert.DoesNotContain(AgentToolAvailability.Select(context, tools), t => t.Name == "inspect_instance");

        context.Instances = [instance];
        var before = AgentToolAvailability.Select(context, tools);
        Assert.Contains(before, t => t.Name == "inspect_instance");
        Assert.Contains(before, t => t.Name == "inspect_launch");
        Assert.DoesNotContain(before, t => t.Name == "set_instance_memory" || t.Name == "launch_instance");

        context.Inspection = new(instance, "fingerprint", [], new { }, 4096);
        var after = AgentToolAvailability.Select(context, tools);
        Assert.Contains(after, t => t.Name == "set_instance_memory");
        Assert.DoesNotContain(before, t => t.Name == "set_instance_memory");
    }

    [Fact]
    public void LinkedDiscoveryBindsTheTargetWithoutChangingTheRegistryOrGrantingWrites()
    {
        var instance = new GameInstance { Name = "Pack", VersionName = "Pack", MinecraftVersion = "1.20.1" };
        var context = new AgentToolContext { LinkedInstance = AgentInstanceContext.Create(instance, new LauncherSettings()) };
        var tools = DiscoveryTools();
        var request = new BuildRequest();
        request.Read(ChatSession.Create(), "启动并验收效果");
        context.Tasks.Plan(request, "启动并验收效果");
        var offered = AgentToolAvailability.Select(context, tools);
        var inspect = Assert.Single(offered.Where(t => t.Name == "inspect_launch"));
        Assert.Equal("Pack", inspect.Parameters.GetProperty("properties").GetProperty("instanceName")
            .GetProperty("enum")[0].GetString());
        Assert.False(tools.Single(t => t.Name == "inspect_launch").Parameters.GetProperty("properties")
            .GetProperty("instanceName").TryGetProperty("enum", out _));
        Assert.DoesNotContain(offered, t => t.Name is "launch_instance" or "set_instance_memory" or "read_launch_diagnostics");

        context.LaunchState.Intent = new(instance, "fingerprint", LaunchExtras.None);
        var launch = AgentToolAvailability.Select(context, tools);
        Assert.Contains(launch, t => t.Name == "launch_instance");
        Assert.DoesNotContain(launch, t => t.Name == "read_launch_diagnostics");
        Assert.DoesNotContain(offered, t => t.Name == "launch_instance");
    }

    [Theory]
    [InlineData("验收刚刚创建的实例，只检查不要修改", true)]
    [InlineData("核验刚刚创建的实例并启动验证", false)]
    [InlineData("你来核验一次启动", false)]
    [InlineData("测试调整一个最佳的内存设置", false)]
    public void BuildInspectionDoesNotConsumeLaunchOrSettingsRequests(string prompt, bool inspectBuild)
    {
        var request = new BuildRequest();
        request.Read(ChatSession.Create(), prompt);
        Assert.Equal(inspectBuild, request.InspectBuild);
        Assert.False(request.WantsCreation);
    }
}
