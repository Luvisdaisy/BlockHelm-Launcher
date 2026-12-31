/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

internal sealed record InstanceInspection(GameInstance Instance, string Fingerprint,
    Dictionary<string, JavaRuntimeInfo> Runtimes, object Summary, int RecommendedMb)
{
    internal static string Digest(GameInstance instance, LauncherSettings prefs) => PreparedBuild.Digest(new
    {
        instance, prefs.MinecraftDirectory, prefs.DefaultMemorySettingsMode, prefs.DefaultMemoryMb,
        prefs.JavaSelectionMode, prefs.SelectedJavaExecutablePath, prefs.DefaultPreLaunchCommand,
        prefs.DefaultPostExitCommand, prefs.DefaultWaitForPreLaunchCommand, prefs.DefaultGameArguments,
        prefs.DefaultJvmArguments, prefs.DefaultAutoRepairMissingFiles, prefs.DefaultCheckFilesBeforeLaunch,
        prefs.DefaultAfterLaunchLauncherAction, prefs.DefaultLaunchFullScreen, prefs.DefaultAutoJoinServerAddress
    });

    internal async Task<(GameInstance Instance, LauncherSettings Settings)> CheckAsync(AgentLaunchScope scope,
        CancellationToken ct)
    {
        var current = await scope.CurrentAsync(Instance, ct);
        if (Fingerprint != Digest(current.Instance, current.Settings))
            throw new ToolException("instance_changed");
        return current;
    }

    internal static int Maximum(SystemMemorySnapshot snapshot) =>
        MemoryAllocationCalculator.CalculateAutomaticSafetyMaximumMb(
            MemoryAllocationCalculator.BytesToMegabytes(snapshot.TotalMemoryBytes),
            MemoryAllocationCalculator.BytesToMegabytes(snapshot.AvailableMemoryBytes));

    internal static string Label(JavaRuntimeInfo java)
    {
        var version = java.Version is { Length: > 0 and < 48 } value &&
            value.All(c => char.IsAsciiDigit(c) || c is '.' or '-' or '+' or '_') ? value : java.MajorVersion.ToString();
        return java.Architecture is "x86" or "x64" or "arm64" ? $"{version} ({java.Architecture})" : version!;
    }
}

public sealed class InspectInstanceTool(AgentLaunchScope scope, ISystemMemoryService memory, IModService mods,
    IJavaRuntimeDiscoveryService discovery, IJavaRuntimeSelectionService selection)
    : AgentTool("inspect_instance", "Inspect effective settings and safe memory limits, enabled mod count and " +
        "compatible installed Java runtimes before suggesting changes. Use only returned runtime IDs.",
        false, Text("instanceName"))
{
    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var expected = await scope.TargetAsync(context, Field(args, "instanceName"), cancellationToken);
        var (instance, prefs) = await scope.CurrentAsync(expected, cancellationToken);
        var info = AgentInstanceContext.Create(instance, prefs);
        var installed = await mods.GetModsAsync(instance, cancellationToken);
        var enabled = installed.Count(m => m.IsEnabled);
        var snapshot = memory.GetSnapshot();
        var candidates = new Dictionary<string, JavaRuntimeInfo>(StringComparer.Ordinal);
        var runtimes = await discovery.DiscoverAsync(prefs.MinecraftDirectory, cancellationToken);
        foreach (var runtime in runtimes.Where(r => r.MajorVersion > 0 && !string.IsNullOrWhiteSpace(r.ExecutablePath))
                     .DistinctBy(r => r.ExecutablePath, StringComparer.OrdinalIgnoreCase).Take(24))
        {
            if (await selection.PreviewAutomaticSelectionAsync(instance, prefs, [runtime], cancellationToken) is not null)
                candidates.Add($"j{candidates.Count + 1}", runtime);
        }

        var summary = new
        {
            info.InstanceName, info.Minecraft, loader = info.Loader.ToString(), info.LoaderVersion,
            memoryMode = info.MemoryMode.ToString(), configuredMb = info.MemoryMb, enabledMods = enabled,
            recommendedMb = MemoryAllocationCalculator.CalculateAutomaticMemoryMb(snapshot, instance.Loader, enabled),
            maximumMb = InstanceInspection.Maximum(snapshot), javaMode = info.JavaMode.ToString(),
            runtimes = candidates.Select(pair => new { runtimeId = pair.Key, java = InstanceInspection.Label(pair.Value) })
        };
        context.Inspection = new(instance, InstanceInspection.Digest(instance, prefs), candidates, summary, summary.recommendedMb);
        context.Instances = [instance];
        return ToolResult.Success(summary);
    }
}

