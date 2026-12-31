/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.App.Resources;
using Launcher.Application.Services.Ai;

namespace Launcher.App.ViewModels.Ai;

public sealed class RepairReportFormatter : IRepairReportFormatter
{
    public string Format(IReadOnlyList<RepairAttempt> attempts, string outcome)
    {
        if (outcome == "rejected")
            return Strings.Ai_RepairRejected;
        var heading = outcome switch
        {
            "ready" or "window_visible" or "world_loading" or "world_entered" or "world_exited" or "clean_exit" => Describe(outcome),
            "limit" => string.Format(Strings.Ai_RepairLimit, attempts.Count),
            _ => Strings.Ai_RepairStopped
        };
        var lines = new List<string> { heading };
        foreach (var attempt in attempts)
        {
            var card = new ToolCardViewModel(attempt.Change, Guid.Empty, null);
            var result = Describe(attempt.Outcome);
            if (attempt.Evidence.Length > 0)
                result += " · " + attempt.Evidence;
            lines.Add(string.Format(Strings.Ai_RepairLine, attempt.Change.RepairRound, Describe(attempt.Problem),
                card.Summary, result));
        }
        if (outcome is not ("ready" or "window_visible" or "world_loading" or "world_entered" or "world_exited" or "clean_exit"))
            lines.Add(Strings.Ai_RepairAdvice);
        return string.Join(Environment.NewLine + Environment.NewLine, lines);
    }

    private static string Describe(string value) => value switch
    {
        "ready" => Strings.Ai_RepairReady,
        "window_visible" => Strings.Ai_WindowObserved,
        "world_loading" => Strings.Ai_WorldLoading,
        "world_entered" => Strings.Ai_WorldEntered,
        "world_exited" => Strings.Ai_WorldExited,
        "clean_exit" => Strings.Ai_CleanExit,
        "timeout" => Strings.Ai_RepairTimedOut,
        "early_exit" => Strings.Ai_RepairExited,
        "launch_failed" => Strings.Ai_RepairFailed,
        "change_failed" => Strings.Ai_ChangeFailed,
        "verification_interrupted" => Strings.Ai_VerificationStopped,
        _ => value
    };
}
