/*
 * BlockHelm Launcher
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace Launcher.Infrastructure.Ai;

internal static class FabricLoaderRequirements
{
    private const int MaxArchiveBytes = 128 * 1024 * 1024;
    private const int MaxMetadataBytes = 64 * 1024;
    private const int MaxNestedBytes = 8 * 1024 * 1024;
    private const int MaxTotalNestedBytes = 24 * 1024 * 1024;
    private const int MaxNestedCount = 32;
    private const int MaxDepth = 3;
    private const int MaxEntries = 8192;
    private const int MaxDirectoryBytes = 4 * 1024 * 1024;

    // The caller retains ownership of the stream. Seekable streams retain their position.
    internal static string? ReadMinimum(Stream jar)
    {
        ArgumentNullException.ThrowIfNull(jar);
        long? position = jar.CanSeek ? jar.Position : null;
        try
        {
            if (jar.CanSeek)
                return ReadArchive(jar, new ReadBudget(), 0);

            using var buffer = ReadBounded(jar, MaxArchiveBytes);
            return buffer is null ? null : ReadArchive(buffer, new ReadBudget(), 0);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
                                          or JsonException or NotSupportedException or ArgumentException)
        {
            return null;
        }
        finally
        {
            if (position.HasValue)
                jar.Position = position.Value;
        }
    }

    // Null means the archive could not be fully inspected. An empty string means
    // the inspected metadata contains no explicit lower bound.
    internal static string? ReadRequirement(Stream jar)
    {
        ArgumentNullException.ThrowIfNull(jar);
        long? position = jar.CanSeek ? jar.Position : null;
        try
        {
            var budget = new ReadBudget();
            if (jar.CanSeek)
            {
                var minimum = ReadArchive(jar, budget, 0);
                return minimum ?? (budget.Incomplete ? null : string.Empty);
            }
            using var buffer = ReadBounded(jar, MaxArchiveBytes);
            if (buffer is null)
                return null;
            var result = ReadArchive(buffer, budget, 0);
            return result ?? (budget.Incomplete ? null : string.Empty);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
                                          or JsonException or NotSupportedException or ArgumentException)
        {
            return null;
        }
        finally
        {
            if (position.HasValue)
                jar.Position = position.Value;
        }
    }

    private static string? ReadArchive(Stream stream, ReadBudget budget, int depth)
    {
        if (!HasSafeDirectory(stream))
        {
            budget.Incomplete = true;
            return null;
        }

        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
            if (!entries.TryAdd(entry.FullName, entry))
            {
                budget.Incomplete = true;
                return null;
            }

        if (!entries.TryGetValue("fabric.mod.json", out var metadata)
            || metadata.Length > MaxMetadataBytes)
        {
            budget.Incomplete = true;
            return null;
        }

        using var metadataStream = metadata.Open();
        using var bytes = ReadBounded(metadataStream, MaxMetadataBytes);
        if (bytes is null)
        {
            budget.Incomplete = true;
            return null;
        }
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            budget.Incomplete = true;
            return null;
        }

        string? minimum = null;
        if (TryProperty(root, "depends", out var depends))
        {
            if (depends.ValueKind != JsonValueKind.Object)
                budget.Incomplete = true;
            else if (TryProperty(depends, "fabricloader", out var predicate))
            {
                minimum = ReadPredicate(predicate);
                if (minimum is null && !(predicate.ValueKind == JsonValueKind.String && predicate.GetString()?.Trim() == "*"))
                    budget.Incomplete = true;
            }
        }

        if (!TryProperty(root, "jars", out var jars))
            return minimum;
        if (jars.ValueKind != JsonValueKind.Array || depth >= MaxDepth && jars.GetArrayLength() > 0)
        {
            budget.Incomplete = true;
            return minimum;
        }

        foreach (var nested in jars.EnumerateArray())
        {
            if (budget.Count >= MaxNestedCount)
            {
                budget.Incomplete = true;
                break;
            }
            if (!TryProperty(nested, "file", out var file) || file.ValueKind != JsonValueKind.String)
            {
                budget.Incomplete = true;
                continue;
            }
            var name = file.GetString();
            if (!IsNestedPath(name) || !entries.TryGetValue(name!, out var entry)
                || entry.Length <= 0 || entry.Length > MaxNestedBytes
                || entry.Length > MaxTotalNestedBytes - budget.Bytes)
            {
                budget.Incomplete = true;
                continue;
            }

            budget.Count++;
            budget.Bytes += (int)entry.Length;
            try
            {
                using var nestedStream = entry.Open();
                using var nestedBytes = ReadBounded(nestedStream, (int)entry.Length);
                if (nestedBytes is null)
                {
                    budget.Incomplete = true;
                    continue;
                }
                minimum = Higher(minimum, ReadArchive(nestedBytes, budget, depth + 1));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException
                                              or JsonException or NotSupportedException or ArgumentException)
            {
                // An unreadable nested archive supplies no trustworthy requirement.
                budget.Incomplete = true;
            }
        }
        return minimum;
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object)
            return false;
        var found = false;
        foreach (var property in element.EnumerateObject())
        {
            if (!property.NameEquals(name))
                continue;
            if (found)
                throw new InvalidDataException("Duplicate Fabric metadata property.");
            value = property.Value;
            found = true;
        }
        return found;
    }

    private static string? ReadPredicate(JsonElement predicate)
    {
        if (predicate.ValueKind == JsonValueKind.String)
            return ReadMinimumToken(predicate.GetString());
        if (predicate.ValueKind != JsonValueKind.Array || predicate.GetArrayLength() is 0 or > 32)
            return null;

        // Fabric arrays are alternatives. Every alternative must supply a known bound.
        string? minimum = null;
        foreach (var alternative in predicate.EnumerateArray())
        {
            var bound = alternative.ValueKind == JsonValueKind.String
                ? ReadMinimumToken(alternative.GetString())
                : null;
            if (bound is null)
                return null;
            if (minimum is null || Compare(bound, minimum) < 0)
                minimum = bound;
        }
        return minimum;
    }

    private static string? ReadMinimumToken(string? text)
    {
        if (text is null || text.Length > 64)
            return null;
        var token = text.Trim();
        if (token.StartsWith(">=", StringComparison.Ordinal))
            token = token[2..].TrimStart();
        else if (token.StartsWith('='))
            token = token[1..].TrimStart();

        return TryVersion(token, out _) ? token : null;
    }

    private static bool TryVersion(string text, out Version version)
    {
        version = new Version(0, 0, 0);
        var parts = text.Split('.');
        if (parts.Length is < 2 or > 3
            || parts.Any(part => part.Length == 0 || part.Any(c => c is < '0' or > '9'))
            || !Version.TryParse(text, out var parsed))
            return false;
        version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
        return true;
    }

    private static int Compare(string left, string right)
    {
        TryVersion(left, out var first);
        TryVersion(right, out var second);
        return first.CompareTo(second);
    }

    private static string? Higher(string? left, string? right) =>
        left is null ? right : right is null || Compare(left, right) >= 0 ? left : right;

    private static bool IsNestedPath(string? name) =>
        !string.IsNullOrEmpty(name) && name.Length <= 512
        && !name.Contains('\\') && !name.Contains(':') && !name.StartsWith('/')
        && name.Split('/').All(part => part.Length > 0 && part is not "." and not "..")
        && name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);

    private static MemoryStream? ReadBounded(Stream stream, int limit)
    {
        var result = new MemoryStream();
        var buffer = new byte[8192];
        try
        {
            while (true)
            {
                var count = stream.Read(buffer, 0, Math.Min(buffer.Length, limit - (int)result.Length + 1));
                if (count == 0)
                {
                    result.Position = 0;
                    return result;
                }
                if (result.Length + count > limit)
                {
                    result.Dispose();
                    return null;
                }
                result.Write(buffer, 0, count);
            }
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    // Bound the ZIP central directory before ZipArchive materializes its entries.
    // ZIP64 and multi-disk archives are unnecessary for this metadata reader.
    private static bool HasSafeDirectory(Stream stream)
    {
        if (!stream.CanSeek || stream.Length is < 22 or > MaxArchiveBytes)
            return false;
        var length = stream.Length;
        var tail = new byte[(int)Math.Min(length, 65557)];
        stream.Position = length - tail.Length;
        stream.ReadExactly(tail);
        for (var i = tail.Length - 22; i >= 0; i--)
        {
            var span = tail.AsSpan(i);
            if (BinaryPrimitives.ReadUInt32LittleEndian(span) != 0x06054b50
                || BinaryPrimitives.ReadUInt16LittleEndian(span[20..]) != span.Length - 22)
                continue;
            var disk = BinaryPrimitives.ReadUInt16LittleEndian(span[4..]);
            var directoryDisk = BinaryPrimitives.ReadUInt16LittleEndian(span[6..]);
            var diskEntries = BinaryPrimitives.ReadUInt16LittleEndian(span[8..]);
            var entries = BinaryPrimitives.ReadUInt16LittleEndian(span[10..]);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(span[12..]);
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(span[16..]);
            if (disk != 0 || directoryDisk != 0 || diskEntries != entries
                || entries > MaxEntries || size > MaxDirectoryBytes
                || (long)offset + size != length - tail.Length + i)
                return false;

            var directory = new byte[(int)size];
            stream.Position = offset;
            stream.ReadExactly(directory);
            var cursor = 0;
            var actualEntries = 0;
            while (cursor < directory.Length)
            {
                var remaining = directory.AsSpan(cursor);
                if (remaining.Length < 46 || BinaryPrimitives.ReadUInt32LittleEndian(remaining) != 0x02014b50)
                    return false;
                var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(remaining[28..]);
                var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(remaining[30..]);
                var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(remaining[32..]);
                cursor += 46 + nameLength + extraLength + commentLength;
                if (cursor > directory.Length || ++actualEntries > MaxEntries)
                    return false;
            }
            return actualEntries == entries;
        }
        return false;
    }

    private sealed class ReadBudget
    {
        internal int Count;
        internal int Bytes;
        internal bool Incomplete;
    }
}
