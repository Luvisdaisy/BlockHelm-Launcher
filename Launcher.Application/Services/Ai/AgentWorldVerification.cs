/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Diagnostics;
using Launcher.Application.Accounts;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

// One approved probe owns exactly one process. The launcher supplies evidence only
// while its temporary world is locked. Never infer entry from a window or exit code.
internal sealed record AgentWorldVerification(AgentLaunch Launch, string Outcome, AgentInstanceContext? Diagnosis = null)
{
    internal static async Task<AgentWorldVerification> RunAsync(ILaunchService launcher, AgentLaunchTracker tracker,
        Guid chat, GameInstance instance, LauncherSettings settings, LauncherAccount account, RepairOptions options,
        CancellationToken ct)
    {
        var launch = tracker.Start(chat, instance, settings.MinecraftDirectory);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        var started = Stopwatch.GetTimestamp();
        GameLaunchSession? session = null;
        long? enteredAt = null;
        var requested = false;
        try
        {
            session = await launcher.LaunchAsync(instance, account, settings, null, new LaunchRequestOptions
            {
                ApprovedExtras = LaunchExtras.None, RepairVerification = true, VerifyWorld = true
            }, timeout.Token).ConfigureAwait(false);
            while (!session.ExitTask.IsCompleted)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var evidence = session.GetRuntimeEvidence();
                if (evidence.LocalWorldEnteredObserved && evidence.WindowVisible)
                {
                    enteredAt ??= Stopwatch.GetTimestamp();
                    // Observe at least the configured launch period and allow the client to
                    // finish loading after the server logged the local player in.
                    if (Stopwatch.GetElapsedTime(started).TotalSeconds >= options.WaitSeconds &&
                        Stopwatch.GetElapsedTime(enteredAt.Value).TotalSeconds >= Math.Min(3, options.WaitSeconds))
                    {
                        timeout.Token.ThrowIfCancellationRequested();
                        var close = session.RequestClose();
                        if (close == GameCloseRequestResult.Failed && !session.ExitTask.IsCompleted)
                            return ObserveLater("close_failed");
                        requested = close == GameCloseRequestResult.Requested;
                        break;
                    }
                }
                else
                    enteredAt = null;
                await Task.WhenAny(session.ExitTask, Task.Delay(250, timeout.Token)).ConfigureAwait(false);
            }

            var exit = await session.ExitTask.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (exit.FailureReport is { } failure)
                return Failed(failure, exit.ExitCode);
            var last = session.GetRuntimeEvidence();
            if (enteredAt is not null)
                last = last with { LocalWorldEnteredObserved = true };
            var completed = tracker.Complete(launch, null, exit.ExitCode, evidence: last);
            var outcome = exit.ExitCode != 0 ? "early_exit" :
                !last.LocalWorldEnteredObserved ? "clean_exit" : requested ? "world_verified" : "world_exited";
            return new(completed, outcome);
        }
        catch (VerificationWorldUnavailableException)
        {
            return new(tracker.Complete(launch, null, null, state: "verification_unavailable"), "verification_unavailable");
        }
        catch (LaunchFailedException ex)
        {
            return Failed(ex.Report, null, ex.InnerException as JavaRuntimeSelectionException);
        }
        catch (LaunchProcessExitedException ex)
        {
            // Closing the window before readiness has its own non-crash report.
            if (ex.Report is { Kind: LaunchFailureKind.StartupProcessExited, ExitCode: 0 })
                return new(tracker.Complete(launch, null, 0), "clean_exit");
            return Failed(ex.Report, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            // A live game always blocks further writes and relaunches, even on timeout.
            return session is null ? new(tracker.Complete(launch, null, null, state: "timeout"), "timeout") :
                ObserveLater(requested ? "close_pending" : "world_timeout");
        }
        catch
        {
            if (session is null)
                tracker.Complete(launch, null, null, state: "startup_interrupted");
            else
                _ = tracker.ObserveAsync(launch, session);
            throw;
        }

        AgentWorldVerification ObserveLater(string outcome)
        {
            _ = tracker.ObserveAsync(launch, session!);
            return new(tracker.Get(chat, instance.Name), outcome);
        }

        AgentWorldVerification Failed(LaunchFailureReport failure, int? exitCode, JavaRuntimeSelectionException? java = null)
        {
            var failed = tracker.Complete(launch, failure, exitCode, java, evidence: session?.GetRuntimeEvidence());
            return new(failed, "launch_failed", AgentInstanceContext.Create(instance, settings, failure, java));
        }
    }
}
