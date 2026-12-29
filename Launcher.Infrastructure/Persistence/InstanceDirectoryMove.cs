/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO;
using System.Runtime.InteropServices;
using Launcher.Application.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Launcher.Infrastructure.Persistence;

internal static class InstanceDirectoryMove
{
    private const int MaxAttempts = 16;

    internal static async Task MoveAsync(string source, string destination, Action validateSource,
        Action<string, string> move, ILogger logger, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            validateSource();
            try
            {
                move(source, destination);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                && !Directory.Exists(destination) && !File.Exists(destination))
            {
                var code = (uint)exception.HResult >> 16 == 0x8007 ? exception.HResult & 0xffff : (int?)null;
                var retry = attempt < MaxAttempts && code is 5 or 32 or 33 && Directory.Exists(source);
                logger.LogWarning(exception,
                    "Instance directory move failed. Source={Source} Destination={Destination} NativeErrorCode={Code} Attempt={Attempt} MaxAttempts={MaxAttempts} Retry={Retry}",
                    SensitiveLogText.Redact(source), SensitiveLogText.Redact(destination), code, attempt, MaxAttempts, retry);
                if (code is 5 or 32 or 33 && (attempt == 5 || !retry))
                    LogBlockedPath(source, logger);
                if (!retry)
                    throw;
                await Task.Delay(Math.Min(150 * attempt, 1000), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // Request DELETE access without setting delete-on-close or changing any file.
    // A sharing violation identifies a candidate, not necessarily the cause of the move failure.
    private const uint DeleteAccess = 0x10000;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        IntPtr security, FileMode disposition, uint flags, IntPtr template);

    private static void LogBlockedPath(string source, ILogger logger)
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
                return;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true, MaxRecursionDepth = 4, AttributesToSkip = FileAttributes.ReparsePoint
            };
            // Dispose enumeration handles before probing so we don't report our own directory reader.
            var paths = Directory.EnumerateFileSystemEntries(source, "*", options).Take(512).ToArray();
            foreach (var path in paths.Append(source))
            {
                using var handle = CreateFile(path, DeleteAccess, FileShare.Delete,
                    IntPtr.Zero, FileMode.Open, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
                if (!handle.IsInvalid)
                    continue;
                var code = Marshal.GetLastPInvokeError();
                if (code is not (5 or 32 or 33))
                    continue;
                logger.LogWarning("Potential directory move blocker. Path={Path} NativeErrorCode={Code}",
                    SensitiveLogText.Redact(path), code);
                return;
            }
            logger.LogDebug("No blocked path found in the bounded directory move check. Source={Source}",
                SensitiveLogText.Redact(source));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            logger.LogDebug("Deletion access check unavailable. Details={Details}", SafeExceptionLog.Format(ex, false));
        }
    }
}
