/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App.Resources;
using Launcher.App.ViewModels.Ai;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;
using Microsoft.Extensions.Logging;

namespace Launcher.App.ViewModels.Settings;

public sealed record AiProviderCard(ChatProviderEntry Entry, bool IsDefault, string Status)
{
    public string Title => Entry.Name.Length > 0 ? Entry.Name : Entry.BaseUrl;
    public string Summary => string.Format(Strings.Ai_ProviderSummary,
        Entry.HasApiKey ? Strings.Ai_KeyAuth : Strings.Ai_NoKey,
        Entry.DefaultModel ?? Strings.Ai_NoModel, Entry.Models.Count(m => m.Enabled));
    public string DefaultLabel => IsDefault ? Strings.Ai_Default : Strings.Ai_MakeDefault;
    public bool CanSetDefault => !IsDefault && Entry.CanBeDefault;
}

public sealed record AiModelRow(ChatModel Model, bool IsDefault)
{
    public string DefaultLabel => IsDefault ? Strings.Ai_Default : Strings.Ai_MakeDefault;
    public bool CanSetDefault => !IsDefault && Model.Enabled;
}

public sealed partial class AiSettingsViewModel(
    SettingsPersistenceCoordinator persistence, AiChatViewModel chat, ILlmClient client,
    ILogger<AiSettingsViewModel> logger) : SettingsSectionViewModelBase(persistence)
{
    private readonly Dictionary<Guid, string> status = [];
    private ChatSettings Saved => Chat.Configuration.Settings;
    public AiChatViewModel Chat { get; } = chat;

    [ObservableProperty] private IReadOnlyList<object> sections = [];
    [ObservableProperty] private IReadOnlyList<AiModelRow> models = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsOverview), nameof(IsDetail))]
    private AiProviderCard? detail;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanEdit), nameof(CanInteract))]
    private bool isBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanInteract))]
    private bool isClearing;
    [ObservableProperty] private string error = string.Empty;
    [ObservableProperty] private bool stream = true;

    public bool CanEdit => !IsBusy;
    public bool CanInteract => CanEdit && !IsClearing && !IsEditing && !IsSearching && !IsDeletingProvider;
    public bool IsOverview => Detail is null;
    public bool IsDetail => Detail is not null;
    public bool NeedsProvider => Saved.Providers.Count == 0;
    public bool NeedsModel => Models.Count == 0;

    internal async Task InitializeAsync()
    {
        if (IsBusy || Sections.Count > 0)
            return;
        await RunAsync(async () =>
        {
            await Chat.InitializeAsync();
            await Chat.Configuration.InitializeAsync();
            if (Chat.Configuration.Error.Length > 0)
            {
                Error = Chat.Configuration.Error;
                return;
            }
            Refresh();
            LoadBehavior();
        });
    }

    [ObservableProperty] private string repairRounds = "";
    [ObservableProperty] private string repairWait = "";
    [ObservableProperty] private string repairTimeout = "";

    private void LoadBehavior()
    {
        Stream = Saved.Stream;
        RepairRounds = Saved.Repair.MaxRounds.ToString();
        RepairWait = Saved.Repair.WaitSeconds.ToString();
        RepairTimeout = Saved.Repair.TimeoutSeconds.ToString();
    }

    private AiProviderCard Card(ChatProviderEntry provider) => new(provider, provider.Id == Saved.DefaultProviderId,
        status.GetValueOrDefault(provider.Id, Strings.Ai_Untested));

    private void Refresh()
    {
        // Keep the behavior and privacy sections in the same virtualized scroll host as the cards.
        Sections = [.. Saved.Providers.Select(Card), this];
        OnPropertyChanged(nameof(NeedsProvider));
        if (Detail is { } selected)
        {
            if (Saved.Providers.FirstOrDefault(p => p.Id == selected.Entry.Id) is { } provider)
                ShowProvider(Card(provider));
            else
            {
                Detail = null;
                Models = [];
                OnPropertyChanged(nameof(NeedsModel));
            }
        }
    }

    private async Task RunAsync(Func<Task> operation, ChatError fallback = ChatError.Storage)
    {
        if (IsBusy)
            return;
        IsBusy = true;
        Error = string.Empty;
        try { await operation(); }
        catch (Exception ex)
        {
            var error = ex is ChatException failure ? failure.Error : fallback;
            logger.LogWarning("AI settings operation failed. Error={Error} Type={Type} Code={Code}",
                error, ex.GetType().Name, ex.HResult);
            Error = error == ChatError.Storage ? Strings.Ai_ConfigSaveError : ChatPartViewModel.Describe(error);
            // Restore one-way switch bindings after a failed write.
            if (Sections.Count != 0)
                Refresh();
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void ShowProviders()
    {
        if (IsBusy)
            return;
        IsEditing = IsSearching = IsClearing = IsDeletingProvider = false;
        Error = string.Empty;
        Detail = null;
    }

    [RelayCommand]
    private void ShowProvider(AiProviderCard card)
    {
        Detail = card;
        Models = card.Entry.Models.Select(m => new AiModelRow(m, m.Id == card.Entry.DefaultModel)).ToArray();
        OnPropertyChanged(nameof(NeedsModel));
    }

    private async Task SaveAsync(ChatSettings settings)
    {
        var previous = Saved.DefaultProviderId;
        await Chat.SaveProvidersAsync(settings);
        Refresh();
        if (previous != Saved.DefaultProviderId)
            LoadBehavior();
    }

    [RelayCommand]
    private Task ToggleProviderAsync(AiProviderCard card) => RunAsync(() =>
        SaveAsync(Saved.WithProvider(card.Entry with { Enabled = !card.Entry.Enabled })));

    [RelayCommand]
    private Task DefaultProviderAsync(AiProviderCard card) => Chat.IsIdle && card.CanSetDefault
        ? RunAsync(() => SaveAsync(Saved with { DefaultProviderId = card.Entry.Id })) : Task.CompletedTask;

    [RelayCommand]
    private Task ToggleModelAsync(AiModelRow row) => RunAsync(() =>
    {
        var provider = Detail!.Entry;
        var changed = provider.Models.Select(m => m.Id == row.Model.Id ? m with { Enabled = !m.Enabled } : m);
        return SaveAsync(Saved.WithProvider(provider.WithModels(changed)));
    });

    [RelayCommand]
    private Task DefaultModelAsync(AiModelRow row) => row.CanSetDefault
        ? RunAsync(() => SaveAsync(Saved.WithProvider(Detail!.Entry with { DefaultModel = row.Model.Id })))
        : Task.CompletedTask;

    [RelayCommand]
    private Task SaveBehaviorAsync() => RunAsync(async () =>
    {
        if (!int.TryParse(RepairRounds, out var rounds) || !int.TryParse(RepairWait, out var wait) ||
            !int.TryParse(RepairTimeout, out var timeout) || !new RepairOptions(rounds, wait, timeout).IsValid)
        {
            Error = Strings.Ai_RepairRange;
            return;
        }
        await SaveAsync(Saved with { Stream = Stream, Repair = new(rounds, wait, timeout) });
        LoadBehavior();
    });

    [RelayCommand]
    private void AskClear()
    {
        Error = string.Empty;
        IsClearing = Chat.IsIdle;
    }

    [RelayCommand]
    private Task ConfirmClearAsync() => RunAsync(async () =>
    {
        if (!IsClearing || !Chat.IsIdle)
            return;
        IsClearing = false;
        await Chat.ClearSessionsAsync();
        Error = Chat.Error;
    });

    [RelayCommand]
    private void CloseDialog()
    {
        if (IsBusy)
            return;
        IsEditing = IsSearching = IsClearing = IsDeletingProvider = false;
        Error = string.Empty;
    }
}
