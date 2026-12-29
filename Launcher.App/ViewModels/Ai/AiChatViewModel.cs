/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App.Resources;
using Launcher.App.Services;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;
using Microsoft.Extensions.Logging;

namespace Launcher.App.ViewModels.Ai;

public sealed partial class AiChatViewModel(
    IAgentLoop loop,
    IChatSessionStore store,
    AiConfigurationViewModel configuration,
    IUiDispatcher dispatcher,
    IClipboardService clipboard,
    IFloatingMessageService notifications,
    ILogger<AiChatViewModel> logger) : ObservableObject
{
    private ChatSession session = ChatSession.Create();
    private bool initialized;
    private bool instanceChanged;

    public event Action? InstanceCatalogChanged;

    public AiConfigurationViewModel Configuration { get; } = configuration;
    [ObservableProperty]
    private ObservableCollection<ChatSessionSummary> sessions = [];

    public Guid ActiveSessionId => session.Id;
    public string Title => session.Messages.Count == 0 ? Strings.Ai_NewChat : session.Summary().Title;

    [ObservableProperty]
    private ObservableCollection<ChatMessageViewModel> messages = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private string prompt = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private bool isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private bool isGenerating;

    [ObservableProperty]
    private bool canStop;

    [ObservableProperty]
    private string error = string.Empty;

    public bool IsIdle => !IsBusy && !IsGenerating;

    public async Task InitializeAsync()
    {
        if (initialized || IsBusy)
            return;

        IsBusy = true;
        try
        {
            await Configuration.InitializeAsync();
            Sessions = new(await store.ListAsync());
            initialized = true;
        }
        catch (Exception ex)
        {
            ReportStorageError(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void NewChat()
    {
        if (IsIdle)
            Select(ChatSession.Create());
    }

    [RelayCommand]
    private async Task OpenSessionAsync(ChatSessionSummary summary)
    {
        if (!IsIdle || (summary.Id == session.Id && Error.Length == 0))
            return;

        IsBusy = true;
        try
        {
            Select(await store.LoadAsync(summary.Id));
        }
        catch (Exception ex)
        {
            ReportStorageError(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Select(ChatSession selected)
    {
        session = selected;
        Messages = new(selected.Messages.Select(message => new ChatMessageViewModel(message)));
        Prompt = Error = string.Empty;
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(ActiveSessionId));
    }

    [RelayCommand]
    private void Suggest(string question) => Prompt = question;

    private bool CanSend() => IsIdle && !string.IsNullOrWhiteSpace(Prompt);

    [RelayCommand(CanExecute = nameof(CanSend), IncludeCancelCommand = true)]
    private async Task SendAsync(CancellationToken cancellationToken)
    {
        if (!CanSend() || Configuration.IsOpen)
            return;
        if (Configuration.Current is not { } settings)
        {
            Configuration.OpenCommand.Execute(null);
            return;
        }

        Error = string.Empty;
        var question = Prompt.Trim();
        var previousCount = session.Messages.Count;
        Prompt = string.Empty;
        await loop.RunAsync(session, settings, question,
            update => dispatcher.Invoke(() => Project(update)), cancellationToken);
        if (session.Messages.Count == previousCount && Prompt.Length == 0)
            Prompt = question;
    }

    private void Project(AgentEvent update)
    {
        switch (update.Kind)
        {
            case AgentEventKind.AgentStart:
                instanceChanged = false;
                IsGenerating = CanStop = true;
                break;
            case AgentEventKind.ToolExecutionStart when update.Message is { } toolMessage:
                Messages.Add(new(toolMessage, loop.Decide));
                break;
            case AgentEventKind.Reasoning:
                Messages[^1].Parts[0].Status = Strings.Ai_Thinking;
                break;
            case AgentEventKind.MessageStart when update.Message is { } message:
                Messages.Add(new(message));
                break;
            case AgentEventKind.MessageUpdate when update.Delta is { } delta:
                Messages[^1].Parts[update.PartIndex].Append(delta);
                break;
            case AgentEventKind.ApprovalRequested:
            case AgentEventKind.ToolExecutionUpdate:
            case AgentEventKind.ToolExecutionEnd:
            case AgentEventKind.MessageEnd:
                if (update.Message is { } snapshot && Messages[^1].Id == snapshot.Id)
                    Messages[^1].Complete(snapshot);
                if (update.Kind == AgentEventKind.ToolExecutionEnd && update.Tool?.RequiresApproval == true
                    && (update.Tool.Stage == ToolStage.Completed || update.Message!.Parts.Any(p => p.Kind == ChatPartKind.Rollback)))
                    instanceChanged = true;
                if (update.Session is { } started)
                    ShowSession(started);
                break;
            case AgentEventKind.AgentEnd:
                CanStop = false;
                break;
            case AgentEventKind.AgentSettled:
                if (update.Error is ChatError.Storage or ChatError.Audit or ChatError.StepLimit)
                    Error = ChatPartViewModel.Describe(update.Error);

                if (update.Session is { } saved)
                    session = saved;
                IsGenerating = false;
                if (instanceChanged)
                    InstanceCatalogChanged?.Invoke();
                break;
        }
    }

    private void ShowSession(ChatSession saved)
    {
        session = saved;
        var existing = Sessions.FirstOrDefault(item => item.Id == saved.Id);
        if (existing is null)
            Sessions.Insert(0, saved.Summary());
        else
        {
            var index = Sessions.IndexOf(existing);
            if (index > 0)
                Sessions.Move(index, 0);
            Sessions[0] = saved.Summary();
        }
        OnPropertyChanged(nameof(ActiveSessionId));
        OnPropertyChanged(nameof(Title));
    }

    [RelayCommand]
    private async Task CopyAsync(string? text)
    {
        if (!string.IsNullOrEmpty(text))
            notifications.Show(await clipboard.CopyTextAsync(text) ? Strings.Ai_Copied : Strings.Ai_CopyFailed);
    }

    public async Task StopForExitAsync(CancellationToken cancellationToken)
    {
        SendCommand.Cancel();
        if (SendCommand.ExecutionTask is { } pending)
            await pending.WaitAsync(cancellationToken);
    }

    private void ReportStorageError(Exception ex)
    {
        logger.LogWarning("AI history read failed. Type={Type} Code={Code}", ex.GetType().Name, ex.HResult);
        Error = Strings.Ai_HistoryError;
    }
}
