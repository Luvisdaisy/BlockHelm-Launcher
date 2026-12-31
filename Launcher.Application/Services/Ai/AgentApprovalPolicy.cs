/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

internal static class AgentApprovalPolicy
{
    internal static ApprovalDecision Resolve(IAgentTool tool, RepairCycle? cycle)
    {
        if (!tool.RequiresApproval)
            return ApprovalDecision.Automatic;

        // Installation previews require a live grant for the exact instance and version.
        if (cycle?.Approved == true && tool is not (RepairGameFilesTool or InstallRequiredJavaTool) || tool is InstallModTool)
            return ApprovalDecision.ApprovedPlan;

        return ApprovalDecision.Blocked;
    }
}
