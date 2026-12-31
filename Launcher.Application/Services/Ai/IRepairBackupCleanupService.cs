/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Domain.Models;

namespace Launcher.Application.Services.Ai;

public sealed record RepairBackupCandidate(Guid Id, string FileName, long SizeBytes);

public interface IRepairBackupCleanupService
{
    Task<IReadOnlyList<RepairBackupCandidate>> PrepareAsync(Guid sessionId, GameInstance instance,
        LauncherSettings settings, CancellationToken ct);

    Task RecycleAsync(Guid sessionId, GameInstance instance, LauncherSettings settings, Guid candidateId,
        CancellationToken ct);
}
