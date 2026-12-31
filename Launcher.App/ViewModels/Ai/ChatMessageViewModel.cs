/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Launcher.App.Resources;
using Launcher.Domain.Models.Ai;

namespace Launcher.App.ViewModels.Ai;

public sealed class UserChatMessageViewModel(ChatMessage message) : ChatMessageViewModel(message)
{
    public string Text { get; } = message.Parts[0].Text;
}

public class ChatMessageViewModel : ObservableObject
{
    private readonly Dictionary<Guid, TokenUsage?> usage = [];
    private readonly Dictionary<(Guid, int), ChatPartViewModel> bySource = [];
    public bool IsUser { get; }
    public string Author => IsUser ? Strings.Ai_You : Strings.Page_Ai;
    public ObservableCollection<ChatPartViewModel> Parts { get; } = [];
    public bool IsVisible => Parts.Count != 0;
    public string Usage
    {
        get
        {
            var reported = usage.Values.OfType<TokenUsage>().ToArray();
            if (reported.Length == 0 || IsUser)
                return string.Empty;
            var total = reported.Sum(u => u.Total);
            return reported.All(u => u.Input.HasValue && u.Output.HasValue)
                ? string.Format(Strings.Ai_Usage, reported.Sum(u => (long?)u.Input), reported.Sum(u => (long?)u.Output), total)
                : string.Format(Strings.Ai_TotalTokens, total);
        }
    }

    protected ChatMessageViewModel() { }

    public ChatMessageViewModel(ChatMessage message, Func<Guid, ApprovalDecision, bool>? decide = null)
    {
        IsUser = message.Role == ChatRole.User;
        Apply(message, decide);
    }

    internal ChatPartViewModel? Find(Guid messageId, int index) => bySource.GetValueOrDefault((messageId, index));

    internal void Apply(ChatMessage snapshot, Func<Guid, ApprovalDecision, bool>? decide, bool deduplicate = true)
    {
        if (usage.GetValueOrDefault(snapshot.Id) != snapshot.Usage)
        {
            usage[snapshot.Id] = snapshot.Usage;
            OnPropertyChanged(nameof(Usage));
        }

        var wasVisible = IsVisible;
        for (var i = 0; i < snapshot.Parts.Count; i++)
        {
            var part = snapshot.Parts[i];
            if (part.Kind is ChatPartKind.ToolCall or ChatPartKind.Approval)
                continue;

            var key = (snapshot.Id, i);
            var item = bySource.GetValueOrDefault(key);
            if (part.Kind == ChatPartKind.ToolExecution && part.Tool is { } execution)
            {
                if (item is null)
                {
                    item = Parts.LastOrDefault() is { ToolGroup: not null } group
                        ? group : new ChatPartViewModel(new ToolGroupViewModel());
                    bySource.Add(key, item);
                    if (Parts.LastOrDefault() != item)
                        Parts.Add(item);
                }
                item.ToolGroup!.Apply(key, execution, decide);
                if (part.Error != ChatError.None)
                    item.Status = ChatPartViewModel.Describe(part.Error);
                continue;
            }

            // Drop the streaming placeholder for a tool-only reply. An exact adjacent
            // repeat can also occur when the model requests approval for its plan.
            if (part.Kind == ChatPartKind.Text && part.State == ChatPartState.Done
                && (string.IsNullOrWhiteSpace(part.Text) || (deduplicate && IsRepeatedText(item, part.Text))))
            {
                if (item is not null)
                {
                    item.Complete(part);
                    Parts.Remove(item);
                    bySource.Remove(key);
                }
                continue;
            }

            if (item is null)
            {
                item = new ChatPartViewModel();
                item.Complete(part);
                bySource.Add(key, item);
                Parts.Add(item);
            }
            else
                item.Complete(part);
        }
        if (wasVisible != IsVisible)
            OnPropertyChanged(nameof(IsVisible));
    }

    private bool IsRepeatedText(ChatPartViewModel? current, string text)
    {
        var index = current is null ? Parts.Count : Parts.IndexOf(current);
        return !IsUser && index > 0 && Parts[index - 1] is { State: ChatPartState.Done, Status.Length: 0 } previous
            && previous.Text.Trim() == text.Trim();
    }
}

