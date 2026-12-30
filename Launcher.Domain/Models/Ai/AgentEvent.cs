/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

namespace Launcher.Domain.Models.Ai;

public enum AgentEventKind
{
    AgentStart, TurnStart, MessageStart, MessageUpdate, MessageEnd,
    ToolExecutionStart, ToolExecutionUpdate, ToolExecutionEnd, ApprovalRequested, Reasoning,
    TurnEnd, AgentEnd, AgentSettled
}

public enum ApprovalDecision { Automatic, Once, Session, Rejected, Cancelled, Blocked }
public enum ToolStage { Preparing, Approval, Running, Dependencies, Installing, Verifying, Completed, Failed, Cancelled, Rejected }

public sealed record ToolPreview(string InstanceName, string? Minecraft = null, string? Loader = null,
    string? FabricApi = null, string? Mod = null, string? Version = null, long? Size = null,
    string[]? PlannedMods = null, LoaderKind? LoaderKind = null);

public sealed record ToolExecution(string CallId, string Name, bool RequiresApproval,
    string Arguments = "{}", string? Result = null, ToolStage Stage = ToolStage.Preparing,
    string? ErrorCode = null, ToolPreview? Preview = null, double? Percent = null);

// Updates carry only the new text. MessageEnd is the authoritative snapshot,
// AgentSettled includes the durable session after finalization.
public sealed record AgentEvent(
    AgentEventKind Kind,
    ChatMessage? Message = null,
    string? Delta = null,
    int PartIndex = 0,
    ChatError Error = ChatError.None,
    ChatSession? Session = null,
    ToolExecution? Tool = null);
