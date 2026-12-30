/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.App.Resources;
using Launcher.App.ViewModels.Ai;
using Launcher.Domain.Models.Ai;

namespace Launcher.Tests.ViewModels.Ai;

public sealed class ToolCardVersionTests
{
    [Fact]
    public void ApprovalUsesSnapshotInsteadOfLegacyLabels()
    {
        var plan = new InstancePlan(Guid.NewGuid(), "AABBCCDDEEFF", "t1", "Fresh", "1.20.1", LoaderKind.Fabric,
            "0.20.1", "api", "0.92", [new("project", "version", "Sodium", "0.5", "sodium.jar", "digest")],
            "new_instance_with_required_dependencies", "root");
        var card = new ToolCardViewModel(new("call", "create_instance", true, Stage: ToolStage.Approval,
            Preview: new("Old", PlannedMods: ["Old mod"], Plan: plan)), Guid.NewGuid(), (_, _) => true);
        Assert.Contains("Fresh", card.Summary);
        Assert.Contains("Sodium 0.5 (project/version)", card.Summary);
        Assert.Contains(plan.Hash, card.Summary);
        Assert.DoesNotContain("Old", card.Summary);
    }

    [Fact]
    public void ToolCardsShowExactLoaderAndOptionalApiIncludingLegacyHistory()
    {
        static ToolCardViewModel Card(string tool, ToolPreview? preview = null) =>
            new(new("call", tool, preview is not null, Preview: preview), Guid.NewGuid(), null);

        Assert.Equal(Strings.Ai_ReadVersions, Card("get_latest_versions").Title);
        Assert.Equal(Strings.Ai_ReadVersions, Card("resolve_target_versions").Title);
        Assert.Equal(Strings.Ai_ListMinecraftVersions, Card("list_minecraft_versions").Title);
        Assert.Equal(Strings.Ai_ReadLoaderVersions, Card("get_loader_versions").Title);
        var legacy = Card("create_instance", new("Old", "1.21.8", "0.16.0", "0.129+1.21.8"));
        Assert.Contains("Fabric 0.16.0", legacy.Summary);
        Assert.Contains("Fabric API 0.129+1.21.8", legacy.Summary);
        var current = new ToolCardViewModel(new("call", "create_instance", true, Stage: ToolStage.Approval,
            Preview: new("Fresh", "1.21.8", "21.8.1", PlannedMods: ["Alpha 1.2.3"], LoaderKind: LoaderKind.NeoForge)),
            Guid.NewGuid(), (_, _) => true);
        Assert.Contains("NeoForge 21.8.1", current.Summary);
        Assert.Contains("Alpha 1.2.3", current.Summary);
        Assert.DoesNotContain("Fabric", current.Summary);
    }
}
