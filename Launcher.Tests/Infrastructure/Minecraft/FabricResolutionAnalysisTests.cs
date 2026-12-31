/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Infrastructure.Minecraft;

namespace Launcher.Tests.Infrastructure.Minecraft;

public sealed class FabricResolutionAnalysisTests
{
    [Fact]
    public void ExplicitNoCandidateRetainsAllMatchingRequirements()
    {
        const string log = """
            Mod resolution failed
            Immediate reason: [HARD_DEP_NO_CANDIDATE fastquit 3.1.3+mc1.21.11 {depends cloth-config @ [*]}, ROOT_FORCELOAD_SINGLE fastquit 3.1.3+mc1.21.11]
            Reason: [HARD_DEP fastquit 3.1.3+mc1.21.11 {depends cloth-config @ [*]}, HARD_DEP moreculling 1.6.2 {depends cloth-config @ [>=16.0.0]}, HARD_DEP other 1.0 {depends unrelated @ [*]}]
            """;
        var analysis = new LaunchErrorTextAnalyzer().Analyze(log)!;
        Assert.Equal(LaunchFailureCategory.ModDependencyMissing, analysis.Category);
        Assert.Equal(2, analysis.Details.Count);
        Assert.All(analysis.Details, d =>
        {
            Assert.Equal(LaunchFailureDetailKind.MissingDependency, d.Kind);
            Assert.Equal("cloth-config", d.DependencyId);
        });
        Assert.Contains(analysis.Details, d => d.RequiredVersion == ">=16.0.0" && d.ModName == "moreculling");
    }
}
