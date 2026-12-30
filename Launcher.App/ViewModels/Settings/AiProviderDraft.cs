/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using CommunityToolkit.Mvvm.ComponentModel;
using Launcher.App.Resources;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;

namespace Launcher.App.ViewModels.Settings;

public sealed record AiPreset(string Name, string? Url, ChatProvider Protocol = ChatProvider.OpenAiCompatible)
{
    public override string ToString() => Name;
}

public sealed record AiProtocolOption(ChatProvider Protocol, string Name)
{
    public override string ToString() => Name;
}

public sealed partial class AiProviderDraft : ObservableObject
{
    public IReadOnlyList<AiProtocolOption> Protocols { get; } =
    [
        new(ChatProvider.OpenAiCompatible, Strings.Ai_ProviderOpenAi),
        new(ChatProvider.Unsloth, Strings.Ai_ProviderLocal)
    ];

    public IReadOnlyList<AiPreset> Presets { get; } =
    [
        new(Strings.Ai_OpenAi, "https://api.openai.com/v1"),
        new(Strings.Ai_DeepSeek, "https://api.deepseek.com"),
        new(Strings.Ai_Zhipu, "https://open.bigmodel.cn/api/paas/v4"),
        new(Strings.Ai_SiliconFlow, "https://api.siliconflow.cn/v1"),
        new(Strings.Ai_ProviderLocal, "http://localhost:8888/v1", ChatProvider.Unsloth),
        new(Strings.Ai_Custom, null)
    ];

    private readonly ChatProviderEntry? original;
    private string? draftKey;

    public AiProviderDraft(ChatProviderEntry? entry)
    {
        original = entry;
        Id = entry?.Id ?? Guid.NewGuid();
        preset = entry is null ? Presets[0] : Presets.FirstOrDefault(p => p.Url == entry.BaseUrl) ?? Presets[^1];
        baseUrl = entry?.BaseUrl ?? preset.Url!;
        name = entry?.Name ?? preset.Name;
        protocol = entry?.Protocol ?? preset.Protocol;
    }

    public Guid Id { get; }
    public bool IsNew => original is null;
    public bool IsExisting => !IsNew;
    public string Title => IsNew ? Strings.Ai_AddProvider : Strings.Ai_EditProvider;
    public bool ShowUrl => IsExisting || Preset.Url is null;
    // Unsloth also authenticates every request with its sk-unsloth- key.
    public bool ShowKey => true;
    public bool CanRemoveKey => original?.HasApiKey == true;
    public bool EndpointChanged => CanRemoveKey && !HasSavedKey;
    public bool HasSavedKey => original?.HasApiKey == true && BaseUrl.Trim().TrimEnd('/') == original.BaseUrl;
    public string KeyHint => HasSavedKey ? string.Format(Strings.Ai_KeySet, original!.KeySuffix) : "";
    public bool HasDraftKey => draftKey is not null;
    public string TestResult => TestedModels is null ? "" : string.Format(Strings.Ai_TestResult, TestedModels.Count);
    internal string? KeyInput => RemoveKey ? "" : draftKey ?? (HasSavedKey ? null : "");
    internal IReadOnlyList<string>? TestedModels { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowUrl))]
    private AiPreset preset;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSavedKey), nameof(KeyHint), nameof(EndpointChanged))]
    private string baseUrl;
    [ObservableProperty] private ChatProvider protocol;
    [ObservableProperty] private string name;
    [ObservableProperty] private bool removeKey;
    [ObservableProperty] private int keyRevision;

    partial void OnPresetChanged(AiPreset? oldValue, AiPreset newValue)
    {
        if (string.IsNullOrWhiteSpace(Name) || Name == oldValue?.Name)
            Name = newValue.Url is null ? "" : newValue.Name;
        Protocol = newValue.Protocol;
        BaseUrl = newValue.Url ?? (IsNew ? "" : BaseUrl);
    }

    partial void OnProtocolChanged(ChatProvider value) => SetTestResult(null);

    partial void OnBaseUrlChanged(string value)
    {
        RemoveKey = false;
        UpdateKey("");
        KeyRevision++;
    }

    partial void OnRemoveKeyChanged(bool value)
    {
        if (value)
        {
            UpdateKey("");
            KeyRevision++;
        }
        SetTestResult(null);
    }

    public void UpdateKey(string value)
    {
        draftKey = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (draftKey is not null)
            RemoveKey = false;
        OnPropertyChanged(nameof(HasDraftKey));
        SetTestResult(null);
    }

    internal void SetTestResult(IReadOnlyList<string>? models)
    {
        TestedModels = models;
        OnPropertyChanged(nameof(TestResult));
    }

    internal ChatProviderEntry Build(ChatProviderEntry? current)
    {
        if (IsNew && Preset is { Url: not null } && draftKey is null)
            throw new ChatException(ChatError.Authentication);
        if (original?.HasApiKey == true && !HasSavedKey && draftKey is null && !RemoveKey)
            throw new ChatException(ChatError.Configuration);

        if (current?.Id != original?.Id)
            throw new ChatException(ChatError.Configuration);
        return current is null
            ? new(Id, Name.Trim(), BaseUrl, Protocol, [])
            : current with { Name = Name.Trim(), BaseUrl = BaseUrl, Protocol = Protocol };
    }
}
