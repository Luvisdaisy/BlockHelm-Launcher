/*
 * BlockHelm Launcher
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models;
using Launcher.Infrastructure.Ai;
using Launcher.Infrastructure.Minecraft;
using Launcher.Infrastructure.Modrinth.Dto;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Modrinth;

public sealed partial class ModrinthService : IFabricLoaderRequirements
{
    private const int MaxApiMetadataBytes = 256 * 1024;
    private const int MaxApiJarBytes = 8 * 1024 * 1024;
    private readonly Dictionary<(string Minecraft, string Version), string> fabricMinimumCache = new();
    private readonly object fabricMinimumCacheLock = new();

    public async Task<string?> GetApiMinimumAsync(
        string minecraftVersion, string versionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(minecraftVersion) || minecraftVersion.Length > 64
            || string.IsNullOrEmpty(versionId) || versionId.Length > 64
            || !versionId.All(char.IsAsciiLetterOrDigit))
            return null;

        var key = (minecraftVersion, versionId);
        lock (fabricMinimumCacheLock)
            if (fabricMinimumCache.TryGetValue(key, out var cached))
                return cached;

        logger.LogDebug("Fabric API requirement lookup started. VersionId={VersionId}", versionId);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var metadataUri = new Uri($"{BaseUrl}/version/{versionId}");
            var metadata = await GetBoundedBytesAsync(metadataUri, MaxApiMetadataBytes, timeout.Token)
                .ConfigureAwait(false);
            if (metadata is null)
                return null;
            var version = JsonSerializer.Deserialize<ModrinthVersion>(metadata);
            if (version is null || version.Id != versionId || version.ProjectId != FabricApiProjectId
                || version.GameVersions?.Contains(minecraftVersion, StringComparer.Ordinal) != true
                || version.Loaders?.Contains("fabric", StringComparer.OrdinalIgnoreCase) != true
                || version.Files is null)
                return null;

            var file = version.Files.FirstOrDefault(item => item is not null && item.IsPrimary)
                       ?? version.Files.FirstOrDefault(item => item is not null);
            if (file is null || file.FileName?.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) != true
                || file.Size is <= 0 or > MaxApiJarBytes
                || file.Hashes?.Sha512 is not { Length: 128 } hash
                || !Uri.TryCreate(file.Url, UriKind.Absolute, out var uri) || !IsFabricCdn(uri))
                return null;

            byte[] expected;
            try { expected = Convert.FromHexString(hash); }
            catch (FormatException) { return null; }

            var bytes = await GetBoundedBytesAsync(uri, MaxApiJarBytes, timeout.Token).ConfigureAwait(false);
            if (bytes is null || (file.Size.HasValue && file.Size.Value != bytes.Length)
                || !CryptographicOperations.FixedTimeEquals(SHA512.HashData(bytes), expected))
                return null;

            using var jar = new MemoryStream(bytes, writable: false);
            var minimum = FabricLoaderRequirements.ReadMinimum(jar);
            if (minimum is not null)
            {
                lock (fabricMinimumCacheLock)
                {
                    if (fabricMinimumCache.Count >= 128)
                        fabricMinimumCache.Clear();
                    fabricMinimumCache[key] = minimum;
                }
                logger.LogDebug("Fabric API requirement lookup completed. VersionId={VersionId}", versionId);
            }
            return minimum;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Fabric API requirement lookup timed out.");
            return null;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException
                                          or InvalidDataException or JsonException or NotSupportedException)
        {
            logger.LogWarning("Fabric API requirement lookup failed. ErrorType={ErrorType}", exception.GetType().Name);
            return null;
        }
    }

    public string? ReadInstalledMinimum(GameInstance instance, LocalMod mod)
    {
        if (instance is null || mod is null || string.IsNullOrWhiteSpace(instance.InstanceDirectory)
            || !Path.IsPathFullyQualified(instance.InstanceDirectory)
            || string.IsNullOrWhiteSpace(mod.FileName) || string.IsNullOrWhiteSpace(mod.FullPath)
            || !Path.IsPathFullyQualified(mod.FullPath)
            || mod.FileName.IndexOfAny(['/', '\\', ':']) >= 0
            || !mod.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            var modsDirectory = Path.Combine(instance.InstanceDirectory, "mods");
            var expected = Path.GetFullPath(Path.Combine(modsDirectory, mod.FileName));
            var actual = Path.GetFullPath(mod.FullPath);
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                return null;
            MinecraftPathGuard.EnsureNoReparsePoints(instance.InstanceDirectory, actual, "Installed mod");
            using var jar = new FileStream(actual, FileMode.Open, FileAccess.Read, FileShare.Read);
            return FabricLoaderRequirements.ReadMinimum(jar);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
                                          or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            logger.LogWarning("Installed mod requirement lookup failed. ErrorType={ErrorType}", exception.GetType().Name);
            return null;
        }
    }

    private static bool IsFabricCdn(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo)
        && string.Equals(uri.IdnHost, "cdn.modrinth.com", StringComparison.OrdinalIgnoreCase);

    private async Task<byte[]?> GetBoundedBytesAsync(Uri uri, int limit, CancellationToken token)
    {
        using var response = await httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode
            || (response.RequestMessage?.RequestUri is { } finalUri && finalUri != uri)
            || response.Content.Headers.ContentLength > limit)
            return null;
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, limit - (int)output.Length + 1)), token)
                .ConfigureAwait(false);
            if (count == 0)
                return output.ToArray();
            if (output.Length + count > limit)
                return null;
            output.Write(buffer, 0, count);
        }
    }
}
