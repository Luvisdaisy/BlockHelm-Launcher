/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App.Resources;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;
using Microsoft.Extensions.Logging;

namespace Launcher.App.ViewModels.Ai;

public sealed partial class AiConfigurationViewModel(IChatConfigurationStore store, ILlmClient client,
    ILogger<AiConfigurationViewModel> logger) : ObservableObject
{
    public const string OllamaUrl = "http://localhost:11434/v1";
    public const string OpenAiUrl = "https://api.openai.com/v1";

    private string? draftKey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModelLabel))]
    [NotifyPropertyChangedFor(nameof(HasSavedKey))]
    private ChatConfiguration? current;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSavedKey))]
    private string baseUrl = OllamaUrl;

    [ObservableProperty]
    private string model = string.Empty;

    [ObservableProperty]
    private bool removeKey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClosed))]
    private bool isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    private bool isBusy;

    [ObservableProperty]
    private string error = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsManualModel))]
    [NotifyPropertyChangedFor(nameof(HasModels))]
    private IReadOnlyList<string> models = [];

    [ObservableProperty]
    private string? selectedModel;

    public bool CanEdit => !IsBusy;
    public bool IsClosed => !IsOpen;
    public bool IsManualModel => Models.Count == 0;
    public bool HasModels => Models.Count > 0;
    public string ModelLabel => Current?.Model ?? Strings.Ai_Configure;
    public bool HasSavedKey => Current is { HasApiKey: true } && BaseUrl.Trim().TrimEnd('/') == Current.BaseUrl;

    private string? KeyInput => RemoveKey ? string.Empty : draftKey ?? (HasSavedKey ? null : string.Empty);

    public void UpdateKey(string key)
    {
        draftKey = string.IsNullOrWhiteSpace(key) ? null : key;
        if (draftKey is not null)
            RemoveKey = false;
    }

    partial void OnBaseUrlChanged(string value)
    {
        EditModel();
        RemoveKey = false;
        draftKey = null;
    }

    partial void OnSelectedModelChanged(string? value)
    {
        if (value is not null)
            Model = value;
    }

    internal async Task InitializeAsync()
    {
        try
        {
            Current = await store.LoadAsync();
        }
        catch (Exception ex)
        {
            Open();
            ReportError(ex, ChatError.Configuration);
        }
    }

    [RelayCommand]
    private void Open()
    {
        BaseUrl = Current?.BaseUrl ?? OllamaUrl;
        Model = Current?.Model ?? string.Empty;
        Error = string.Empty;
        EditModel();
        RemoveKey = false;
        IsOpen = true;
    }

    [RelayCommand]
    private void Close()
    {
        LoadModelsCommand.Cancel();
        draftKey = null;
        IsOpen = false;
    }

    [RelayCommand]
    private void SelectProvider(string url)
    {
        BaseUrl = url;
        EditModel();
        Model = string.Empty;
    }

    [RelayCommand]
    private void EditModel()
    {
        Models = [];
        SelectedModel = null;
    }

    [RelayCommand]
    private async Task LoadModelsAsync(CancellationToken cancellationToken)
    {
        IsBusy = true;
        Error = string.Empty;
        try
        {
            logger.LogInformation("Requesting AI model list");
            Models = await client.ListModelsAsync(BaseUrl, KeyInput, cancellationToken);
            logger.LogInformation("Received AI model list. Count={Count}", Models.Count);
            if (Models.Count == 0)
                Error = Strings.Ai_ModelError;
            else
                SelectedModel = Models.Contains(Model) ? Model : Models[0];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ReportError(ex, ChatError.Network);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        IsBusy = true;
        Error = string.Empty;
        try
        {
            Current = await store.SaveAsync(BaseUrl, Model, KeyInput);
            Close();
        }
        catch (Exception ex)
        {
            ReportError(ex, ChatError.Storage);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ReportError(Exception ex, ChatError fallback)
    {
        var error = ex is ChatException failure ? failure.Error : fallback;
        logger.LogWarning("AI configuration operation failed. Error={Error} Type={Type} Code={Code}",
            error, ex.GetType().Name, ex.HResult);
        Error = error == ChatError.Storage ? Strings.Ai_ConfigSaveError : ChatPartViewModel.Describe(error);
    }
}