public abstract class InstanceSettingTool(string name, string description, AgentLaunchScope scope,
    IGameInstanceService instances, InstanceActivityCoordinator activity, params ToolField[] fields)
    : AgentTool(name, description, true, fields)
{
    private protected abstract Task<(ToolPreview Preview, Func<Action> Apply)> PlanAsync(
        GameInstance instance, LauncherSettings prefs, JsonElement args, InstanceInspection inspected, CancellationToken ct);

    private async Task<(GameInstance Instance, LauncherSettings Settings, ToolPreview Preview, Func<Action> Apply)> PrepareChangeAsync(
        JsonElement args, AgentToolContext context, CancellationToken ct)
    {
        var inspected = context.Inspection ?? throw new ToolException("inspect_instance_first");
        var (instance, prefs) = await inspected.CheckAsync(scope, ct);
        var change = await PlanAsync(instance, prefs, args, inspected, ct);
        return (instance, prefs, change.Preview, change.Apply);
    }

    public override async Task<ToolPreview?> PrepareAsync(JsonElement args, AgentToolContext context, CancellationToken ct) =>
        (await PrepareChangeAsync(args, context, ct)).Preview;

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var approved = context.ConsumeApproval(this);
        using var lease = activity.EnterCleanup(context.Inspection!.Instance.InstanceDirectory);
        var (instance, prefs, preview, apply) = await PrepareChangeAsync(args, context, cancellationToken);
        if (preview != approved)
            throw new ToolException("instance_changed");
        cancellationToken.ThrowIfCancellationRequested();
        context.Lifetime.CloseTask();
        var updatedAt = instance.UpdatedAt;
        var restore = apply();
        try
        {
            // Repository checks its observed settings digest and publishes atomically.
            await instances.SaveInstanceAsync(instance, cancellationToken);
        }
        catch
        {
            restore();
            instance.UpdatedAt = updatedAt;
            throw;
        }
        if (context.Tasks.Continuing)
            context.SavedTarget = AgentInstanceContext.Create(instance, prefs);
        return ToolResult.Success(new { instance.Name, setting = Name, saved = preview.Version }, new(instance.Name, []));
    }
}

