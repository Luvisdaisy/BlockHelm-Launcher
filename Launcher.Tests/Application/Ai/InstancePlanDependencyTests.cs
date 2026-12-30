/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Application.Services.Ai;
using Launcher.Domain.Models;

namespace Launcher.Tests.Application.Ai;

public sealed class InstancePlanDependencyTests
{
    [Theory]
    [InlineData(false, "selected", false)]
    [InlineData(false, "other", true)]
    [InlineData(true, "selected", false)]
    [InlineData(true, "other", true)]
    [InlineData(true, "", false)]
    public void ExplicitDependencyMustMatchSelectedVersion(bool fabricApi, string required, bool conflict)
    {
        var dependency = new ResourceProject { ProjectId = "dependency", Slug = fabricApi ? "fabric-api" : "dependency" };
        var target = new ResolvedTarget("target", "1.21", LoaderKind.Fabric, "loader",
            new ModrinthVersionInfo { VersionId = "selected" });
        List<ModChoice> choices =
        [
            new(new ResourceProject { ProjectId = "mod" }, new ResourceProjectVersion
            {
                VersionId = "mod-version",
                RequiredDependencies = [new() { Project = dependency, VersionId = required }]
            })
        ];
        if (!fabricApi)
            choices.Add(new(dependency, new ResourceProjectVersion { VersionId = "selected" }));

        var error = Record.Exception(() => InstancePlanService.ValidateSelectedDependencies(target, choices));
        if (conflict)
            Assert.Equal("dependency_version_conflict", Assert.IsType<ToolException>(error).Code);
        else
            Assert.Null(error);
    }

    [Fact]
    public void UnselectedDependencyIsLeftForInstallationPlanning()
    {
        var target = new ResolvedTarget("target", "1.21", LoaderKind.Fabric, "loader", null);
        ModChoice[] choices = [new(new ResourceProject { ProjectId = "mod" }, new ResourceProjectVersion
        {
            RequiredDependencies = [new() { Project = new() { ProjectId = "other" }, VersionId = "required" }]
        })];

        InstancePlanService.ValidateSelectedDependencies(target, choices);
    }
}
