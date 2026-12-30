/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App.Resources;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;
using Microsoft.Extensions.Logging;

namespace Launcher.App.ViewModels.Settings;

public sealed partial class AiModelChoice(string id) : ObservableObject
{
    public string Id { get; } = id;
    [ObservableProperty] private bool selected;
}

public sealed partial class AiSettingsViewModel
{
    private AiProviderDraft? newDraft;
    private readonly Dictionary<Guid, AiProviderDraft> edits = [];
    private IReadOnlyList<string>? catalog;
    private Guid? catalogId;
    private AiModelChoice[] choices = [];
    private ListCollectionView? filtered;

    [ObservableProperty] private AiProviderDraft? draft;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanInteract))]
    private bool isEditing;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanInteract))]
    private bool isDeletingProvider;
    [ObservableProperty] private string deleteProviderWarning = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanInteract))]
    private bool isSearching;
    [ObservableProperty] private string query = string.Empty;

    public ListCollectionView Results => filtered ??= new ListCollectionView(choices)
    {
        Filter = item => ((AiModelChoice)item).Id.Contains(Query.Trim(), StringComparison.OrdinalIgnoreCase)
    };

    partial void OnQueryChanged(string value) => filtered?.Refresh();

    [RelayCommand]
    private void AskDeleteProvider()
    {
        if (!CanInteract || !Chat.IsIdle || Detail is null)
            return;
        Error = string.Empty;
        DeleteProviderWarning = string.Format(Strings.Ai_DeleteProviderWarning, Detail.Title);
        if (Detail.IsDefault)
        {
            var fallback = Saved.WithoutProvider(Detail.Entry.Id).DefaultProvider;
            DeleteProviderWarning += Environment.NewLine + (fallback is null
                ? Strings.Ai_NoFallback : string.Format(Strings.Ai_DefaultFallback, Card(fallback).Title));
        }
        IsDeletingProvider = true;
    }

    [RelayCommand]
    private Task ConfirmDeleteProviderAsync() => RunAsync(async () =>
    {
        if (!IsDeletingProvider || !Chat.IsIdle || Detail is null)
            return;
        var id = Detail.Entry.Id;
        logger.LogInformation("Removing AI provider. ProviderId={ProviderId} Default={Default}", id, Detail.IsDefault);
        await SaveAsync(Saved.WithoutProvider(id));
        if (edits.Remove(id, out var edit))
            edit.UpdateKey("");
        if (Draft?.Id == id)
            Draft = null;
        status.Remove(id);
        if (catalogId == id)
        {
            catalogId = null;
            catalog = null;
        }
        IsDeletingProvider = false;
        logger.LogInformation("AI provider removed. ProviderId={ProviderId}", id);
    });

    [RelayCommand]
    private void AddProvider()
    {
        Draft = newDraft ??= new(null);
        Error = string.Empty;
        IsEditing = true;
    }

    [RelayCommand]
    private void EditProvider()
    {
        var provider = Detail!.Entry;
        if (!edits.TryGetValue(provider.Id, out var edit))
            edits[provider.Id] = edit = new(provider);
        Draft = edit;
        Error = string.Empty;
        IsEditing = true;
    }

    private async Task<IReadOnlyList<string>> DiscoverAsync(ChatProviderEntry provider, string? key)
    {
        logger.LogInformation("Testing AI connection. ProviderId={ProviderId}", provider.Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var ids = await client.ListModelsAsync(provider.BaseUrl, key, timeout.Token, provider.Id);
            logger.LogInformation("AI connection succeeded. Count={Count}", ids.Count);
            return ids;
        }
        catch (OperationCanceledException)
        {
            throw new ChatException(ChatError.Network);
        }
    }

    [RelayCommand]
    private Task TestConnectionAsync() => RunAsync(async () =>
    {
        var draft = Draft!;
        var provider = draft.Build(Detail?.Entry);
        draft.SetTestResult(null);
        var testingSaved = draft.IsExisting && !draft.HasDraftKey && !draft.RemoveKey
            && provider.BaseUrl == Detail!.Entry.BaseUrl;
        try
        {
            var ids = await DiscoverAsync(provider, draft.KeyInput);
            draft.SetTestResult(ids);
            if (testingSaved)
                SetCatalog(provider.Id, ids);
        }
        catch
        {
            if (testingSaved)
                SetCatalog(provider.Id, null);
            throw;
        }
    }, ChatError.Network);

    private void SetCatalog(Guid id, IReadOnlyList<string>? ids)
    {
        catalogId = id;
        catalog = ids;
        status[id] = ids is null ? Strings.Ai_ConnectionError : Strings.Ai_Connected;
        Refresh();
    }

    [RelayCommand]
    private Task SaveProviderAsync() => RunAsync(async () =>
    {
        var draft = Draft!;
        var entry = draft.Build(Detail?.Entry);
        await Chat.SaveProvidersAsync(Saved.WithProvider(entry), draft.Id, draft.KeyInput);
        if (draft.IsNew)
            newDraft = null;
        else
            edits.Remove(draft.Id);
        if (draft.TestedModels is { } ids)
            SetCatalog(draft.Id, ids);
        else
        {
            status.Remove(draft.Id);
            catalog = null;
            Refresh();
        }
        draft.UpdateKey("");
        Draft = null;
        IsEditing = false;
        ShowProvider(Card(Saved.Providers.Single(p => p.Id == entry.Id)));
    });

    [RelayCommand]
    private Task SearchModelsAsync() => RunAsync(async () =>
    {
        var provider = Detail!.Entry;
        IsSearching = true;
        Query = string.Empty;
        SetChoices([]);
        if (catalogId != provider.Id || catalog is null)
            await FetchAsync(provider);
        else
            SetChoices(catalog);
    }, ChatError.Network);

    [RelayCommand]
    private Task RefreshModelsAsync() => RunAsync(() => FetchAsync(Detail!.Entry), ChatError.Network);

    private async Task FetchAsync(ChatProviderEntry provider)
    {
        try
        {
            var ids = await DiscoverAsync(provider, provider.HasApiKey ? null : "");
            SetCatalog(provider.Id, ids);
            SetChoices(ids);
        }
        catch
        {
            SetCatalog(provider.Id, null);
            throw;
        }
    }

    private void SetChoices(IReadOnlyList<string> ids)
    {
        var selected = choices.Where(m => m.Selected).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        choices = ids.Except(Detail!.Entry.Models.Select(m => m.Id), StringComparer.Ordinal)
            .Select(id => new AiModelChoice(id) { Selected = selected.Contains(id) }).ToArray();
        filtered = null;
        OnPropertyChanged(nameof(Results));
    }

    [RelayCommand]
    private Task AddModelsAsync() => RunAsync(async () =>
    {
        var provider = Detail!.Entry;
        var ids = choices.Where(c => c.Selected).Select(c => c.Id).ToList();
        if (ids.Count == 0 && Query.Trim() is { Length: > 0 } manual)
            ids.Add(manual);
        var additions = ids.Except(provider.Models.Select(m => m.Id), StringComparer.Ordinal).ToArray();
        if (additions.Length == 0)
        {
            Error = Strings.Ai_SelectModels;
            return;
        }
        await SaveAsync(Saved.WithProvider(provider.WithModels(
            provider.Models.Concat(additions.Select(id => new ChatModel(id))))));
        IsSearching = false;
    });
}
