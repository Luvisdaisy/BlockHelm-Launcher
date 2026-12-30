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

using Launcher.Domain.Models;

namespace Launcher.Application.Services;

public interface IJavaRuntimeProvisioningService
{
    Task EnsureForLaunchAsync(
        GameInstance instance,
        LauncherSettings settings,
        IProgress<LauncherProgress>? progress,
        CancellationToken cancellationToken = default);
}

/// <summary>Only provision the Java major confirmed by the official game metadata and the user.</summary>
public interface IVerifiedJavaRuntimeProvisioner
{
    Task<int?> GetMajorAsync(GameInstance instance, LauncherSettings settings, CancellationToken ct);
    Task InstallAsync(GameInstance instance, LauncherSettings settings, int approvedMajor,
        IProgress<LauncherProgress> progress, CancellationToken ct);
}
