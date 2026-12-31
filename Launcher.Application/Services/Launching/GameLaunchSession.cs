/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, version 3.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 *
 * SPDX-License-Identifier: GPL-3.0-only
 */

namespace Launcher.Application.Services;

public sealed record GameRuntimeEvidence(
    bool WindowVisible = false,
    bool LocalWorldLoadingObserved = false,
    bool LocalWorldEnteredObserved = false);

public enum GameCloseRequestResult
{
    AlreadyExited,
    Requested,
    Failed
}

public sealed class GameLaunchSession
{
    private int exitHandled;
    private readonly Func<GameRuntimeEvidence>? runtimeEvidence;
    private readonly Func<GameCloseRequestResult>? closeRequest;

    public GameLaunchSession(
        string instanceDirectory,
        string instanceName,
        Task<LaunchExitResult> exitTask,
        IReadOnlyList<LaunchWarningKind>? warnings = null,
        Func<GameRuntimeEvidence>? runtimeEvidence = null,
        Func<GameCloseRequestResult>? closeRequest = null)
    {
        InstanceDirectory = instanceDirectory;
        InstanceName = instanceName;
        ExitTask = exitTask;
        Warnings = warnings ?? [];
        this.runtimeEvidence = runtimeEvidence;
        this.closeRequest = closeRequest;
    }

    public string InstanceDirectory { get; }

    public string InstanceName { get; }

    public Task<LaunchExitResult> ExitTask { get; }

    public IReadOnlyList<LaunchWarningKind> Warnings { get; }

    public GameRuntimeEvidence GetRuntimeEvidence() => runtimeEvidence?.Invoke() ?? new();

    public GameCloseRequestResult RequestClose() => closeRequest?.Invoke() ??
        (ExitTask.IsCompletedSuccessfully ? GameCloseRequestResult.AlreadyExited : GameCloseRequestResult.Failed);

    public GameLaunchSession WithExitTask(Task<LaunchExitResult> exitTask, IReadOnlyList<LaunchWarningKind>? warnings = null) =>
        new(InstanceDirectory, InstanceName, exitTask, warnings ?? Warnings, runtimeEvidence, closeRequest);

    public bool TryMarkExitHandled()
    {
        return Interlocked.Exchange(ref exitHandled, 1) == 0;
    }
}
