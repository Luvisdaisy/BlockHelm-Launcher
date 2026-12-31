/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Collections.Immutable;

namespace Launcher.Domain.Models.Ai;

public enum AgentEventKind
{
    AgentStart, TurnStart, MessageStart, MessageUpdate, MessageEnd,
    ToolExecutionStart, ToolExecutionUpdate, ToolExecutionEnd, ApprovalRequested, Reasoning,
    TurnEnd, AgentEnd, AgentSettled
}

// Session is retained for reading older chat histories only.
public enum ApprovalDecision { Automatic, Once, Session, Rejected, Cancelled, Blocked, ApprovedPlan }
public enum ToolStage { Preparing, Approval, Running, Dependencies, Installing, Verifying, Completed, Failed, Cancelled, Rejected }

// Persist only display data and identifiers. Download sources and write grants live in the current run.
public sealed record PlannedMod(string ProjectId, string VersionId, string Title, string VersionNumber,
    string FileName, string ArtifactHash);

public sealed record InstancePlan(Guid PlanId, string Hash, string TargetId, string InstanceName, string Minecraft,
    LoaderKind LoaderKind, string? LoaderVersion, string? FabricApiId, string? FabricApiVersion,
    ImmutableArray<PlannedMod> Mods, string Scope, string RootHash);

public sealed record ToolPreview(string InstanceName, string? Minecraft = null, string? Loader = null,
    string? FabricApi = null, string? Mod = null, string? Version = null, long? Size = null,
    string[]? PlannedMods = null, LoaderKind? LoaderKind = null, InstancePlan? Plan = null,
    LaunchExtras? LaunchOptions = null, string? PreviousValue = null, bool SwitchesLaunchMode = false,
    string[]? OmittedSuggestions = null, string[]? UnknownLoaderRequirements = null,
    string[]? NonReleaseMods = null, bool EnableMod = false, bool VerifyWorld = false);

public sealed record ToolExecution(string CallId, string Name, bool RequiresApproval,
    string Arguments = "{}", string? Result = null, ToolStage Stage = ToolStage.Preparing,
    string? ErrorCode = null, ToolPreview? Preview = null, double? Percent = null,
    int? RepairRound = null, int? RepairLimit = null);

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
