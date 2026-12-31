/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Application.Accounts;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

internal sealed record LaunchIntent(GameInstance Instance, string Fingerprint, LaunchExtras Configured,
    LaunchExtras Approved = LaunchExtras.None)
{
    internal object Summary => new
    {
        instanceName = Instance.Name, configured = Configured.ToString(), approved = Approved.ToString()
    };
}

public sealed class AgentLaunchScope(IGameInstanceService instances, ISettingsService settings, IAccountStore accounts)
{
    internal async Task<GameInstance> TargetAsync(AgentToolContext context, string name, CancellationToken ct)
    {
        if (context.LinkedInstance is { } linked)
        {
            var prefs = await settings.LoadAsync(ct);
            var matches = (await instances.GetStoredInstancesAsync(prefs, ct))
                .Where(i => i.Name == name && linked.Matches(i, prefs)).Take(2).ToArray();
            if (matches.Length != 1)
                throw new ToolException("instance_changed");
            context.Instances = matches;
        }
        return context.Instances?.SingleOrDefault(i => i.Name == name) ?? throw new ToolException("unknown_instance");
    }

    internal async Task<(GameInstance Instance, LauncherSettings Settings)> CurrentAsync(GameInstance expected,
        CancellationToken ct)
    {
        var prefs = await settings.LoadAsync(ct);
        var list = await instances.GetStoredInstancesAsync(prefs, ct);
        var matches = list.Where(i => i.Name == expected.Name).Take(2).ToArray();
        if (matches.Length != 1 || matches[0].InstanceDirectory != expected.InstanceDirectory ||
            matches[0].MinecraftVersion != expected.MinecraftVersion || matches[0].VersionName != expected.VersionName ||
            matches[0].Loader != expected.Loader || matches[0].LoaderVersion != expected.LoaderVersion ||
            !instances.CanReuseSettingsSnapshot(expected, matches[0]))
            throw new ToolException("instance_changed");
        return (matches[0], prefs);
    }

    internal async Task<(LaunchIntent Intent, LauncherSettings Settings, LauncherAccount Account)> ResolveAsync(
        GameInstance expected, CancellationToken ct)
    {
        var (instance, prefs) = await CurrentAsync(expected, ct);
        var snapshot = await accounts.LoadCachedAsync(ct);
        var account = snapshot.Accounts.SingleOrDefault(a => a.Id == snapshot.SelectedAccountId)
            ?? throw new ToolException("select_account_first");
        var global = instance.LaunchSettingsMode == LaunchSettingsMode.UseGlobal;
        var configured = LaunchExtras.None;
        if (!string.IsNullOrWhiteSpace(global ? prefs.DefaultPreLaunchCommand : instance.PreLaunchCommand))
            configured |= LaunchExtras.PreLaunchCommand;
        if (!string.IsNullOrWhiteSpace(global ? prefs.DefaultPostExitCommand : instance.PostExitCommand))
            configured |= LaunchExtras.PostExitCommand;
        if (global ? prefs.DefaultCheckFilesBeforeLaunch && prefs.DefaultAutoRepairMissingFiles
                   : instance.CheckFilesBeforeLaunch && instance.AutoRepairMissingFiles)
            configured |= LaunchExtras.AutoRepair;
        // Compare the actual inputs too. An in-place settings mutation need not change a revision.
        var fingerprint = PreparedBuild.Digest(new
        {
            account.Id, prefs.MinecraftDirectory, prefs.DownloadSourcePreference,
            prefs.DefaultPreLaunchCommand, prefs.DefaultPostExitCommand, prefs.DefaultWaitForPreLaunchCommand,
            prefs.DefaultCheckFilesBeforeLaunch, prefs.DefaultAutoRepairMissingFiles,
            prefs.DefaultGameArguments, prefs.DefaultJvmArguments, prefs.DefaultAutoJoinServerAddress,
            prefs.DefaultMemorySettingsMode, prefs.DefaultMemoryMb, instance.MemorySettingsMode, instance.MemoryMb,
            prefs.JavaSelectionMode, prefs.SelectedJavaExecutablePath,
            instance.Name, instance.VersionName, instance.InstanceDirectory, instance.MinecraftVersion,
            instance.Loader, instance.LoaderVersion, instance.LaunchSettingsMode, instance.PreLaunchCommand,
            instance.PostExitCommand, instance.WaitForPreLaunchCommand, instance.JvmArguments, instance.GameArguments,
            instance.AutoJoinServerAddress, instance.CheckFilesBeforeLaunch, instance.AutoRepairMissingFiles,
            instance.JavaSettingsMode, javaMode = instance.JavaSelectionMode, javaPath = instance.SelectedJavaExecutablePath
        });
        return (new(instance, fingerprint, configured), prefs, account);
    }

    internal async Task<(GameInstance Instance, LauncherSettings Settings, LauncherAccount Account)> CheckAsync(
        LaunchIntent intent, CancellationToken ct)
    {
        var (current, prefs, account) = await ResolveAsync(intent.Instance, ct);
        if (intent.Fingerprint != current.Fingerprint || (intent.Approved & ~current.Configured) != 0)
            throw new ToolException("launch_settings_changed");
        return (current.Instance, prefs, account);
    }
}

public sealed class InspectLaunchTool(AgentLaunchScope scope)
    : AgentTool("inspect_launch", "Before launching a listed instance, check configured side effects. " +
        "Commands and automatic repair are skipped unless separately authorized. Never infer consent.",
        false, Text("instanceName"))
{
    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var name = Field(args, "instanceName");
        var instance = await scope.TargetAsync(context, name, cancellationToken);
        var (intent, _, _) = await scope.ResolveAsync(instance, cancellationToken);
        context.LaunchState.Intent = intent;
        return ToolResult.Success(intent.Summary);
    }
}

