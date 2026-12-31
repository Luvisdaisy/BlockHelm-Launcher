/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Diagnostics;
using CmlLib.Core.ProcessBuilder;
using Launcher.Application.Services;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Minecraft;

internal static class MinecraftVerificationArguments
{
    internal static MArgument Create(string worldFolderName)
    {
        if (string.IsNullOrWhiteSpace(worldFolderName)
            || worldFolderName is "." or ".."
            || worldFolderName.IndexOfAny(['/', '\\', '\0']) >= 0)
            throw new ArgumentException("A verification world folder name is required.", nameof(worldFolderName));

        return new MArgument(["--quickPlaySingleplayer", worldFolderName]);
    }
}

public sealed partial class LaunchService
{
    private GameLaunchSession AttachVerificationWorld(GameLaunchSession session, Process process, VerificationWorld world)
    {
        return new GameLaunchSession(
            session.InstanceDirectory,
            session.InstanceName,
            CompleteVerificationWorldAsync(session.ExitTask, process, world, session.InstanceDirectory),
            session.Warnings,
            () =>
            {
                var evidence = session.GetRuntimeEvidence();
                return evidence with { LocalWorldEnteredObserved = evidence.LocalWorldEnteredObserved && world.IsInUse };
            },
            session.RequestClose);
    }

    private async Task<LaunchExitResult> CompleteVerificationWorldAsync(
        Task<LaunchExitResult> exitTask, Process process, VerificationWorld world, string instanceDirectory)
    {
        try
        {
            return await exitTask.ConfigureAwait(false);
        }
        finally
        {
            await ReleaseVerificationWorldAfterExitAsync(world, process, instanceDirectory).ConfigureAwait(false);
        }
    }

    private async Task ReleaseFailedVerificationWorldAsync(VerificationWorld world, Process? process, string instanceDirectory)
    {
        if (process is not null && instanceActivityCoordinator is not null)
        {
            // The outer launch lease can end when LaunchAsync throws. Retain a lease
            // until the process exits and the temporary world has been cleaned up.
            var cleanup = ReleaseVerificationWorldAfterExitAsync(world, process, instanceDirectory);
            KeepInstanceBusyUntilExit(instanceDirectory, cleanup);
            return;
        }

        await ReleaseVerificationWorldAfterExitAsync(world, process, instanceDirectory).ConfigureAwait(false);
    }

    private async Task ReleaseVerificationWorldAfterExitAsync(VerificationWorld world, Process? process, string instanceDirectory)
    {
        try
        {
            if (process is not null)
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // An unconfirmed process exit is never grounds for deleting its world.
            logger.LogError(exception, "Unable to confirm verification process exit; temporary world retained. InstanceDirectory={InstanceDirectory}", instanceDirectory);
            return;
        }

        try
        {
            world.Dispose();
            logger.LogInformation("Temporary verification world removed. InstanceDirectory={InstanceDirectory}", instanceDirectory);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to remove temporary verification world. InstanceDirectory={InstanceDirectory}", instanceDirectory);
        }
    }
}
