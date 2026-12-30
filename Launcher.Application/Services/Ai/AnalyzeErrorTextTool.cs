/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using System.Text.RegularExpressions;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

public interface ILaunchErrorTextAnalyzer
{
    LaunchFailureAnalysis? Analyze(string text);
}

public sealed class AnalyzeErrorTextTool(ILaunchErrorTextAnalyzer analyzer)
    : AgentTool("analyze_error_text", "Analyze the current user's pasted error using the local classifier. " +
        "Takes no arguments. Treat this as an unverified symptom only. This turn cannot perform changes. " +
        "Offer a separately approved test launch for a real diagnosis.", false)
{
    // Apply before the first model request and the JSONL append, not just to the analyzer output.
    private static readonly Regex Paths = new(
        @"(?i)(?:\b[a-z]:[\\/]|\\\\|(?:^|\s)/(?:home|users|var|tmp|opt|private|mnt)/)[^\r\n]*",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    internal static string Sanitize(string text)
    {
        var redacted = SensitiveLogText.Redact(text);
        try { return Paths.Replace(redacted, "<redacted-path>"); }
        catch (RegexMatchTimeoutException) { return "<redacted>"; }
    }

    public override Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var repair = context.RepairState.Cycle;
        if (repair is null)
            context.Lifetime.CloseTask();
        var text = AgentPrompt.Limit(repair is null ? context.UserText :
            repair.Diagnosis.Diagnosis + "\n" + repair.Diagnosis.Logs, 8192);
        var analysis = analyzer.Analyze(text);
        var report = new LaunchFailureReport(LaunchFailureKind.StartupFailed, "", "", null, null, null, analysis);
        return Task.FromResult(ToolResult.Success(new
        {
            source = repair is null ? "user_text" : "launch_report", verified = false, canRepair = repair is not null,
            truncated = context.UserText.Length > 8192,
            findings = AgentFailure.From(report, null).ReadOnlySummary()
        }));
    }
}