public sealed partial class ChatPartViewModel(ToolGroupViewModel? toolGroup = null)
    : ObservableObject
{
    private static readonly TimeSpan RenderInterval = TimeSpan.FromMilliseconds(100);
    private StringBuilder? pending;
    private long lastRender;
    private DispatcherTimer? flushTimer;

    internal ChatPartKind Kind { get; private set; }

    [ObservableProperty]
    private string text = string.Empty;

    public ToolGroupViewModel? ToolGroup { get; } = toolGroup;

    [ObservableProperty]
    private ChatPartState state;

    [ObservableProperty]
    private string status = string.Empty;

    internal void Append(string delta)
    {
        pending ??= new StringBuilder();
        pending.Append(delta);
        var remaining = RenderInterval - Stopwatch.GetElapsedTime(lastRender);
        if (lastRender != 0 && remaining > TimeSpan.Zero)
        {
            // A pause in the stream must not leave the last chunk buffered indefinitely.
            flushTimer ??= new DispatcherTimer(remaining, DispatcherPriority.Background,
                (_, _) => Flush(), Dispatcher.CurrentDispatcher);
            return;
        }

        Flush();
    }

    private void StopFlushTimer()
    {
        flushTimer?.Stop();
        flushTimer = null;
    }

    internal void Flush()
    {
        StopFlushTimer();
        if (pending is null)
            return;
        State = ChatPartState.Streaming;
        Status = string.Empty;
        lastRender = Stopwatch.GetTimestamp();
        Text = pending.ToString();
    }

    internal void Complete(ChatPart snapshot)
    {
        StopFlushTimer();
        pending = null;
        Kind = snapshot.Kind;
        Text = snapshot.Kind switch
        {
            ChatPartKind.Text => snapshot.Text,
            ChatPartKind.BuildStatus => BuildStatusText(snapshot.Text),
            _ => string.Empty
        };
        State = snapshot.State;
        Status = StatusFor(snapshot);
    }

    private static string BuildStatusText(string text)
    {
        var summary = text.Split('\n', StringSplitOptions.TrimEntries);
        if (summary[0] == "task_summary")
        {
            var results = summary.Skip(2).Select(code => code switch
            {
                "built" => Strings.Ai_TaskSummaryBuilt,
                "memory" => Strings.Ai_TaskSummaryMemory,
                "java" => Strings.Ai_TaskSummaryJava,
                "running" => Strings.Ai_TaskSummaryRunning,
                "window_visible" => Strings.Ai_WindowObserved,
                "world_loading" => Strings.Ai_WorldLoading,
                "world_entered" => Strings.Ai_WorldEntered,
                "world_exited" => Strings.Ai_WorldExited,
                "world_verified" => Strings.Ai_WorldVerified,
                "world_timeout" => Strings.Ai_WorldTimeout,
                "close_failed" => Strings.Ai_CloseFailed,
                "close_pending" => Strings.Ai_ClosePending,
                "verification_unavailable" => Strings.Ai_VerificationUnavailable,
                "clean_exit" => Strings.Ai_CleanExit,
                "early_exit" => Strings.Ai_RepairExited,
                "timeout" => Strings.Ai_RepairTimedOut,
                "exited" => Strings.Ai_TaskSummaryExited,
                "launch_failed" => Strings.Ai_TaskSummaryLaunchFailed,
                "repaired" => Strings.Ai_TaskSummaryRepaired,
                "rejected" => Strings.Ai_TaskSummaryRejected,
                "incomplete" => Strings.Ai_TaskSummaryIncomplete,
                _ => null
            }).Where(result => result is not null).ToList();
            if (summary.Length > 1 && !string.IsNullOrWhiteSpace(summary[1]))
                results.Insert(0, string.Format(Strings.Ai_TaskSummaryTitle, summary[1]));
            return results.Count == 0 ? Strings.Ai_BuildUnverifiedAdvice : string.Join(Environment.NewLine, results);
        }

        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var message = lines.FirstOrDefault() switch
        {
            "target_missing" => Strings.Ai_BuildTargetMissing,
            "version_conflict" => Strings.Ai_BuildVersionConflict,
            "mods_missing" => Strings.Ai_BuildModsMissing,
            "approval_missing" => Strings.Ai_BuildApprovalMissing,
            "linked_instance" => Strings.Ai_BuildLinkedInstance,
            "unverified_advice" => Strings.Ai_BuildUnverifiedAdvice,
            "target_verified" => Strings.Ai_BuildTargetVerified,
            "loader_incompatible" => string.Format(Strings.Ai_BuildLoaderIncompatible,
                lines.ElementAtOrDefault(1) ?? "", lines.ElementAtOrDefault(2) ?? "", lines.ElementAtOrDefault(3) ?? ""),
            "inspection_missing" => Strings.Ai_BuildInspectionMissing,
            "rejected" => Strings.Ai_BuildRejected,
            "omitted_mods" => string.Format(Strings.Ai_BuildOmittedMods, string.Join(Environment.NewLine, lines.Skip(1))),
            "api_unavailable" => Strings.Ai_BuildApiUnavailable,
            "api_search_pending" => string.Format(Strings.Ai_BuildApiSearchPending,
                lines.ElementAtOrDefault(1) ?? "", lines.ElementAtOrDefault(2) ?? ""),
            "server_rules_unverified" => Strings.Ai_BuildServerRulesUnverified,
            "mods_unverified" => Strings.Ai_ModsUnverified,
            "mod_incompatible" or "mod_rollback" => string.Format(
                lines[0] == "mod_rollback" ? Strings.Ai_ModRollback : Strings.Ai_ModIncompatible,
                lines.ElementAtOrDefault(1) ?? "", lines.ElementAtOrDefault(2) ?? "", lines.ElementAtOrDefault(3) ?? ""),
            "mod_unverified" => string.Format(Strings.Ai_ModUnverified, lines.ElementAtOrDefault(1) ?? ""),
            "retry_root_changed" => Strings.Ai_RetryRootChanged,
            _ => Strings.Ai_BuildUnverifiedAdvice
        };
        return lines is ["target_verified", var version, ..]
            ? message + Environment.NewLine + version : message;
    }

    private static string StatusFor(ChatPart part) => part.Kind switch
    {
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
        ChatError.ContextLimit => Strings.Ai_ContextLimit,
        ChatError.InvalidResponse => Strings.Ai_InvalidResponse,
        _ => Strings.Ai_NetworkError
    };
}
