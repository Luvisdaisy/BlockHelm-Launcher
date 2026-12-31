/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

internal sealed record RepairPlan(ToolPreview Preview, string Fingerprint, string? VersionId = null,
    IReadOnlyList<GameFileRepairFailure>? Failures = null, ResourceProjectVersion? Mod = null, string? ModId = null,
    LocalMod? Enable = null);

// No model-supplied paths, projects, download URLs or Java versions. Every operation
// is derived from the current launch and checked again under a lease after approval.
public abstract class AgentRepairTool(string name, string description, AgentLaunchScope scope,
    AgentLaunchTracker tracker, InstanceActivityCoordinator activity) : AgentTool(name, description, true)
{
    private protected abstract Task<RepairPlan> ResolveAsync(GameInstance instance, LauncherSettings prefs,
        AgentFailure failure, CancellationToken ct);

    private protected abstract Task<ToolResult> ApplyAsync(GameInstance instance, LauncherSettings prefs,
        RepairPlan plan, IProgress<LauncherProgress> progress, CancellationToken ct);

    private async Task<(GameInstance Instance, LauncherSettings Settings, RepairPlan Plan)> ResolveAsync(
        AgentToolContext context, CancellationToken ct)
    {
        if (context.RepairState.Cycle is { } cycle)
        {
            if (this is not InstallMissingModTool || cycle.Diagnosis.Failure is not { } diagnosis ||
                diagnosis.Repair != Name)
                throw new ToolException("no_matching_failure");
            var target = await scope.TargetAsync(context, cycle.Diagnosis.InstanceName, ct);
            var current = await scope.CurrentAsync(target, ct);
            return (current.Instance, current.Settings,
                await ResolveAsync(current.Instance, current.Settings, diagnosis, ct));
        }
        if (context.LaunchState.Launch is not { State: "failed", Failure: { } failure } launch ||
            launch.ChatId != context.ChatId || failure.Repair != Name)
            throw new ToolException("no_matching_failure");
        tracker.EnsureLatest(launch);
        var (instance, prefs) = await scope.CurrentAsync(launch.Instance, ct);
        if (prefs.MinecraftDirectory != launch.Root)
            throw new ToolException("instance_changed");
        var plan = await ResolveAsync(instance, prefs, failure, ct);
        return (instance, prefs, plan);
    }

    public override async Task<ToolPreview?> PrepareAsync(JsonElement args, AgentToolContext context, CancellationToken ct)
    {
        context.RepairState.Plan = null;
        var (_, _, plan) = await ResolveAsync(context, ct);
        context.RepairState.Plan = plan;
        return plan.Preview;
    }

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var preview = context.ConsumeApproval(this);
        var target = context.RepairState.Cycle is null ? context.LaunchState.Launch!.Instance : context.Instances!.Single();
        using var lease = activity.EnterCleanup(target.InstanceDirectory);
        var (instance, prefs, plan) = await ResolveAsync(context, cancellationToken);
        if (context.RepairState.Plan?.Fingerprint != plan.Fingerprint || context.RepairState.Plan.VersionId != plan.VersionId ||
            context.RepairState.Plan.ModId != plan.ModId || preview != plan.Preview)
            throw new ToolException("repair_plan_changed");
        cancellationToken.ThrowIfCancellationRequested();
        if (context.RepairState.Cycle is null)
        {
            tracker.MarkRepairAttempted(context.LaunchState.Launch!);
            context.Lifetime.CloseTask();
        }
        return await ApplyAsync(instance, prefs, plan,
            new InlineProgress<LauncherProgress>(p => progress.Report(new(ToolStage.Installing, p.Percent))),
            cancellationToken);
    }
}

