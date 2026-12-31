/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Domain.Models;
using Microsoft.Extensions.Logging;

namespace Launcher.Application.Services.Ai;

// Retain only the closed projection below. A report contains absolute paths and
// export credentials and must never become tool content, history or an audit entry.
internal sealed record AgentFailure(
    LaunchFailureKind Kind, LaunchFailureCategory? Category, GameFileRepairFailureReason? FileReason,
    int? RequiredJava, int? CurrentJava, JavaRuntimeSelectionFailureReason? JavaFailure,
    IReadOnlyList<LaunchFailureDetail> Details, string[] Evidence)
{
    internal static AgentFailure From(LaunchFailureReport report, JavaRuntimeSelectionException? java)
    {
        string? Safe(string? text, int max = 96)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 800 || text.Any(char.IsControl) ||
                text.Contains('/') || text.Contains('\\') || text.Contains('@'))
                return null;
            var clean = SensitiveLogText.Redact(text, report.ExportSensitiveValues);
            return AgentPrompt.Limit(clean, max);
        }

        var analysis = report.Analysis;
        var details = analysis?.Details.Take(7).Select(d => new LaunchFailureDetail(d.Kind, Safe(d.ModName),
            Safe(d.ModVersion), Safe(d.DependencyName), Safe(d.RequiredVersion), Safe(d.CurrentVersion),
            DependencyId: Safe(d.DependencyId))).ToArray() ?? [];
        var evidence = analysis?.Evidence.Select(e => Safe(e.Text, 240)).OfType<string>().Take(4).ToArray() ?? [];
        if (evidence.Length == 0 && report.Kind != LaunchFailureKind.StartupFailed &&
            Safe(report.FailureSummary, 240) is { } summary)
            evidence = [summary];
        return new(report.Kind, java is null ? analysis?.Category : LaunchFailureCategory.JavaVersionMismatch,
            analysis?.GameFileFailureReason, java?.RecommendedMajorVersion ?? analysis?.RequiredJavaMajorVersion,
            java?.CurrentMajorVersion ?? analysis?.CurrentJavaMajorVersion, java?.Reason, details, evidence);
    }

    internal object ReadOnlySummary() => new
    {
        category = Category?.ToString(), fileReason = FileReason?.ToString(),
        RequiredJava, CurrentJava, Evidence,
        details = Details.Take(4).Select(d => new { d.ModName, d.DependencyName, d.RequiredVersion, d.CurrentVersion })
    };

    internal string? Repair => Category switch
    {
        LaunchFailureCategory.GameFileIntegrity when FileReason is GameFileRepairFailureReason.Missing
            or GameFileRepairFailureReason.Corrupted => "repair_game_files",
        LaunchFailureCategory.MissingGameFiles => "repair_game_files",
        LaunchFailureCategory.JavaVersionMismatch when RequiredJava > 0 &&
            JavaFailure is JavaRuntimeSelectionFailureReason.AutomaticRuntimeMissing
                or JavaRuntimeSelectionFailureReason.AutomaticRuntimeNotFound => "install_required_java",
        LaunchFailureCategory.ModDependencyMissing when Details.Count <= 6 && Details.Any(d =>
            d is { Kind: LaunchFailureDetailKind.MissingDependency, DependencyName: not null, RequiredVersion: not null })
            => "install_missing_mod",
        _ => null
    };
}

internal sealed record AgentLaunch(Guid ChatId, Guid LaunchId, GameInstance Instance, string Root,
    string State, int? ExitCode = null, AgentFailure? Failure = null, GameLaunchSession? Session = null,
    GameRuntimeEvidence? FinalEvidence = null)
{
    internal GameRuntimeEvidence Evidence => Session?.GetRuntimeEvidence() ?? FinalEvidence ?? new();

    internal string Progress => Evidence switch
    {
        { LocalWorldEnteredObserved: true } => "world_entered",
        { LocalWorldLoadingObserved: true } => "world_loading",
        { WindowVisible: true } => "window_visible",
        _ => "process_only"
    };

    internal object Summary(bool includeEvidence = false) => new
    {
        LaunchId, instanceName = Instance.Name, State, ExitCode, observed = Progress,
        kind = Failure?.Kind.ToString(), category = Failure?.Category?.ToString(),
        fileReason = Failure?.FileReason?.ToString(), Failure?.CurrentJava, Failure?.RequiredJava,
        javaFailure = Failure?.JavaFailure?.ToString(),
        details = Failure?.Details.Take(6).Select(d => new
        {
            kind = d.Kind.ToString(), d.ModName, d.ModVersion, d.DependencyName, d.DependencyId, d.RequiredVersion, d.CurrentVersion
        }),
        evidence = includeEvidence ? Failure?.Evidence : null,
        candidateRepair = State == "failed" ? Failure?.Repair : null
    };
}

