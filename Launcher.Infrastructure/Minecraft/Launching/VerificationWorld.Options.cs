/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 *
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Launcher.Infrastructure.Minecraft;

internal sealed partial class VerificationWorld
{
    // Temporarily suppress the accessibility onboarding screen for verification.
    private sealed class VerificationOptions(
        string path, byte[]? createdContent, byte[]? originalContent = null, byte[]? preparedContent = null)
    {
        private const string Key = "onboardAccessibility:";
        private static readonly UTF8Encoding Utf8 = new(false, true);

        internal static VerificationOptions? Prepare(string directory, int dataVersion)
        {
            var path = Path.Combine(directory, "options.txt");
            EnsureSafePath(path);
            var initial = Utf8.GetBytes($"version:{dataVersion}{Environment.NewLine}{Key}false{Environment.NewLine}");
            FileStream? newFile = null;
            try
            {
                newFile = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (IOException) when (File.Exists(path))
            {
                // The file already exists. Preserve its other settings.
            }

            if (newFile is not null)
            {
                try
                {
                    using (newFile)
                    {
                        newFile.Write(initial);
                        newFile.Flush(flushToDisk: true);
                    }
                    return new VerificationOptions(path, initial);
                }
                catch
                {
                    // A failed write may leave a partial file. Remove it only
                    // while its contents still match the bytes we attempted to write.
                    EnsureSafePath(path);
                    using var partial = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    var bytes = Read(partial);
                    if (bytes.Length <= initial.Length && initial.AsSpan(0, bytes.Length).SequenceEqual(bytes))
                        File.Delete(path);
                    throw;
                }
            }

            EnsureSafePath(path);
            using var existing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var content = Read(existing);
            var updated = SetOnboarding(content, false, out var changed);
            if (!changed)
                return null;
            Replace(path, content, updated);
            return new VerificationOptions(path, null, content, updated);
        }

        internal void Restore()
        {
            EnsureSafePath(path);
            if (!File.Exists(path))
                return;

            using var existing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var content = Read(existing);
            if (createdContent is not null && content.AsSpan().SequenceEqual(createdContent))
            {
                EnsureSafePath(path);
                File.Delete(path);
                return;
            }
            if (originalContent is not null && preparedContent is not null
                && content.AsSpan().SequenceEqual(preparedContent))
            {
                Replace(path, content, originalContent);
                return;
            }

            // Preserve settings written by Minecraft or the user during the launch.
            var updated = SetOnboarding(content, true, out var changed);
            if (changed)
                Replace(path, content, updated);
        }

        private static byte[] Read(FileStream stream)
        {
            if (stream.Length > 2 * 1024 * 1024)
                throw new InvalidDataException("The Minecraft options file is too large.");
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            return bytes;
        }

        private static byte[] SetOnboarding(byte[] content, bool enabled, out bool changed)
        {
            var bom = content.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf });
            var text = Utf8.GetString(content, bom ? 3 : 0, content.Length - (bom ? 3 : 0));
            if (text.Contains('\0'))
                throw new InvalidDataException("The Minecraft options file is malformed.");

            var matches = Regex.Matches(text, @"(?m)^onboardAccessibility:(?<value>[^\r\n]*)(?=\r?$)");
            if (matches.Count > 1 || matches.Count == 1 && matches[0].Groups["value"].Value is not ("true" or "false"))
                throw new InvalidDataException("The Minecraft onboarding setting is malformed.");
            foreach (var line in text.Split('\n'))
            {
                if (line.StartsWith("onboardAccessibility", StringComparison.Ordinal)
                    && !line.StartsWith(Key, StringComparison.Ordinal))
                    throw new InvalidDataException("The Minecraft onboarding setting is malformed.");
            }

            var value = enabled ? "true" : "false";
            if (matches.Count == 1)
            {
                var group = matches[0].Groups["value"];
                changed = group.Value != value;
                if (!changed)
                    return content;
                text = text.Remove(group.Index, group.Length).Insert(group.Index, value);
            }
            else
            {
                changed = true;
                var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                if (text.Length > 0 && !text.EndsWith('\n'))
                    text += newline;
                text += Key + value + newline;
            }

            var bytes = Utf8.GetBytes(text);
            return bom ? [0xef, 0xbb, 0xbf, .. bytes] : bytes;
        }

        private static void Replace(string path, byte[] original, byte[] updated)
        {
            var temporary = path + ".blockhelm-" + Guid.NewGuid().ToString("N") + ".tmp";
            var created = false;
            try
            {
                EnsureSafePath(temporary);
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    stream.Write(updated);
                    stream.Flush(flushToDisk: true);
                }
                EnsureSafePath(path);
                // The caller holds the file open without write sharing. Check for a
                // concurrent replacement before the atomic rename.
                if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(original))
                    throw new IOException("The Minecraft options file changed concurrently.");
                File.Replace(temporary, path, destinationBackupFileName: null);
                created = false;
            }
            finally
            {
                if (created)
                {
                    EnsureSafePath(temporary);
                    File.Delete(temporary);
                }
            }
        }
    }

}
