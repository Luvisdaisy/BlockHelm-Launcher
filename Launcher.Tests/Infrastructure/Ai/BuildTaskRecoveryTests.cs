/* BlockHelm Launcher | SPDX-License-Identifier: GPL-3.0-only */

using Launcher.Application.Services.Ai;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed class BuildTaskRecoveryTests
{
    private static ChatSession History(bool removed = true, bool approved = true, bool valid = true)
    {
        var plan = new InstancePlan(Guid.NewGuid(), "", "t1", "Potato-PC-V4", "1.20.1", LoaderKind.Fabric,
            "0.16.0", "api", "1", [new("jei", "v1", "JEI", "1", "jei.jar", "hash")],
            "new_instance_with_required_dependencies", "root");
        plan = plan with { Hash = valid ? PreparedBuild.Digest(plan) : "invalid" };
        var create = new ToolExecution("create", "create_instance", true, Stage: ToolStage.Completed,
            Preview: new(plan.InstanceName, Plan: plan));
        var failed = new ToolExecution("verify", "get_instance_mods", false, Stage: ToolStage.Failed,
            ErrorCode: "loader_incompatible");
        return new(Guid.NewGuid(),
        [
            new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, ChatRole.User,
                [new(ChatPartKind.Text, ChatPartState.Done, "创建实例")]),
            new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, ChatRole.Tool,
                [new(ChatPartKind.ToolExecution, ChatPartState.Done, "", Tool: create),
                 new(ChatPartKind.Approval, ChatPartState.Done, "", Approval: approved ? ApprovalDecision.Once : ApprovalDecision.Rejected)]),
            new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, ChatRole.Tool,
                [new(ChatPartKind.ToolExecution, ChatPartState.Error, "", Tool: failed),
                 new(ChatPartKind.Rollback, removed ? ChatPartState.Done : ChatPartState.Error, plan.InstanceName,
                     removed ? ChatError.RolledBack : ChatError.RollbackFailed),
                 new(ChatPartKind.BuildStatus, ChatPartState.Done, "mod_rollback\n0.16.0\n0.19.4\njei.jar")]),
            new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, ChatRole.Assistant,
                [new(ChatPartKind.Text, ChatPartState.Done, "实例已回滚。")]) { IsFinal = true }
        ]);
    }

    [Fact]
    public void RetryRestoresOnlyConstraintsAndSelectionHints()
    {
        var request = new BuildRequest();
        request.Read(History(), "按照目前的方案创建实例，实例名称改成 Potato-PC-V5。");
        Assert.True(request.WantsCreation);
        Assert.Equal("Potato-PC-V5", request.InstanceName);
        Assert.Equal("1.20.1", request.Minecraft);
        Assert.Equal("0.16.0", request.LoaderVersion);
        Assert.Equal("jei", Assert.Single(request.RecoveredPlan!.Mods).ProjectId);
        Assert.Equal("jei.jar", request.RecoveredConflict!.Component);
        Assert.Equal("0.19.4", request.RecoveredConflict.Minimum);
    }

    [Fact]
    public void ExplicitConsentChangesOnlyTheLoaderAndStillRequiresANewApproval()
    {
        var request = new BuildRequest();
        request.Read(History(), "同意将加载器版本更改为 0.19.4。");
        Assert.True(request.WantsCreation);
        Assert.Equal("0.19.4", request.LoaderVersion);
        Assert.Equal("1.20.1", request.Minecraft);
        Assert.NotNull(request.RecoveredPlan);
    }

    [Theory]
    [InlineData("取消创建", true, true, true)]
    [InlineData("创建一个新实例", true, true, true)]
    [InlineData("为什么重试会失败？", true, true, true)]
    [InlineData("继续聊聊 JEI", true, true, true)]
    [InlineData("重试一次", false, true, true)]
    [InlineData("重试一次", true, false, true)]
    [InlineData("重试一次", true, true, false)]
    public void UnrelatedOrUnsafeHistoryCannotRestoreSelection(string prompt, bool removed, bool approved, bool valid)
    {
        var request = new BuildRequest();
        request.Read(History(removed, approved, valid), prompt);
        Assert.Null(request.RecoveredPlan);
        Assert.Null(request.RecoveredConflict);
    }

    [Fact]
    public void ConflictEvidenceRejectsPathsAndRetainsSafeVersions()
    {
        var conflict = BuildVersionConflict.FromModFailure("loader_incompatible",
            new { Loader = "0.16.0", Minimum = "0.19.4", ConflictMod = @"C:\Users\private\jei.jar" }, "0.16.0");
        Assert.Equal("mod", conflict!.Component);
        Assert.DoesNotContain("private", conflict.RollbackStatus);
        Assert.Null(BuildVersionConflict.FromModFailure("loader_incompatible",
            new { Loader = "0.15.0", Minimum = "0.19.4", ConflictMod = "jei.jar" }, "0.16.0"));
        Assert.Null(BuildVersionConflict.ParseRollback("mod_rollback\n0.16.0\n0.19.4\n../jei.jar"));
    }

    [Fact]
    public void CancellationCannotBeRecoveredEvenAfterSuccessfulRollback()
    {
        var history = History();
        var messages = history.Messages.ToArray();
        var parts = messages[2].Parts.ToArray();
        parts[0] = parts[0] with { Tool = parts[0].Tool! with { Stage = ToolStage.Cancelled, ErrorCode = "cancelled" } };
        messages[2] = messages[2] with { Parts = parts };
        var request = new BuildRequest();
        request.Read(history with { Messages = messages }, "重试一次");
        Assert.Null(request.RecoveredPlan);
        Assert.False(request.WantsCreation);
    }

    [Theory]
    [InlineData("所有模组都是正式版。")]
    [InlineData("这些模组完全兼容。")]
    [InlineData("版本文件已逐一核对，不需要实际启动游戏后再测试。")]
    [InlineData("11 个模组全部与 Loader 0.16.0 兼容。")]
    [InlineData("All mods are fully compatible.")]
    public void ReviewWithholdsUnverifiedReleaseGuarantees(string claim)
    {
        var build = new AgentBuildState(new AgentTaskLifetime());
        build.Request.Read(ChatSession.Create(), "推荐优化模组，只看方案。");
        var parts = build.Request.Review(build, claim, false, false)!;
        Assert.DoesNotContain(parts, p => p.Kind == ChatPartKind.Text && p.Text.Contains(claim));
        Assert.Contains(parts, p => p.Kind == ChatPartKind.BuildStatus && p.Text == "mods_unverified");
    }
}