public sealed class RepairGameFilesTool(AgentLaunchScope scope, AgentLaunchTracker tracker,
    InstanceActivityCoordinator activity, IGameFileIntegrityService files)
    : AgentRepairTool("repair_game_files", "Verify and request repair of missing or damaged managed game files only. " +
        "Revalidates after repair. Does not launch the game.", scope, tracker, activity)
{
    private static GameFileIntegrityRequest Request(GameInstance instance, LauncherSettings prefs) =>
        new(prefs.MinecraftDirectory, string.IsNullOrWhiteSpace(instance.VersionName) ? instance.MinecraftVersion : instance.VersionName,
            instance.InstanceDirectory, prefs.DownloadSourcePreference, prefs.DownloadSpeedLimitMbPerSecond)
        {
            LoaderIdentity = new(instance.Loader, instance.MinecraftVersion, instance.LoaderVersion)
        };

    private protected override async Task<RepairPlan> ResolveAsync(GameInstance instance, LauncherSettings prefs,
        AgentFailure failure, CancellationToken ct)
    {
        var report = await files.ValidateAndRepairAsync(Request(instance, prefs), new(false), cancellationToken: ct);
        if (report.LaunchAllowed || report.FailedCount == 0 || report.FailedCount != report.Failures.Count ||
            report.RepairableCount != report.FailedCount ||
            report.Failures.Any(f => f.Reason is not (GameFileRepairFailureReason.Missing or GameFileRepairFailureReason.Corrupted)))
            throw new ToolException("no_verified_file_repair");
        return new(new(instance.Name, instance.MinecraftVersion, instance.LoaderVersion,
            Version: report.FailedCount.ToString(), LoaderKind: instance.Loader), PreparedBuild.Digest(report.Failures),
            Failures: report.Failures);
    }

    private protected override async Task<ToolResult> ApplyAsync(GameInstance instance, LauncherSettings prefs,
        RepairPlan plan, IProgress<LauncherProgress> progress, CancellationToken ct)
    {
        var result = await files.ValidateAndRepairAsync(Request(instance, prefs),
            new(true) { ExpectedFailures = plan.Failures }, progress, ct);
        return result.LaunchAllowed
            ? ToolResult.Success(new { result.RepairedCount, filesVerified = true }, new(instance.Name, []))
            : ToolResult.FailureWithDetails("repair_incomplete", new { result.RepairedCount, result.FailedCount });
    }
}

public sealed class InstallRequiredJavaTool(AgentLaunchScope scope, AgentLaunchTracker tracker,
    InstanceActivityCoordinator activity, IVerifiedJavaRuntimeProvisioner java, IJavaRuntimeSelectionService selection)
    : AgentRepairTool("install_required_java", "Request installation of the official Java runtime only if the " +
        "game metadata confirms the missing major. Manual Java settings are never changed.", scope, tracker, activity)
{
    private protected override async Task<RepairPlan> ResolveAsync(GameInstance instance, LauncherSettings prefs,
        AgentFailure failure, CancellationToken ct)
    {
        var mode = instance.JavaSettingsMode == LaunchSettingsMode.UseGlobal ? prefs.JavaSelectionMode : instance.JavaSelectionMode;
        if (mode != JavaSelectionMode.Auto || failure.RequiredJava is not int major ||
            await java.GetMajorAsync(instance, prefs, ct) != major)
            throw new ToolException("java_requirement_unverified");
        return new(new(instance.Name, instance.MinecraftVersion, instance.LoaderVersion,
            Version: major.ToString(), LoaderKind: instance.Loader), major.ToString());
    }

    private protected override async Task<ToolResult> ApplyAsync(GameInstance instance, LauncherSettings prefs,
        RepairPlan plan, IProgress<LauncherProgress> progress, CancellationToken ct)
    {
        var major = int.Parse(plan.Fingerprint);
        await java.InstallAsync(instance, prefs, major, progress, ct);
        var runtime = await selection.SelectForLaunchAsync(instance, prefs, cancellationToken: ct);
        return runtime.MajorVersion == major
            ? ToolResult.Success(new { verifiedJavaMajor = major }, new(instance.Name, [$"Java {major}"]))
            : ToolResult.Failure("java_install_unverified");
    }
}