public sealed class AgentLaunchTracker(ILogger<AgentLaunchTracker> logger)
{
    private readonly object sync = new();
    private readonly List<AgentLaunch> recent = [];

    public event EventHandler<LaunchFailureReport>? RuntimeFailure;

    internal AgentLaunch Get(Guid chat, string name)
    {
        lock (sync)
            return recent.LastOrDefault(x => x.ChatId == chat && x.Instance.Name == name)
                ?? throw new ToolException("no_launch_in_this_chat");
    }

    internal void EnsureLatest(AgentLaunch launch)
    {
        lock (sync)
            if (recent.LastOrDefault(x => x.Instance.InstanceDirectory == launch.Instance.InstanceDirectory) != launch)
                throw new ToolException("stale_diagnosis");
    }

    internal void MarkRepairAttempted(AgentLaunch launch)
    {
        lock (sync)
        {
            EnsureLatest(launch);
            recent[recent.IndexOf(launch)] = launch with { State = "repair_attempted" };
        }
    }

    internal AgentLaunch Start(Guid chat, GameInstance instance, string root)
    {
        lock (sync)
        {
            if (recent.Any(x => x.Instance.InstanceDirectory == instance.InstanceDirectory && x.State == "running"))
                throw new ToolException("already_running");
            recent.RemoveAll(x => x.ChatId == chat && x.Instance.Name == instance.Name && x.State != "running");
            if (recent.Count >= 64)
            {
                var completed = recent.FindIndex(x => x.State != "running");
                if (completed < 0)
                    throw new ToolException("too_many_launches");
                recent.RemoveAt(completed);
            }
            var launch = new AgentLaunch(chat, Guid.NewGuid(), instance, root, "running");
            recent.Add(launch);
            return launch;
        }
    }

    internal AgentLaunch Complete(AgentLaunch launch, LaunchFailureReport? failure, int? exitCode,
        JavaRuntimeSelectionException? java = null, string? state = null, GameRuntimeEvidence? evidence = null)
    {
        var result = launch with
        {
            State = state ?? (failure is null ? "exited" : "failed"),
            ExitCode = exitCode ?? failure?.ExitCode,
            Session = null, FinalEvidence = evidence ?? launch.Evidence,
            Failure = failure is null ? null : AgentFailure.From(failure, java)
        };
        lock (sync)
        {
            var index = recent.IndexOf(launch);
            if (index >= 0)
                recent[index] = result;
        }
        logger.LogInformation("AI launch settled. Launch={LaunchId} State={State} Category={Category} Exit={Exit}",
            launch.LaunchId, result.State, result.Failure?.Category, result.ExitCode);
        return result;
    }

    internal async Task ObserveAsync(AgentLaunch launch, GameLaunchSession session)
    {
        lock (sync)
        {
            var index = recent.IndexOf(launch);
            if (index < 0)
                throw new ToolException("stale_diagnosis");
            launch = recent[index] = launch with { Session = session };
        }
        try
        {
            var exit = await session.ExitTask.ConfigureAwait(false);
            Complete(launch, exit.FailureReport, exit.ExitCode);
            // Only the shell handles dialogs. Do not consume GameLaunchSession.TryMarkExitHandled.
            if (exit.FailureReport is { } report)
                RuntimeFailure?.Invoke(this, report);
        }
        catch (Exception ex)
        {
            Complete(launch, null, null, state: "observation_failed");
            logger.LogWarning("AI exit observation failed. Launch={LaunchId} Type={Type}", launch.LaunchId, ex.GetType().Name);
        }
    }
}
