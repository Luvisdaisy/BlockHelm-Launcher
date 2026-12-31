/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.App.Resources;
using Launcher.Application.Services;
using Launcher.Application.Services.Ai;

namespace Launcher.App.ViewModels.Ai;

public sealed class RepairReportFormatter : IRepairReportFormatter
{
    public string Format(IReadOnlyList<RepairAttempt> attempts, string outcome)
    {
        var heading = outcome switch
        {
            "ready" or "window_visible" or "world_loading" or "world_entered" or "world_exited" or "clean_exit"
                or "world_verified" or "world_timeout" or "close_failed" or "close_pending" or "verification_unavailable"
                or "timeout" or "early_exit" or "launch_failed" => Describe(outcome),
            "rejected" => Strings.Ai_RepairRejected,
            "limit" => string.Format(Strings.Ai_RepairLimit, attempts.Count),
            _ => Strings.Ai_RepairStopped
        };
        var lines = new List<string> { heading };
        foreach (var attempt in attempts)
        {
            var card = new ToolCardViewModel(attempt.Change, Guid.Empty, null);
            var result = Describe(attempt.Outcome);
            if (attempt.Evidence.Length > 0)
                result += " · " + DescribeProblem(attempt.Evidence);
            lines.Add(string.Format(Strings.Ai_RepairLine, attempt.Change.RepairRound, DescribeProblem(attempt.Problem),
                card.Summary, result));
        }
        if (outcome is not ("rejected" or "ready" or "window_visible" or "world_loading" or "world_entered" or "world_exited" or "clean_exit" or "world_verified"))
            lines.Add(Strings.Ai_RepairAdvice);
        return string.Join(Environment.NewLine + Environment.NewLine, lines);
    }

    private static string DescribeProblem(string problem)
    {
        var parts = problem.Split(' ', 2);
        if (!Enum.TryParse<LaunchFailureCategory>(parts[0], out var category))
            return Describe(problem);
        var title = category switch
        {
            LaunchFailureCategory.JavaVersionMismatch => Strings.Dialog_LaunchAnalysisJavaVersionTitle,
            LaunchFailureCategory.ModDependencyMissing => Strings.Dialog_LaunchAnalysisModDependencyTitle,
            LaunchFailureCategory.ModVersionIncompatible => Strings.Dialog_LaunchAnalysisModVersionTitle,
            LaunchFailureCategory.MissingGameFiles => Strings.Dialog_LaunchAnalysisMissingFilesTitle,
            LaunchFailureCategory.GameFileIntegrity => Strings.Dialog_LaunchAnalysisGameFileIntegrityTitle,
            LaunchFailureCategory.OutOfMemory => Strings.Dialog_LaunchAnalysisOutOfMemoryTitle,
            _ => Strings.Dialog_LaunchAnalysisUnknownTitle
        };
        return parts.Length == 2 ? $"{title} · {parts[1]}" : title;
    }

    private static string Describe(string value) => value switch
    {
        "ready" => Strings.Ai_RepairReady,
        "window_visible" => Strings.Ai_WindowObserved,
        "world_loading" => Strings.Ai_WorldLoading,
        "world_entered" => Strings.Ai_WorldEntered,
        "world_exited" => Strings.Ai_WorldExited,
        "world_verified" => Strings.Ai_WorldVerified,
        "world_timeout" => Strings.Ai_WorldTimeout,
        "close_failed" => Strings.Ai_CloseFailed,
        "close_pending" => Strings.Ai_ClosePending,
        "verification_unavailable" => Strings.Ai_VerificationUnavailable,
        "clean_exit" => Strings.Ai_CleanExit,
        "timeout" => Strings.Ai_RepairTimedOut,
        "early_exit" => Strings.Ai_RepairExited,
        "launch_failed" => Strings.Ai_RepairFailed,
        "change_failed" => Strings.Ai_ChangeFailed,
        "verification_interrupted" => Strings.Ai_VerificationStopped,
        _ => Strings.Ai_RepairStopped
    };
}
