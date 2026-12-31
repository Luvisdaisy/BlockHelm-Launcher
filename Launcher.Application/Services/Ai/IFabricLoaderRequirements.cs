/*
 * BlockHelm Launcher
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Domain.Models;

namespace Launcher.Application.Services.Ai;

public interface IFabricLoaderRequirements
{
    Task<string?> GetApiMinimumAsync(string minecraftVersion, string versionId, CancellationToken cancellationToken);
    string? ReadInstalledMinimum(GameInstance instance, LocalMod mod);
}
