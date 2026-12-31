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
using Launcher.Application.Services;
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
    ILogger<AiChatViewModel> logger,
    IGameInstanceService? instanceService = null,
    ISettingsService? settingsService = null) : ObservableObject
{
    private readonly IGameInstanceService? linkedInstanceService = instanceService;
    private readonly ISettingsService? linkedSettingsService = settingsService;
    private ChatSession session = ChatSession.Create();
    private ChatTurnViewModel? activeTurn;
    private bool initialized;
    private bool instanceChanged;

    public event Action? InstanceCatalogChanged;
    public event Action? SettingsRequested;

    internal AgentEnvironment PageEnvironment { get; set; } = new(Launcher.App.Models.NavigationCatalog.AiPage, null);

    [RelayCommand]
    private void OpenSettings() => SettingsRequested?.Invoke();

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

    public bool IsIdle => !IsBusy && !IsGenerating && !IsHistoryDialogOpen;
    public bool HasSession => session.Messages.Count > 0;
    public string SessionUsage
    {
        get
        {
            var total = session.Messages.Sum(m => m.Usage?.Total ?? 0);
            return total > 0 ? string.Format(Strings.Ai_SessionTokens, total) : string.Empty;
        }
    }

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
        if (session.Id != selected.Id)
        {
            LinkedInstance = null;
            SelectedLinkChoice = null;
        }
        session = selected;
        Configuration.ResetSelection();
        Messages = new(Arrange(selected.Messages));
        Prompt = Error = string.Empty;
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(HasSession));
        OnPropertyChanged(nameof(SessionUsage));
        OnPropertyChanged(nameof(ActiveSessionId));
    }

    [RelayCommand]
    private void Suggest(string question) => Prompt = question;

    private bool CanSend() => IsIdle && !string.IsNullOrWhiteSpace(Prompt);

    internal async Task SaveProvidersAsync(ChatSettings settings, Guid? keyProviderId = null, string? apiKey = null)
    {
        var previous = Configuration.Settings;
        var requiresIdle = previous.DefaultProvider != settings.DefaultProvider
            || settings.Providers.Count < previous.Providers.Count
            || (keyProviderId.HasValue && keyProviderId == previous.DefaultProviderId);
        // Each model request resolves its key again. Exclude new turns until the save settles.
        if (requiresIdle && !IsIdle)
            throw new ChatException(ChatError.Configuration);
        if (requiresIdle)
            IsBusy = true;
        try { await Configuration.SaveAsync(settings, keyProviderId, apiKey); }
        finally
        {
            if (requiresIdle)
                IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSend), IncludeCancelCommand = true)]
    private async Task SendAsync(CancellationToken cancellationToken)
    {
        if (!CanSend())
            return;
        if (Configuration.Current is not { } settings)
        {
            OpenSettings();
            return;
        }

        settings = settings with { Environment = PageEnvironment };

        Error = string.Empty;
        var question = Prompt.Trim();
        var previousCount = session.Messages.Count;
        Prompt = string.Empty;
        if (pendingAnalysis is not null && ReferenceEquals(pendingAnalysis, LinkedInstance))
        {
            settings = settings with { AnalyzeFailure = true };
            pendingAnalysis = null;
        }
        await loop.RunAsync(session, settings, question,
            update => dispatcher.Invoke(() => Project(update)), cancellationToken, LinkedInstance);
        if (instanceChanged && LinkedInstance is { } linked && IsIdle)
            await LoadLinkAsync(null, null, linked);
        if (session.Messages.Count == previousCount && Prompt.Length == 0)
            Prompt = question;
    }

    private void Project(AgentEvent update)
    {
        switch (update.Kind)
        {
            case AgentEventKind.AgentStart:
                activeTurn = new(live: true);
                instanceChanged = false;
                IsGenerating = CanStop = true;
                break;
            case AgentEventKind.MessageStart when update.Message is { Role: ChatRole.User } user:
                Messages.Add(new UserChatMessageViewModel(user));
                break;
            case AgentEventKind.Reasoning when update.Message is { } ongoing:
                activeTurn?.ShowReasoning(ongoing.Id, update.PartIndex);
                break;
            case AgentEventKind.MessageUpdate when update.Message is { } streaming && update.Delta is { } delta:
                activeTurn?.Find(streaming.Id, update.PartIndex)?.Append(delta);
                break;
            case AgentEventKind.MessageStart:
            case AgentEventKind.ToolExecutionStart:
            case AgentEventKind.ApprovalRequested:
            case AgentEventKind.ToolExecutionUpdate:
            case AgentEventKind.ToolExecutionEnd:
            case AgentEventKind.MessageEnd:
                if (update.Message is { Role: not ChatRole.User } snapshot && activeTurn is { } turn)
                {
                    turn.Project(snapshot, loop.Decide);
                    if (Messages.LastOrDefault() != turn)
                        Messages.Add(turn);
                }
                if (update.Kind == AgentEventKind.ToolExecutionEnd && update.Tool?.RequiresApproval == true
                    && update.Tool.Name != "authorize_launch_option"
                    && (update.Tool.Stage == ToolStage.Completed || update.Message!.Parts.Any(p => p.Kind == ChatPartKind.Rollback)))
                    instanceChanged = true;
                if (update.Session is { } started)
                    ShowSession(started);
                break;
            case AgentEventKind.AgentEnd:
                CanStop = false;
                break;
            case AgentEventKind.AgentSettled:
                if (activeTurn is { } finished)
                {
                    finished.Settle(update.Error);
                    if (Messages.LastOrDefault() != finished && update.Error != ChatError.None)
                        Error = ChatPartViewModel.Describe(update.Error);
                    activeTurn = null;
                }
                else if (update.Error != ChatError.None)
                    Error = ChatPartViewModel.Describe(update.Error);

                if (update.Session is { } saved)
                    session = saved;
                OnPropertyChanged(nameof(SessionUsage));
                IsGenerating = false;
                if (instanceChanged)
                    InstanceCatalogChanged?.Invoke();
                break;
        }
    }

    internal static IEnumerable<ChatMessageViewModel> Arrange(IReadOnlyList<ChatMessage> messages)
    {
        for (var i = 0; i < messages.Count;)
        {
            if (messages[i].Role == ChatRole.User)
            {
                yield return new UserChatMessageViewModel(messages[i++]);
                continue;
            }

            // One JSONL session may contain both legacy and newly recorded turns.
            var start = i;
            ChatMessage? final = null;
            while (i < messages.Count && messages[i].Role != ChatRole.User)
            {
                if (messages[i] is { Role: ChatRole.Assistant, IsFinal: true })
                    final = messages[i];
                i++;
            }
            if (final is null)
            {
                var legacy = new ChatMessageViewModel(messages[start]);
                for (var j = start + 1; j < i; j++)
                    legacy.Apply(messages[j], null);
                yield return legacy;
            }
            else
            {
                var turn = new ChatTurnViewModel(live: false);
                for (var j = start; j < i; j++)
                    turn.Project(messages[j]);
                turn.Settle(ChatError.None, final);
                yield return turn;
            }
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
        OnPropertyChanged(nameof(HasSession));
        OnPropertyChanged(nameof(SessionUsage));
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
        logger.LogWarning("AI history operation failed. Type={Type} Code={Code}", ex.GetType().Name, ex.HResult);
        Error = Strings.Ai_HistoryError;
    }
}
