/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Application.Services;
using Launcher.App.Resources;
using Launcher.Domain.Models.Ai;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed partial class AgentToolTests
{
    private static LaunchFailedException MissingFiles() => new(new(LaunchFailureKind.StartupFailed, "Pack", "Pack",
        null, null, null, new(LaunchFailureCategory.GameFileIntegrity, "", "", "",
            GameFileFailureReason: GameFileRepairFailureReason.Missing)), new IOException());

    [Fact]
    public async Task SingleWorldVerificationUsesHostAndClosesOnlyAfterEntry()
    {
        LinkPack();
        var saved = await RunAsync(_ => ApprovalDecision.Once, prompt: "启动并验收效果", verification: new(3, 0, 2));
        var approval = Assert.Single(Approvals).Tool!;
        Assert.Equal("launch_instance", approval.Name);
        Assert.True(approval.Preview!.VerifyWorld);
        Assert.True(host.Options!.VerifyWorld);
        Assert.Equal(1, host.WorldCloseRequests);
        Assert.Empty(script.Requests);
        Assert.Contains("world_verified", saved.Messages.Last().Parts[0].Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowWithoutEntryAndFailedCloseNeverClaimVerification(bool closeFails)
    {
        LinkPack();
        host.WorldEvidence = new(true, true, closeFails);
        host.WorldClose = () => GameCloseRequestResult.Failed;
        var saved = await RunAsync(_ => ApprovalDecision.Once, prompt: "启动并验收效果", verification: new(3, 0, 1));
        Assert.Equal(closeFails ? 1 : 0, host.WorldCloseRequests);
        Assert.Contains(closeFails ? "close_failed" : "world_timeout", saved.Messages.Last().Parts[0].Text);
        Assert.DoesNotContain("world_verified", saved.Messages.Last().Parts[0].Text);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RepairAfterFailedProbeHasSeparateApprovalAndReverifiesOnce(bool reject, bool repeated)
    {
        LinkPack();
        host.FailureForAttempt = n => n == 1 || repeated ? MissingFiles() : null;
        var saved = await RunAsync(e => reject && e.Tool!.Name == "repair_game_files" ? ApprovalDecision.Rejected : ApprovalDecision.Once,
            prompt: "启动验证，失败的话尝试修复", verification: new(3, 0, 2));
        Assert.Equal(new[] { "launch_instance", "repair_game_files" }, Approvals.Select(e => e.Tool!.Name));
        Assert.Equal(reject ? 1 : 2, host.Started);
        Assert.Equal(reject ? 0 : 1, host.Repairs);
        Assert.Equal(!reject && !repeated ? 1 : 0, host.WorldCloseRequests);
        if (!reject && !repeated)
            Assert.Contains(Strings.Ai_WorldVerified, saved.Messages.Last().Parts[0].Text);
        Assert.DoesNotContain(saved.Messages.SelectMany(m => m.Parts), p =>
            p.Approval == ApprovalDecision.ApprovedPlan && p.Tool?.Name == "repair_game_files");
        Assert.Empty(script.Requests);
    }

    [Fact]
    public async Task FailureAfterVerificationDoesNotOverrideExplicitNoRepair()
    {
        LinkPack();
        host.Failure = MissingFiles();
        var saved = await RunAsync(_ => ApprovalDecision.Once, prompt: "你来核验一次启动，失败也不要修复。", verification: new(3, 0, 2));
        Assert.Equal("launch_instance", Assert.Single(Approvals).Tool!.Name);
        Assert.Equal(1, host.Started);
        Assert.Equal(0, host.Repairs);
        Assert.Contains("launch_failed", saved.Messages.Last().Parts[0].Text);
    }

    [Fact]
    public async Task LaunchApprovalDoesNotCoverChangedMemory()
    {
        var instance = LinkPack();
        await RunAsync(_ =>
        {
            instance.MemoryMb += 512;
            return ApprovalDecision.Once;
        }, prompt: "启动验证", verification: new(3, 0, 2));
        Assert.Equal("launch_settings_changed", Results.Last().ErrorCode);
        Assert.Equal(0, host.Started);
        Assert.Equal(0, host.WorldCloseRequests);
    }

    [Fact]
    public async Task NormalExitBeforeReadinessNeverOpensARepairRound()
    {
        LinkPack();
        host.Failure = new LaunchProcessExitedException(new LaunchFailureReport(LaunchFailureKind.StartupProcessExited,
            "Pack", "Pack", 0, null, null, new(LaunchFailureCategory.MissingGameFiles, "", "", "")));
        var saved = await RunAsync(_ => ApprovalDecision.Once, prompt: "启动验证，失败时修复。", verification: new(3, 0, 2));
        Assert.Single(Approvals);
        Assert.Contains("clean_exit", saved.Messages.Last().Parts[0].Text);
        Assert.Equal(0, host.Repairs);
        Assert.Empty(script.Requests);
    }

    [Fact]
    public async Task UnavailableProbeIsNotATriggerForRepairs()
    {
        LinkPack();
        host.Failure = new VerificationWorldUnavailableException();
        var saved = await RunAsync(_ => ApprovalDecision.Once, prompt: "启动，进入世界，确认无误后退出游戏，失败时修复。", verification: new(3, 0, 2));
        Assert.True(Assert.Single(Approvals).Tool!.Preview!.VerifyWorld);
        Assert.Contains("verification_unavailable", saved.Messages.Last().Parts[0].Text);
        Assert.Equal(0, host.Repairs);
        Assert.Equal(0, host.WorldCloseRequests);
    }

    [Fact]
    public async Task RejectingLaunchDoesNotStartOrRepair()
    {
        LinkPack();
        host.Failure = MissingFiles();
        await RunAsync(_ => ApprovalDecision.Rejected, prompt: "启动验证，失败的话尝试修复", verification: new(3, 0, 2));
        Assert.Equal("launch_instance", Assert.Single(Approvals).Tool!.Name);
        Assert.Equal(0, host.Started);
        Assert.Equal(0, host.Repairs);
    }
}
