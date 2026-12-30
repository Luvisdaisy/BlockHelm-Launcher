/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Application.Services.Ai;

namespace Launcher.Tests.Application.Ai;

public sealed class AgentTaskLifetimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepairVerificationCanReopenTaskButCannotUndoRunStop(bool stopRun)
    {
        var context = new AgentToolContext();
        var tools = new AgentToolRegistry([new ModRecommendationsTool()]).Definitions;
        context.Lifetime.CloseTask();
        Assert.Empty(AgentToolAvailability.Select(context, tools));

        if (stopRun)
            context.Lifetime.StopRun();
        context.BeginRepairVerification();

        Assert.Equal(!stopRun, AgentToolAvailability.Select(context, tools).Any());
    }
}
