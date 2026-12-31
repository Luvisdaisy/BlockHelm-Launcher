/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.App.Resources;
using Launcher.App.ViewModels.Ai;
using Launcher.Domain.Models.Ai;

namespace Launcher.Tests.ViewModels.Ai;

public sealed class WorldVerificationPresentationTests
{
    [Theory]
    [InlineData("repair_game_files")]
    [InlineData("install_required_java")]
    public void FileAndJavaApprovalsAuthorizeOnlyTheCurrentRepair(string name)
    {
        var card = new ToolCardViewModel(new("call", name, true, Stage: ToolStage.Approval,
            RepairLimit: 3), Guid.Empty, null);

        Assert.Equal(Strings.Ai_AllowSingleRepair, card.AllowLabel);
        Assert.Equal(Strings.Ai_SingleRepairVerificationHint + Environment.NewLine + Strings.Ai_WorldVerificationHint,
            card.ApprovalHint);
    }

    [Fact]
    public void VerificationLaunchExplainsTemporaryWorldAndClosure()
    {
        var card = new ToolCardViewModel(new("call", "launch_instance", true, Stage: ToolStage.Approval,
            Preview: new("Pack", VerifyWorld: true)), Guid.Empty, null);

        Assert.Equal(Strings.Ai_WorldVerificationHint, card.ApprovalHint);
    }

    [Fact]
    public void RepairReportDistinguishesVerifiedAndUnconfirmedWorlds()
    {
        var formatter = new RepairReportFormatter();

        Assert.Equal(Strings.Ai_WorldVerified, formatter.Format([], "world_verified"));
        Assert.StartsWith(Strings.Ai_WorldTimeout, formatter.Format([], "world_timeout"));
        Assert.StartsWith(Strings.Ai_VerificationUnavailable, formatter.Format([], "verification_unavailable"));
    }
}
