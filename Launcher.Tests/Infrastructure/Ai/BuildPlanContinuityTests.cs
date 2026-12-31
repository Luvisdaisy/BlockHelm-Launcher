/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Application.Services.Ai;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed class BuildPlanContinuityTests
{
    private static InstancePlan Plan(string name, params PlannedMod[] mods)
    {
        var plan = new InstancePlan(Guid.NewGuid(), "", "t1", name, "1.20.1", LoaderKind.Fabric,
            "0.16.0", null, null, [.. mods], "new_instance_with_required_dependencies", "root");
        return plan with { Hash = PreparedBuild.Digest(plan) };
    }

    private static ChatMessage Decision(InstancePlan plan, ApprovalDecision decision = ApprovalDecision.Rejected,
        string tool = "create_instance")
    {
        var execution = new ToolExecution("call", tool, true, Stage: ToolStage.Rejected,
            Preview: new(plan.InstanceName, Plan: plan));
        return new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, ChatRole.Tool,
        [
            new(ChatPartKind.ToolExecution, ChatPartState.Error, "", Tool: execution),
            new(ChatPartKind.Approval, ChatPartState.Done, "", Approval: decision)
        ]);
    }

    [Fact]
    public void ExplicitUnchangedRequestRetainsOnlyNonRemovedModsFromLatestRejectedPlan()
    {
        var map = new PlannedMod("xaero", "v1", "Xaero's Minimap", "1", "map.jar", "hash");
        var jade = new PlannedMod("jade", "v2", "Jade", "2", "jade.jar", "hash");
        var cloth = new PlannedMod("cloth", "v3", "Cloth Config", "3", "cloth.jar", "hash");
        var session = new ChatSession(Guid.NewGuid(),
        [
            Decision(Plan("old", map)),
            Decision(Plan("Potato-PC", map, jade, cloth))
        ]);
        var retained = BuildPlanContinuity.Retained(session,
            "小地图就不要了，其他需求保持不变。实例名称改成 Potato-PC-V2，现在帮我创建并安装完整的客户端");
        Assert.Equal(new[] { jade, cloth }, retained);
    }

    [Fact]
    public void HintsRequireExplicitContinuityAndAValidRejectedCreation()
    {
        var jade = new PlannedMod("jade", "v2", "Jade", "2", "jade.jar", "hash");
        var plan = Plan("test", jade);
        const string prompt = "其他需求保持不变，现在创建实例";
        Assert.Empty(BuildPlanContinuity.Retained(new(Guid.NewGuid(), [Decision(plan)]), "创建新实例"));
        Assert.Empty(BuildPlanContinuity.Retained(new(Guid.NewGuid(), [Decision(plan, ApprovalDecision.Once)]), prompt));
        Assert.Empty(BuildPlanContinuity.Retained(new(Guid.NewGuid(), [Decision(plan, tool: "prepare_instance")]), prompt));
        Assert.Empty(BuildPlanContinuity.Retained(new(Guid.NewGuid(), [Decision(plan with { Hash = "invalid" })]), prompt));
        Assert.Empty(BuildPlanContinuity.Retained(new(Guid.NewGuid(), [Decision(plan)]),
            "未知模组就不要了，其他需求保持不变"));
    }
}
