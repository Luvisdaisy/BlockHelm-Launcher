/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.App.Models;
using Launcher.Application.Services;
using Launcher.Application.Services.Ai;

namespace Launcher.App.Services;

internal static class AgentPageEnvironment
{
    internal static AgentEnvironment Capture(string page, string? selectedInstanceName)
    {
        var name = selectedInstanceName?.Trim();
        // Instance names are user-controlled. Omit paths and control characters.
        if (page is not (NavigationCatalog.HomePage or NavigationCatalog.GameSettingsPage)
            || string.IsNullOrWhiteSpace(name) || name.Length > 120
            || name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':')
            || SensitiveLogText.Redact(name) != name)
            name = null;

        return new(page, name);
    }
}
