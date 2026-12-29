/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using CommunityToolkit.Mvvm.ComponentModel;
using Launcher.App.Resources;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;
using Microsoft.Extensions.Logging;

namespace Launcher.App.ViewModels.Ai;

// Shared by the settings section and chat. Model selection is local to the current conversation.
public sealed partial class AiConfigurationViewModel(IChatConfigurationStore store,
    ILogger<AiConfigurationViewModel> logger) : ObservableObject
{
    private Task? initialization;
    internal ChatSettings Settings { get; private set; } = ChatSettings.Empty;

    [ObservableProperty] private string error = string.Empty;
    [ObservableProperty] private IReadOnlyList<string> models = [];
    [ObservableProperty] private string? selectedModel;

    public ChatConfiguration? Current => ChatConfiguration.Resolve(Settings, SelectedModel);
    public bool HasModels => Models.Count != 0;
    public bool NeedsSetup => !HasModels;

    internal Task InitializeAsync()
    {
        if (initialization is null || (initialization.IsCompleted && Error.Length > 0))
            initialization = LoadAsync();
        return initialization;
    }

    private async Task LoadAsync()
    {
        try
        {
            Apply(await store.LoadSettingsAsync());
            Error = string.Empty;
        }
        catch (Exception ex)
        {
            logger.LogWarning("AI settings load failed. Type={Type} Code={Code}", ex.GetType().Name, ex.HResult);
            Error = Strings.Ai_LoadError;
        }
    }

    internal async Task SaveAsync(ChatSettings settings, Guid? keyProviderId = null, string? apiKey = null)
    {
        if (Error.Length != 0)
            throw new ChatException(ChatError.Storage);
        Apply(await store.SaveSettingsAsync(settings, keyProviderId, apiKey));
    }

    internal void ResetSelection() => SelectedModel = Settings.DefaultProvider?.DefaultModel;

    private void Apply(ChatSettings settings)
    {
        var previous = Settings.DefaultProvider;
        var selected = SelectedModel;
        Settings = settings;
        var provider = settings.DefaultProvider;
        Models = provider is { Enabled: true }
            ? provider.Models.Where(m => m.Enabled).Select(m => m.Id).ToArray() : [];
        SelectedModel = previous?.Id == provider?.Id && previous?.DefaultModel == provider?.DefaultModel
            && selected is not null && Models.Contains(selected) ? selected : provider?.DefaultModel;
        OnPropertyChanged(nameof(HasModels));
        OnPropertyChanged(nameof(NeedsSetup));
    }
}
