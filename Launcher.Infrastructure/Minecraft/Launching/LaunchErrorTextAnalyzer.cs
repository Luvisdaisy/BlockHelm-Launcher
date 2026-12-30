/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Application.Services;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models;

namespace Launcher.Infrastructure.Minecraft;

internal sealed class LaunchErrorTextAnalyzer : ILaunchErrorTextAnalyzer
{
    public LaunchFailureAnalysis? Analyze(string text)
    {
        var context = new LaunchDiagnosticContext("", "", "", "", "", LoaderKind.Vanilla, null, null, null, null, 0, []);
        return LaunchFailureAnalyzer.Analyze(context, "", text, "", []);
    }
}
