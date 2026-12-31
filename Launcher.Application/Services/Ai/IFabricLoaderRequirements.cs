/*
 * BlockHelm Launcher
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Domain.Models;

namespace Launcher.Application.Services.Ai;

public interface IFabricLoaderRequirements
{
    Task<string?> GetApiMinimumAsync(string minecraftVersion, string versionId, CancellationToken cancellationToken);
    // Null is unverified, an empty string is verified metadata without a lower bound.
    Task<string?> GetModMinimumAsync(string minecraftVersion, string projectId, string versionId,
        CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    Task<string?> GetModMinimumAsync(string minecraftVersion, string projectId, string versionId,
        FabricModProbeBudget budget, CancellationToken cancellationToken) =>
        GetModMinimumAsync(minecraftVersion, projectId, versionId, cancellationToken);
    string? ReadInstalledMinimum(GameInstance instance, LocalMod mod);
}

public sealed class FabricModProbeBudget(int bytes)
{
    private int remaining = Math.Max(0, bytes);

    public bool TryReserve(int count)
    {
        if (count <= 0)
            return false;
        while (true)
        {
            var available = Volatile.Read(ref remaining);
            if (count > available)
                return false;
            if (Interlocked.CompareExchange(ref remaining, available - count, available) == available)
                return true;
        }
    }
}
