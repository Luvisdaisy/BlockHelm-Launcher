/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Launcher.App.Resources;
using Launcher.Domain.Models.Ai;

namespace Launcher.App.ViewModels.Ai;

public sealed class ChatMessageViewModel(ChatMessage message, Func<Guid, ApprovalDecision, bool>? decide = null)
    : ObservableObject
{
    public Guid Id { get; } = message.Id;
    public bool IsUser { get; } = message.Role == ChatRole.User;
    public string Author => IsUser ? Strings.Ai_You : Strings.Page_Ai;
    private TokenUsage? usage = message.Usage;
    public string Usage => usage switch
    {
        { Input: { } input, Output: { } output } =>
            string.Format(Strings.Ai_Usage, input, output, usage.Total),
        { } counts => string.Format(Strings.Ai_TotalTokens, counts.Total),
        null => string.Empty
    };
    public bool IsTool => message.Role == ChatRole.Tool;
    public bool RequiresApproval { get; } = message.Parts.Any(p => p.Kind == ChatPartKind.ToolExecution
        && p.Tool?.RequiresApproval == true);
    public bool IsCompleted => Parts.Count > 0 && Parts.All(p => p.State is ChatPartState.Done or ChatPartState.Error);
    public ObservableCollection<ChatPartViewModel> Parts { get; } = new(message.Parts
        .Where(p => p.Kind != ChatPartKind.ToolCall).Select(p => new ChatPartViewModel(p, message.Id, decide)));
    public bool IsVisible => Parts.Any(p => p.State != ChatPartState.Done || p.Text.Length > 0
        || p.Status.Length > 0 || p.ToolCard is not null);

    public void Complete(ChatMessage snapshot)
    {
        usage = snapshot.Usage;
        OnPropertyChanged(nameof(Usage));
        var index = 0;
        foreach (var part in snapshot.Parts.Where(p => p.Kind != ChatPartKind.ToolCall))
        {
            if (index == Parts.Count)
                Parts.Add(new(part, Id, decide));
            else
                Parts[index].Complete(part);
            index++;
        }
        OnPropertyChanged(nameof(IsVisible));
    }
}

public sealed partial class ChatPartViewModel(ChatPart part, Guid messageId, Func<Guid, ApprovalDecision, bool>? decide)
    : ObservableObject
{
    private static readonly TimeSpan RenderInterval = TimeSpan.FromMilliseconds(100);
    private StringBuilder? pending;
    private long lastRender;

    [ObservableProperty]
    private string text = part.Kind == ChatPartKind.Text ? part.Text : string.Empty;

    public ToolCardViewModel? ToolCard { get; } = part.Tool is { } tool
        ? new ToolCardViewModel(tool, messageId, decide) : null;

    [ObservableProperty]
    private ChatPartState state = part.State;

    [ObservableProperty]
    private string status = StatusFor(part);

    internal void Append(string delta)
    {
        pending ??= new StringBuilder();
        pending.Append(delta);
        if (State == ChatPartState.Streaming && Stopwatch.GetElapsedTime(lastRender) < RenderInterval)
            return;

        State = ChatPartState.Streaming;
        Status = string.Empty;
        lastRender = Stopwatch.GetTimestamp();
        Text = pending.ToString();
    }

    internal void Complete(ChatPart snapshot)
    {
        pending = null;
        Text = snapshot.Kind == ChatPartKind.Text ? snapshot.Text : string.Empty;
        State = snapshot.State;
        Status = StatusFor(snapshot);
        if (ToolCard is not null && snapshot.Tool is { } tool)
            ToolCard.Execution = tool;
    }

    private static string StatusFor(ChatPart part) => part.Kind switch
    {
        ChatPartKind.Approval => part.Approval switch
        {
            ApprovalDecision.Once => Strings.Ai_AllowedOnce,
            ApprovalDecision.Session => Strings.Ai_AllowedSession,
            ApprovalDecision.Rejected => Strings.Ai_Rejected,
            _ => Strings.Ai_Cancelled
        },
        ChatPartKind.Rollback => string.Format(part.Error == ChatError.RolledBack
            ? Strings.Ai_RolledBack : Strings.Ai_RollbackFailed, part.Text),
        ChatPartKind.Verification => Strings.Ai_VerifiedFiles + Environment.NewLine + part.Text,
        ChatPartKind.Text when part.State == ChatPartState.Pending => Strings.Ai_Waiting,
        _ => Describe(part.Error)
    };

    internal static string Describe(ChatError error) => error switch
    {
        ChatError.None => string.Empty,
        ChatError.ReasoningOnly => Strings.Ai_ReasoningOnly,
        ChatError.StepLimit => Strings.Ai_StepLimit,
        ChatError.Audit => Strings.Ai_AuditError,
        ChatError.Unverified => Strings.Ai_Unverified,
        ChatError.Rejected => Strings.Ai_Rejected,
        ChatError.Stopped => Strings.Ai_Stopped,
        ChatError.Configuration => Strings.Ai_InvalidConfiguration,
        ChatError.Authentication => Strings.Ai_AuthenticationError,
        ChatError.Model => Strings.Ai_ModelError,
        ChatError.RateLimited => Strings.Ai_RateLimited,
        ChatError.Storage => Strings.Ai_StorageError,
        ChatError.OutputLimit => Strings.Ai_OutputLimit,
        ChatError.InvalidResponse => Strings.Ai_InvalidResponse,
        _ => Strings.Ai_NetworkError
    };
}
