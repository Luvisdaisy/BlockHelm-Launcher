/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Application.Services.Ai;

namespace Launcher.Tests.Application.Ai;

public sealed class AgentToolMetadataTests
{
    [Fact]
    public void EveryProductionToolHasDistinctNameAndKnownMetadata()
    {
        // Tool constructors only capture dependencies. No services are invoked by this contract.
        var types = typeof(AgentTool).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && typeof(IAgentTool).IsAssignableFrom(type)).ToArray();
        var tools = types.Select(type =>
        {
            var constructor = Assert.Single(type.GetConstructors());
            var args = constructor.GetParameters().Select(_ => (object?)null).ToArray();
            return (IAgentTool)constructor.Invoke(args);
        }).ToArray();

        Assert.NotEmpty(tools);
        Assert.Equal(tools.Length, tools.Select(tool => tool.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.All(tools, tool =>
        {
            Assert.NotEqual(AgentToolDomain.Unknown, tool.Metadata.Domain);
            Assert.NotEqual(AgentToolCapability.None, tool.Metadata.Capabilities);
            Assert.NotEqual(AgentToolRisk.Unknown, tool.Metadata.Risk);
        });
    }

    [Theory]
    [InlineData("list_instances", AgentToolRisk.ReadOnly)]
    [InlineData("prepare_instance", AgentToolRisk.SessionState)]
    [InlineData("create_instance", AgentToolRisk.ManagedWrite)]
    [InlineData("launch_instance", AgentToolRisk.ProcessExecution)]
    [InlineData("custom_tool", AgentToolRisk.Unknown)]
    public void RiskClassificationIsExplicitAndUnknownToolsRemainConservative(string name, AgentToolRisk risk)
    {
        Assert.Equal(risk, AgentToolMetadataCatalog.Describe(name).Risk);
    }
}
