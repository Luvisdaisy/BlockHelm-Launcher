/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO;
using System.Security.Cryptography;
using Launcher.Application;
using Launcher.Application.Services;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models;
using Launcher.Infrastructure.Minecraft;

namespace Launcher.Infrastructure.Ai;

public sealed class RepairBoundary : IRepairBoundary
{
    public void Validate(GameInstance instance, LauncherSettings settings)
    {
        var version = string.IsNullOrWhiteSpace(instance.VersionName) ? instance.MinecraftVersion : instance.VersionName;
        var root = instance.InstanceDirectory;
        if (!VersionDirectoryName.IsSafeDirectoryName(version) || !Path.IsPathFullyQualified(root) ||
            !Path.IsPathFullyQualified(settings.MinecraftDirectory) || !Directory.Exists(root) ||
            !string.Equals(Path.GetFullPath(Path.Combine(settings.MinecraftDirectory, "versions", version)),
                Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid repair target.");

        MinecraftPathGuard.EnsureNoReparsePoints(settings.MinecraftDirectory, root, "Repair instance");
        var storage = Path.Combine(root, LauncherApplicationIdentity.StorageDirectoryName);
        var mods = Path.Combine(root, "mods");
        foreach (var path in new[] { mods, Path.Combine(storage, "instance-settings.json"),
                     Path.Combine(storage, "logs"), Path.Combine(root, "logs"), Path.Combine(root, "crash-reports") })
            MinecraftPathGuard.EnsureNoReparsePoints(root, path, "Repair target");
        if (Directory.Exists(mods))
            foreach (var path in Directory.EnumerateFileSystemEntries(mods))
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Linked mod entry.");
    }

    private static string Source(GameInstance instance, LocalMod mod)
    {
        var mods = Path.Combine(instance.InstanceDirectory, "mods");
        if (!VersionDirectoryName.IsSafeDirectoryName(mod.FileName) ||
            !(mod.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
              mod.FileName.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)) ||
            !string.Equals(mod.FullPath, Path.Combine(mods, mod.FileName), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid mod target.");
        return MinecraftPathGuard.EnsureSafeFileDestination(mod.FullPath, instance.InstanceDirectory, "Mod");
    }

    public async Task<string> FingerprintAsync(GameInstance instance, LocalMod mod, CancellationToken ct)
    {
        await using var file = File.OpenRead(Source(instance, mod));
        return Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
    }

    public void Remove(GameInstance instance, LocalMod mod)
    {
        // Quarantine instead of permanently deleting a user's jar. Never overwrite a backup.
        var source = Source(instance, mod);
        var backup = MinecraftPathGuard.EnsureSafeFileDestination(source + ".removed", instance.InstanceDirectory, "Backup");
        File.Move(source, backup, overwrite: false);
    }
}
