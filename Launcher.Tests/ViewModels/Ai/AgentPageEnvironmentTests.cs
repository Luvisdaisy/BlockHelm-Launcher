/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.App.Models;
using Launcher.App.Services;

namespace Launcher.Tests.ViewModels.Ai;

public sealed class AgentPageEnvironmentTests
{
    [Theory]
    [InlineData(NavigationCatalog.HomePage)]
    [InlineData(NavigationCatalog.GameSettingsPage)]
    public void SelectedInstanceIsOnlyAHintOnRelevantPages(string page)
    {
        var environment = AgentPageEnvironment.Capture(page, "  Survival  ");
        Assert.Equal(page, environment.Page);
        Assert.Equal("Survival", environment.SelectedInstanceName);
    }

    [Theory]
    [InlineData(NavigationCatalog.ResourcesPage, "Survival")]
    [InlineData(NavigationCatalog.AiPage, "Survival")]
    [InlineData(NavigationCatalog.HomePage, @"C:\Users\Player")]
    [InlineData(NavigationCatalog.GameSettingsPage, "../instance")]
    [InlineData(NavigationCatalog.HomePage, "bad\nname")]
    [InlineData(NavigationCatalog.HomePage, "token=private")]
    [InlineData(NavigationCatalog.GameSettingsPage, null)]
    public void UnrelatedOrUnsafeNamesAreOmitted(string page, string? name)
    {
        Assert.Null(AgentPageEnvironment.Capture(page, name).SelectedInstanceName);
    }
}
