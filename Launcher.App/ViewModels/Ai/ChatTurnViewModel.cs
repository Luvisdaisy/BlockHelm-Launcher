/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Diagnostics;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App.Resources;
using Launcher.Domain.Models.Ai;

namespace Launcher.App.ViewModels.Ai;

public sealed partial class ChatTurnViewModel : ChatMessageViewModel
{
    private readonly long started;
    private readonly DispatcherTimer? timer;
    private ChatPartViewModel? lastReply;

    [ObservableProperty]
    private string header = Strings.Ai_Thinking;

    [ObservableProperty]
    private bool isSettled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleHint))]
    private bool isExpanded = true;

    [ObservableProperty]
    private string conclusion = string.Empty;

    [ObservableProperty]
    private string notice = string.Empty;

    public string ToggleHint => IsExpanded ? Strings.Ai_CollapseProcess : Strings.Ai_ExpandProcess;

    internal ChatTurnViewModel(bool live)
    {
        Parts.Add(new() { Status = Strings.Ai_Thinking });
        if (!live)
            return;

        started = Stopwatch.GetTimestamp();
        timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => Header = string.Format(Strings.Ai_ProcessingSeconds,
                (long)Stopwatch.GetElapsedTime(started).TotalSeconds), Dispatcher.CurrentDispatcher);
    }

    [RelayCommand]
    private void Toggle()
    {
        if (IsSettled)
            IsExpanded = !IsExpanded;
    }

    internal void ShowReasoning(Guid messageId, int index)
    {
        if (Find(messageId, index) is not { } reply)
            return;

        var position = Parts.IndexOf(reply);
        if (position > 0 && Parts[position - 1].Status != Strings.Ai_Thinking)
            Parts.Insert(position, new() { Status = Strings.Ai_Thinking });
        if (reply.State == ChatPartState.Pending)
            reply.Status = string.Empty;
    }

    internal void Project(ChatMessage snapshot, Func<Guid, ApprovalDecision, bool>? decide = null)
    {
        var hasCalls = snapshot.Parts.Any(p => p.Kind == ChatPartKind.ToolCall);
        // A follow-up may repeat the plan verbatim as the final answer.
        Apply(snapshot, decide, deduplicate: hasCalls);
        if (snapshot.Role == ChatRole.Tool || hasCalls)
            lastReply = null;
        else if (snapshot.Parts[0].Kind is ChatPartKind.Text or ChatPartKind.Verification or ChatPartKind.BuildStatus)
        {
            lastReply = Find(snapshot.Id, 0);
            if (Parts.Count == 2 && lastReply?.State == ChatPartState.Pending)
                lastReply.Status = string.Empty;
        }
    }

    internal void Settle(ChatError error, ChatMessage? final = null)
    {
        if (IsSettled)
            return;

        timer?.Stop();
        var elapsed = timer is null ? final?.ElapsedMs : (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Header = elapsed is >= 0 ? string.Format(Strings.Ai_CompletedSeconds, elapsed.Value / 1000) : Strings.Ai_Completed;

        var reply = final is null ? lastReply : Find(final.Id, 0);
        var notices = new List<string>();
        // Host status can follow the model's final text in the same message.
        // Keep it visible after collapsing the process, including on session replay.
        var buildStatuses = Parts.Where(p => p.Kind == ChatPartKind.BuildStatus).ToArray();
        notices.AddRange(buildStatuses.Where(p => p != reply).Select(p => p.Text).Where(text => text.Length > 0).Distinct());
        if (reply is not null)
        {
            reply.Flush();
            Conclusion = reply.Text;
            if (reply.State != ChatPartState.Pending && reply.Status.Length > 0)
                notices.Add(reply.Status);
            Parts.Remove(reply);
        }
        foreach (var status in buildStatuses)
            Parts.Remove(status);
        if (error != ChatError.None && !notices.Contains(ChatPartViewModel.Describe(error)))
            notices.Add(ChatPartViewModel.Describe(error));

        // Rollback can be attached to a tool result or committed separately after the final reply.
        foreach (var rollback in Parts.Where(p => p.Kind == ChatPartKind.Rollback).ToArray())
        {
            notices.Add(rollback.Status);
            Parts.Remove(rollback);
        }

        Notice = string.Join(Environment.NewLine, notices.Where(n => n != Conclusion).Distinct());
        // Reasoning text is never persisted; keep the process history readable instead of
        // showing a settled turn that still claims to be thinking.
        foreach (var part in Parts)
        {
            if (part.ToolGroup is null && part.Status == Strings.Ai_Thinking)
                part.Status = Strings.Ai_ThoughtProcess;
        }
        IsExpanded = false;
        IsSettled = true;
    }
}