public sealed class AuthorizeLaunchOptionTool(AgentLaunchScope scope)
    : AgentTool("authorize_launch_option", "Only on explicit request, ask to include ONE configured action in the " +
        "next launch. Does not run the action. Never supply command text.", true,
        Text("option", values: ["PreLaunchCommand", "PostExitCommand", "AutoRepair"]))
{
    public override ToolPreview Preview(JsonElement args, AgentToolContext context)
    {
        var intent = context.LaunchState.Intent ?? throw new ToolException("inspect_launch_first");
        var option = Enum.Parse<LaunchExtras>(Field(args, "option"));
        if (!intent.Configured.HasFlag(option) || intent.Approved.HasFlag(option))
            throw new ToolException("option_unavailable");
        return new(intent.Instance.Name, LaunchOptions: option);
    }

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var preview = context.ConsumeApproval(this);
        var intent = context.LaunchState.Intent!;
        await scope.CheckAsync(intent, cancellationToken);
        context.LaunchState.Intent = intent with { Approved = intent.Approved | preview.LaunchOptions!.Value };
        return ToolResult.Success(context.LaunchState.Intent.Summary);
    }
}

public sealed class LaunchInstanceTool(AgentLaunchScope scope, ILaunchService launcher, AgentLaunchTracker tracker)
    : AgentTool("launch_instance", "Ask to launch the inspected instance once using the selected account. " +
        "Java installation requires a separate repair. On failure explain the diagnosis and offer only verified fixes.", true)
{
    public override ToolPreview Preview(JsonElement args, AgentToolContext context)
    {
        var intent = context.LaunchState.Intent ?? throw new ToolException("inspect_launch_first");
        var instance = intent.Instance;
        return new(instance.Name, instance.MinecraftVersion, instance.LoaderVersion, LoaderKind: instance.Loader,
            LaunchOptions: intent.Approved, VerifyWorld: context.Tasks.VerifyWorld);
    }

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var approval = context.ConsumeApproval(this);
        var intent = context.LaunchState.Intent!;
        context.LaunchState.Intent = null;
        if (approval.InstanceName != intent.Instance.Name || approval.LaunchOptions != intent.Approved ||
            approval.VerifyWorld != context.Tasks.VerifyWorld || approval.VerifyWorld && intent.Approved != LaunchExtras.None)
            throw new ToolException("launch_settings_changed");
        var (instance, prefs, account) = await scope.CheckAsync(intent, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (approval.VerifyWorld)
        {
            progress.Report(new(ToolStage.Verifying));
            AgentWorldVerification probe;
            try
            {
                probe = await AgentWorldVerification.RunAsync(launcher, tracker, context.ChatId, instance, prefs,
                    account, context.Tasks.VerificationOptions, cancellationToken).ConfigureAwait(false);
            }
            catch (LaunchAccountSessionException)
            {
                throw new ToolException("account_unavailable");
            }
            context.LaunchState.Verification = probe;
            context.LaunchState.Launch = probe.Launch;
            var report = new { probe.Outcome, verified = probe.Outcome == "world_verified", launch = probe.Launch.Summary(true) };
            return probe.Launch.Failure is null ? ToolResult.Success(report, new(instance.Name, [])) :
                ToolResult.FailureWithDetails("launch_failed", report);
        }
        var launch = tracker.Start(context.ChatId, instance, prefs.MinecraftDirectory);
        try
        {
            var session = await launcher.LaunchAsync(instance, account, prefs, null,
                new LaunchRequestOptions { ApprovedExtras = intent.Approved }, cancellationToken);
            _ = tracker.ObserveAsync(launch, session);
            context.LaunchState.Launch = tracker.Get(context.ChatId, instance.Name);
        }
        catch (LaunchFailedException ex)
        {
            context.LaunchState.Launch = tracker.Complete(launch, ex.Report, null, ex.InnerException as JavaRuntimeSelectionException);
        }
        catch (LaunchProcessExitedException ex)
        {
            context.LaunchState.Launch = tracker.Complete(launch, ex.Report, null);
        }
        catch (Exception ex)
        {
            tracker.Complete(launch, null, null, state: "startup_interrupted");
            if (ex is LaunchAccountSessionException)
                throw new ToolException("account_unavailable");
            throw;
        }
        return context.LaunchState.Launch.Failure is null
            ? ToolResult.Success(context.LaunchState.Launch.Summary(), new(instance.Name, []))
            : ToolResult.FailureWithDetails("launch_failed", context.LaunchState.Launch.Summary());
    }
}

public sealed class ReadLaunchDiagnosticsTool(AgentLaunchTracker tracker, AgentLaunchScope scope)
    : AgentTool("read_launch_diagnostics",
        "Read the latest AI launch status and bounded, redacted log evidence for this chat and instance. " +
        "Explain the cause and uncertainty. Only offer the indicated candidate repair. Never retry automatically.",
        false, Text("instanceName"))
{
    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var launch = tracker.Get(context.ChatId, Field(args, "instanceName"));
        // A diagnostic read must not replace the evidence for the pending repair
        // with another launch from the same chat, even for the same instance name.
        if (context.Tasks.Current == AgentTaskCoordinator.Step.Repair &&
            launch.LaunchId != context.LaunchState.Launch?.LaunchId)
            throw new ToolException("stale_diagnosis");
        if (context.LinkedInstance is { } linked)
        {
            var (instance, prefs) = await scope.CurrentAsync(launch.Instance, cancellationToken);
            if (!linked.Matches(instance, prefs))
                throw new ToolException("linked_instance_only");
        }
        context.LaunchState.Launch = launch;
        return ToolResult.Success(launch.Summary(includeEvidence: true));
    }
}
