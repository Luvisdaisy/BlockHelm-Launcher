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
    ILogger<DpapiChatConfigurationStore> logger) : IChatConfigurationStore
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private readonly string path = Path.Combine(paths.AiDataDirectory, "config.json");

    private sealed record SavedConfiguration(string BaseUrl, string Model, byte[]? ProtectedKey);

    public async Task<ChatConfiguration?> LoadAsync(CancellationToken cancellationToken = default)
    {
        var saved = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (saved is null)
            return null;

        if (string.IsNullOrWhiteSpace(saved.Model))
            throw new ChatException(ChatError.Configuration);

        return new(NormalizeUrl(saved.BaseUrl), saved.Model, saved.ProtectedKey is not null);
    }

    public async Task<ChatConfiguration> SaveAsync(string baseUrl, string model, string? apiKey,
        CancellationToken cancellationToken = default)
    {
        baseUrl = NormalizeUrl(baseUrl);
        model = model.Trim();
        if (model.Length == 0 || model.Any(char.IsControl))
            throw new ChatException(ChatError.Configuration);

        logger.LogInformation("Saving AI configuration");
        var key = await ResolveKeyAsync(baseUrl, apiKey, cancellationToken).ConfigureAwait(false);
        byte[]? encrypted = null;
        if (key.Length > 0)
        {
            // Include the destination in the protected payload so editing config.json cannot redirect a key.
            var bytes = Encoding.UTF8.GetBytes(baseUrl + "\n" + key);
            try
            {
                encrypted = WindowsDpapiProtector.Protect(bytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }

        await AtomicJsonFileWriter.WriteAsync(path, new SavedConfiguration(baseUrl, model, encrypted),
            Options, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("AI configuration saved. HasKey={HasKey}", encrypted is not null);
        return new(baseUrl, model, encrypted is not null);
    }

    internal async Task<string> ResolveKeyAsync(string baseUrl, string? apiKey, CancellationToken cancellationToken)
    {
        if (apiKey is not null)
        {
            var key = apiKey.Trim();
            if (key.Any(c => c is < '!' or > '~'))
                throw new ChatException(ChatError.Configuration);
            return key;
        }

        var saved = await ReadAsync(cancellationToken).ConfigureAwait(false);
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

    private async Task<SavedConfiguration?> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return null;

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<SavedConfiguration>(stream, Options, cancellationToken)
            .ConfigureAwait(false) ?? throw new ChatException(ChatError.Configuration);
    }

    internal static string NormalizeUrl(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ChatException(ChatError.Configuration);

        return uri.AbsoluteUri.TrimEnd('/');
    }
}
