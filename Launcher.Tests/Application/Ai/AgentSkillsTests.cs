/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Application.Services.Ai;

namespace Launcher.Tests.Application.Ai;

public sealed class AgentSkillsTests
{
    [Fact]
    public void InstructionsFollowTheOfferedToolsAndTheirMetadata()
    {
        var description = AgentSkills.Describe([Tool("search_mods"), Tool("get_mod_versions")]);

        Assert.Contains("search_mods", description);
        Assert.Contains("get_mod_versions", description);
        Assert.Contains("ReadOnly", description);
        Assert.Contains("search_mods → get_mod_versions", description);
        Assert.Contains("候选匹配不证明依赖全部兼容", description);
        Assert.DoesNotContain("create_instance", description);
        Assert.DoesNotContain("launch_instance", description);
    }

    [Fact]
    public void NoToolsMeansNoSkillsAndUnknownToolsDoNotAcquireDomainInstructions()
    {
        Assert.Empty(AgentSkills.Describe([]));
        var description = AgentSkills.Describe([Tool("custom_tool")]);
        Assert.Contains("Unknown", description);
        Assert.DoesNotContain("可用检索路径", description);
        Assert.DoesNotContain("候选匹配", description);
    }

    private static AgentToolDefinition Tool(string name) =>
        new(name, "", JsonSerializer.SerializeToElement(new { }));
}