public sealed class SetInstanceMemoryTool(AgentLaunchScope scope, IGameInstanceService instances,
    InstanceActivityCoordinator activity, ISystemMemoryService memory)
    : InstanceSettingTool("set_instance_memory", "Request one instance-only memory setting. Pass mode auto or " +
        "manual with memoryMb between 1024 and maximumMb. Never change commands, JVM arguments or global settings.",
        scope, instances, activity, Text("mode", values: ["auto", "manual"]), Integer("memoryMb", 1024, 32768))
{
    private protected override Task<(ToolPreview Preview, Func<Action> Apply)> PlanAsync(GameInstance instance,
        LauncherSettings prefs, JsonElement args, InstanceInspection inspected, CancellationToken ct)
    {
        var manual = Field(args, "mode") == "manual";
        if (manual != args.TryGetProperty("memoryMb", out var requested))
            throw new ToolException("invalid_arguments");
        var amount = manual ? requested.GetInt32() : instance.MemoryMb;
        if (manual && amount > InstanceInspection.Maximum(memory.GetSnapshot()))
            throw new ToolException("unsafe_memory_limit");

        var original = (instance.LaunchSettingsMode, instance.MemorySettingsMode, instance.MemoryMb);
        var global = instance.LaunchSettingsMode == LaunchSettingsMode.UseGlobal;
        // Switching the shared launch mode must not activate different, dormant commands or arguments.
        if (global && (instance.PreLaunchCommand != prefs.DefaultPreLaunchCommand ||
            instance.PostExitCommand != prefs.DefaultPostExitCommand || instance.WaitForPreLaunchCommand != prefs.DefaultWaitForPreLaunchCommand ||
            instance.GameArguments != prefs.DefaultGameArguments || instance.JvmArguments != prefs.DefaultJvmArguments ||
            instance.CheckFilesBeforeLaunch != prefs.DefaultCheckFilesBeforeLaunch ||
            instance.AutoRepairMissingFiles != prefs.DefaultAutoRepairMissingFiles ||
            instance.AfterLaunchLauncherAction != prefs.DefaultAfterLaunchLauncherAction ||
            instance.LaunchFullScreen != prefs.DefaultLaunchFullScreen || instance.AutoJoinServerAddress != prefs.DefaultAutoJoinServerAddress))
            throw new ToolException("confirm_instance_launch_settings_first");

        var info = AgentInstanceContext.Create(instance, prefs);
        var preview = new ToolPreview(instance.Name, Version: manual ? amount.ToString() : "Auto",
            PreviousValue: info.MemoryMode == MemorySettingsMode.Auto ? "Auto" : info.MemoryMb.ToString(),
            SwitchesLaunchMode: global);
        Action Apply()
        {
            instance.LaunchSettingsMode = LaunchSettingsMode.PerInstance;
            instance.MemorySettingsMode = manual ? MemorySettingsMode.Manual : MemorySettingsMode.Auto;
            instance.MemoryMb = amount;
            return () => (instance.LaunchSettingsMode, instance.MemorySettingsMode, instance.MemoryMb) = original;
        }
        return Task.FromResult((preview, (Func<Action>)Apply));
    }
}

public sealed class SetInstanceJavaTool(AgentLaunchScope scope, IGameInstanceService instances,
    InstanceActivityCoordinator activity, IJavaRuntimeDiscoveryService discovery, IJavaRuntimeSelectionService selection)
    : InstanceSettingTool("set_instance_java", "Request one instance-only Java selection. Use auto or a compatible " +
        "runtimeId returned by inspect_instance. Cannot install Java or accept paths.", scope, instances, activity, Text("runtimeId"))
{
    private protected override async Task<(ToolPreview Preview, Func<Action> Apply)> PlanAsync(GameInstance instance,
        LauncherSettings prefs, JsonElement args, InstanceInspection inspected, CancellationToken ct)
    {
        var id = Field(args, "runtimeId");
        var runtime = id == "auto" ? null : inspected.Runtimes.GetValueOrDefault(id)
            ?? throw new ToolException("unknown_runtime");
        var available = await discovery.DiscoverAsync(prefs.MinecraftDirectory, ct);
        if (runtime is not null && !available.Contains(runtime) ||
            await selection.PreviewAutomaticSelectionAsync(instance, prefs, runtime is null ? available : [runtime], ct) is null)
            throw new ToolException("java_requirement_unverified");

        var original = (instance.JavaSettingsMode, instance.JavaSelectionMode, instance.SelectedJavaExecutablePath);
        var info = AgentInstanceContext.Create(instance, prefs);
        var preview = new ToolPreview(instance.Name, Version: runtime is null ? "Auto" : InstanceInspection.Label(runtime),
            PreviousValue: info.JavaMode.ToString());
        Action Apply()
        {
            instance.JavaSettingsMode = LaunchSettingsMode.PerInstance;
            instance.JavaSelectionMode = runtime is null ? JavaSelectionMode.Auto : JavaSelectionMode.Manual;
            instance.SelectedJavaExecutablePath = runtime?.ExecutablePath;
            return () => (instance.JavaSettingsMode, instance.JavaSelectionMode, instance.SelectedJavaExecutablePath) = original;
        }
        return (preview, Apply);
    }
}
