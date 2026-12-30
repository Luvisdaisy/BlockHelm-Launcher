/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

namespace Launcher.Domain.Models.Ai;

public enum ChatProvider { OpenAiCompatible, Unsloth }

public sealed record ChatModel(string Id, bool Enabled = true);

public sealed record ChatProviderEntry(Guid Id, string Name, string BaseUrl, ChatProvider Protocol,
    IReadOnlyList<ChatModel> Models, string? DefaultModel = null, bool Enabled = true,
    bool HasApiKey = false, string KeySuffix = "")
{
    public ChatProviderEntry WithModels(IEnumerable<ChatModel> models)
    {
        var entries = models.ToArray();
        var selected = entries.Any(m => m.Enabled && m.Id == DefaultModel)
            ? DefaultModel : entries.FirstOrDefault(m => m.Enabled)?.Id;
        return this with { Models = entries, DefaultModel = selected };
    }
}

public sealed record ChatGeneration(double? Temperature = null, int? MaxTokens = null)
{
    public bool IsValid() => (Temperature is null or >= 0 and <= 2) && MaxTokens is null or > 0;
}

public sealed record ChatSettings(IReadOnlyList<ChatProviderEntry> Providers, Guid? DefaultProviderId,
    ChatGeneration Generation, bool Stream = true, IReadOnlyDictionary<Guid, ChatGeneration>? LegacyOverrides = null)
{
    public static ChatSettings Empty { get; } = new([], null, new());

    public ChatProviderEntry? DefaultProvider => Providers.FirstOrDefault(p => p.Id == DefaultProviderId);

    public ChatGeneration CurrentGeneration => DefaultProviderId is { } id
        && LegacyOverrides?.TryGetValue(id, out var generation) == true ? generation : Generation;

    public ChatSettings WithProvider(ChatProviderEntry provider)
    {
        var entries = Providers.Any(p => p.Id == provider.Id)
            ? Providers.Select(p => p.Id == provider.Id ? provider : p).ToArray()
            : [.. Providers, provider];
        // Never redirect conversations to a different endpoint when the default is disabled.
        return this with { Providers = entries, DefaultProviderId = DefaultProviderId ?? provider.Id };
    }
}
