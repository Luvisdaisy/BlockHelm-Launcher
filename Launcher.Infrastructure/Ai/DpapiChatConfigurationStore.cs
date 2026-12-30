/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;
using Launcher.Infrastructure.Accounts.Credentials;
using Launcher.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Ai;

public sealed class DpapiChatConfigurationStore(LauncherPathProvider paths,
    ILogger<DpapiChatConfigurationStore> logger) : IChatConfigurationStore, IChatEndpointResolver
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private readonly string path = Path.Combine(paths.AiDataDirectory, "config.json");

    private readonly SemaphoreSlim gate = new(1, 1);

    private sealed record SavedConfiguration(string BaseUrl, string Model, byte[]? ProtectedKey,
        ChatProvider? Provider = null, double? Temperature = null, int? MaxTokens = null,
        Guid ProfileId = default, string ProfileName = "");

    private sealed record SavedProvider(Guid Id, string Name, string BaseUrl, ChatProvider Protocol,
        ChatModel[] Models, string? DefaultModel, bool Enabled, byte[]? ProtectedKey);

    private sealed record SavedSettings(int Version, SavedProvider[] Providers, Guid? DefaultProviderId,
        ChatGeneration Generation, bool Stream, IReadOnlyDictionary<Guid, ChatGeneration>? LegacyOverrides,
        RepairOptions? Repair = null);

    private ChatSettings Describe(SavedSettings saved)
    {
        if (saved.Version != 3 || saved.Providers is null || saved.Providers.Any(p => p is null)
            || saved.Providers.Select(p => p.Id).Distinct().Count() != saved.Providers.Length
            || (saved.DefaultProviderId is { } id && !saved.Providers.Any(p => p.Id == id))
            || saved.Generation?.IsValid() != true
            || saved.LegacyOverrides?.Values.Any(g => g?.IsValid() != true) == true)
            throw new ChatException(ChatError.Configuration);

        var entries = saved.Providers.Select(provider =>
        {
            var url = NormalizeUrl(provider.BaseUrl);
            if (provider.Name is null || provider.Name.Length > 80 || provider.Name.Any(char.IsControl)
                || !Enum.IsDefined(provider.Protocol) || provider.Models is null
                || provider.Models.Any(m => m is null || string.IsNullOrWhiteSpace(m.Id) || m.Id.Any(char.IsControl))
                || provider.Models.Select(m => m.Id).Distinct().Count() != provider.Models.Length
                || (provider.DefaultModel is null ? provider.Models.Any(m => m.Enabled)
                    : !provider.Models.Any(m => m.Enabled && m.Id == provider.DefaultModel)))
                throw new ChatException(ChatError.Configuration);

            var suffix = string.Empty;
            if (provider.ProtectedKey is not null)
            {
                try
                {
                    var key = ResolveKey(url, null, provider);
                    if (key.Length > 4)
                        suffix = key[^4..];
                }
                catch (ChatException)
                {
                    // A different Windows account can still replace a key without losing other providers.
                    logger.LogWarning("Cannot read AI key suffix. ProviderId={ProviderId}", provider.Id);
                }
            }
            return new ChatProviderEntry(provider.Id, provider.Name, url, provider.Protocol, provider.Models,
                provider.DefaultModel, provider.Enabled, provider.ProtectedKey is not null, suffix);
        }).ToArray();
        return new(entries, saved.DefaultProviderId, saved.Generation, saved.Stream, saved.LegacyOverrides)
        {
            Repair = saved.Repair is { IsValid: true } options ? options : new()
        };
    }

    public async Task<ChatSettings> LoadSettingsAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (saved, migrate) = await ReadAsync(cancellationToken).ConfigureAwait(false);
            var settings = Describe(saved);
            if (migrate)
            {
                logger.LogInformation("Migrating AI profiles. Count={Count}", saved.Providers.Length);
                await AtomicJsonFileWriter.WriteAsync(path, saved, Options, cancellationToken).ConfigureAwait(false);
                logger.LogInformation("AI profile migration completed");
            }
            return settings;
        }
        finally { gate.Release(); }
    }

    public async Task<ChatSettings> SaveSettingsAsync(ChatSettings settings, Guid? keyProviderId = null,
        string? apiKey = null, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            logger.LogInformation("Saving AI settings. Count={Count}", settings.Providers.Count);
            var (previous, _) = await ReadAsync(cancellationToken).ConfigureAwait(false);
            var existing = previous.Providers.ToDictionary(p => p.Id);
            var removed = existing.Keys.Except(settings.Providers.Select(p => p.Id)).ToArray();
            foreach (var id in removed)
                settings = settings.WithoutProvider(id);
            if (apiKey is not null && !settings.Providers.Any(p => p.Id == keyProviderId))
                throw new ChatException(ChatError.Configuration);

            var providers = settings.Providers.Select(p =>
            {
                var url = NormalizeUrl(p.BaseUrl);
                existing.TryGetValue(p.Id, out var prior);
                var encrypted = prior?.BaseUrl == url ? prior.ProtectedKey : null;
                if (p.Id == keyProviderId && apiKey is not null)
                {
                    var key = ResolveKey(url, apiKey, null);
                    encrypted = key.Length == 0 ? null : Protect(url, key);
                }
                return new SavedProvider(p.Id, p.Name.Trim(), url, p.Protocol, p.Models.ToArray(),
                    p.DefaultModel, p.Enabled, encrypted);
            }).ToArray();
            var updated = new SavedSettings(3, providers, settings.DefaultProviderId, settings.Generation,
                settings.Stream, settings.LegacyOverrides, settings.Repair);
            var result = Describe(updated);
            await AtomicJsonFileWriter.WriteAsync(path, updated, Options, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("AI settings saved. Count={Count} Removed={Removed} Default={DefaultProviderId}",
                providers.Length, removed.Length, updated.DefaultProviderId);
            return result;
        }
        catch (Exception ex)
        {
            logger.LogWarning("AI settings save failed. Type={Type} Code={Code}", ex.GetType().Name, ex.HResult);
            throw;
        }
        finally { gate.Release(); }
    }

    private static byte[] Protect(string baseUrl, string key)
    {
        // Bind ciphertext to its destination even if the JSON is edited.
        var bytes = Encoding.UTF8.GetBytes(baseUrl + "\n" + key);
        try { return WindowsDpapiProtector.Protect(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static ChatProvider InferLegacyProvider(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.Port == 8888
            ? ChatProvider.Unsloth
            : ChatProvider.OpenAiCompatible;

    public async Task<string> ResolveKeyAsync(string baseUrl, string? apiKey, CancellationToken cancellationToken,
        Guid providerId = default)
    {
        var saved = apiKey is null
            ? (await ReadAsync(cancellationToken).ConfigureAwait(false)).Settings.Providers.SingleOrDefault(p => p.Id == providerId)
            : null;
        return ResolveKey(NormalizeUrl(baseUrl), apiKey, saved);
    }

    private string ResolveKey(string baseUrl, string? apiKey, SavedProvider? saved)
    {
        if (apiKey is not null)
        {
            var key = apiKey.Trim();
            if (key.Any(c => c is < '!' or > '~'))
                throw new ChatException(ChatError.Configuration);
            return key;
        }

        if (saved?.ProtectedKey is null || saved.BaseUrl != baseUrl)
            return string.Empty;

        try
        {
            var bytes = WindowsDpapiProtector.Unprotect(saved.ProtectedKey);
            try
            {
                var value = Encoding.UTF8.GetString(bytes);
                var prefix = baseUrl + "\n";
                if (!value.StartsWith(prefix, StringComparison.Ordinal))
                    throw new ChatException(ChatError.Configuration);
                return value[prefix.Length..];
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            logger.LogWarning("AI key decryption failed. Code={Code}", ex.NativeErrorCode);
            throw new ChatException(ChatError.Configuration);
        }
    }

    private async Task<(SavedSettings Settings, bool Migrate)> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return (new(3, [], null, new(), true, null), false);

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("version", out _))
            return (root.Deserialize<SavedSettings>(Options)!, false);

        // v1 was one object, v2 an ordered list. Identical URLs may represent different accounts.
        SavedConfiguration[] profiles = root.ValueKind == JsonValueKind.Array
            ? root.Deserialize<SavedConfiguration[]>(Options)! : [root.Deserialize<SavedConfiguration>(Options)!];
        if (profiles.Any(p => p is null) || profiles.Select(p => p.ProfileId).Distinct().Count() != profiles.Length)
            throw new ChatException(ChatError.Configuration);

        var first = profiles.FirstOrDefault();
        var generation = new ChatGeneration(first?.Temperature, first?.MaxTokens);
        var overrides = new Dictionary<Guid, ChatGeneration>();
        var providers = profiles.Select(profile =>
        {
            var url = NormalizeUrl(profile.BaseUrl);
            var options = new ChatGeneration(profile.Temperature, profile.MaxTokens);
            if (options != generation)
                overrides.Add(profile.ProfileId, options);
            return new SavedProvider(profile.ProfileId, profile.ProfileName ?? "", url,
                profile.Provider ?? InferLegacyProvider(url), [new(profile.Model)], profile.Model, true, profile.ProtectedKey);
        }).ToArray();
        return (new(3, providers, first?.ProfileId, generation, true, overrides.Count > 0 ? overrides : null), true);
    }

    public string NormalizeUrl(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ChatException(ChatError.Configuration);

        return uri.AbsoluteUri.TrimEnd('/');
    }
}
