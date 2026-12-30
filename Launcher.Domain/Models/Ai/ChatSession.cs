/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

namespace Launcher.Domain.Models.Ai;

public enum ChatRole { User, Assistant, Tool }

public enum ChatPartKind { Text, ToolExecution, Approval, ToolCall, Rollback, Verification, BuildStatus }

public enum ChatPartState { Pending, Streaming, Done, Error }

public enum ChatError
{
    None, Stopped, Configuration, Authentication, Model, RateLimited, Network, InvalidResponse, Storage,
    ReasoningOnly, StepLimit, Unverified, Audit, RolledBack, RollbackFailed, Rejected, OutputLimit, ContextLimit
}

public sealed record ChatPart(
    ChatPartKind Kind,
    ChatPartState State,
    string Text,
    ChatError Error = ChatError.None,
    ToolExecution? Tool = null,
    ApprovalDecision? Approval = null);

public sealed record TokenUsage(int? Input, int? Output, long Total);

public sealed record ChatMessage(
    Guid Id,
    Guid? ParentId,
    DateTimeOffset Timestamp,
    ChatRole Role,
    IReadOnlyList<ChatPart> Parts, TokenUsage? Usage = null, bool IsFinal = false, long? ElapsedMs = null);

public sealed record ChatSessionSummary(Guid Id, string Title, DateTimeOffset UpdatedAt);

public sealed record ChatSession(Guid Id, IReadOnlyList<ChatMessage> Messages, string? Title = null)
{
    public static ChatSession Create() => new(Guid.NewGuid(), []);

    public ChatSessionSummary Summary()
    {
        if (Title is not null)
            return new(Id, Title, Messages[^1].Timestamp);

        var title = Messages[0].Parts[0].Text.Trim().ReplaceLineEndings(" ");
        if (title.Length > 48)
            title = title[..(char.IsHighSurrogate(title[47]) ? 47 : 48)] + "…";

        return new(Id, title, Messages[^1].Timestamp);
    }
}
