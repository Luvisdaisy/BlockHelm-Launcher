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

public sealed class VerificationWorldUnavailableException(Exception? inner = null)
    : Exception("Cannot prepare an isolated verification world.", inner);

public sealed record LaunchRequestOptions(bool IgnoreJavaVersionRequirement = false)
{
    // Interactive launches retain launcher preferences. AI launches always pass an
    // explicit subset and never implicitly provision a missing Java runtime.
    public bool RepairVerification { get; init; }
    public bool VerifyWorld { get; init; }
    public LaunchExtras? ApprovedExtras { get; init; }

    public static LaunchRequestOptions Default { get; } = new();
}
