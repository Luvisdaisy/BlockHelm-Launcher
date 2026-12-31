/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.ComponentModel;
using System.Diagnostics;
using Launcher.Application.Services;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Minecraft;

// Holds the original launched process. No process-name search or PID lookup is used.
internal sealed class GameProcessControls(Process process, GameRuntimeLogEvidence logEvidence, ILogger? logger = null)
{
    private readonly object sync = new();

    public GameRuntimeEvidence GetEvidence()
    {
        lock (sync)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Refresh();
                    return logEvidence.Snapshot(WindowsGameWindowReadinessProbe.IsVisibleGameWindow(
                        process.MainWindowHandle, process.Id));
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // Window inspection is best effort. The observed log milestones remain valid.
            }

            return logEvidence.Snapshot(false);
        }
    }

    public GameCloseRequestResult RequestClose()
    {
        lock (sync)
        {
            logger?.LogInformation("Requesting normal close of the launched game window.");
            try
            {
                if (process.HasExited)
                    return Finish(GameCloseRequestResult.AlreadyExited);

                process.Refresh();
                if (!WindowsGameWindowReadinessProbe.IsVisibleGameWindow(process.MainWindowHandle, process.Id))
                    return Finish(process.HasExited ? GameCloseRequestResult.AlreadyExited : GameCloseRequestResult.Failed);

                if (process.CloseMainWindow())
                    return Finish(GameCloseRequestResult.Requested);

                return Finish(process.HasExited ? GameCloseRequestResult.AlreadyExited : GameCloseRequestResult.Failed);
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                logger?.LogWarning("Game window close failed. ExceptionType={ExceptionType}", exception.GetType().Name);
                return Finish(GameCloseRequestResult.Failed);
            }
        }
    }

    private GameCloseRequestResult Finish(GameCloseRequestResult result)
    {
        logger?.LogInformation("Game window close request completed. Result={Result}", result);
        return result;
    }
}
