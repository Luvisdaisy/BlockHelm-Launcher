/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Launcher.Domain.Models.Ai;
using Microsoft.Extensions.Logging;

namespace Launcher.Application.Services.Ai;

public sealed class AgentToolExecutor(IAgentToolRegistry registry, IAgentAuditLogger audit,
    ILogger<AgentToolExecutor> logger, RepairCoordinator? repairs = null)
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<ApprovalDecision>> pending = new();

    internal bool Decide(Guid messageId, ApprovalDecision decision) =>
        decision is ApprovalDecision.Once or ApprovalDecision.Rejected
        && pending.TryGetValue(messageId, out var gate) && gate.TrySetResult(decision);

    internal async Task<ChatMessage> ExecuteAsync(ChatSession session, ToolExecution request,
        AgentToolContext context, IReadOnlyList<AgentToolDefinition> offered,
        Action<AgentEvent> publish, CancellationToken ct, bool hostBuildStep = false)
    {
        var message = session.Next(ChatRole.Tool, []);
        var cycle = context.RepairState.Cycle;
        var repairWrite = cycle is not null && request.RequiresApproval;
        var execution = repairWrite ? request with { RepairRound = cycle!.Round, RepairLimit = cycle.Options.MaxRounds } : request;
        var dispatched = false;
        var applied = false;
        ToolEffect? appliedEffect = null;
        var decision = ApprovalDecision.Blocked;
        var summary = "{}";
        var started = DateTimeOffset.UtcNow;
        ToolResult result;
        ChatPart? rollback = null;
        BuildVersionConflict? modConflict = null;
        var auditFailed = false;
        var progressLock = new object();
        var finished = false;
        long lastUpdate = 0;

        ChatMessage Snapshot(ChatPartState state, ChatError error = ChatError.None)
        {
            var parts = new List<ChatPart> { new(ChatPartKind.ToolExecution, state, "", error, execution) };
            if (request.RequiresApproval && (decision is ApprovalDecision.Once or ApprovalDecision.Rejected or ApprovalDecision.Cancelled
                || repairWrite && decision == ApprovalDecision.ApprovedPlan))
                parts.Add(new(ChatPartKind.Approval, ChatPartState.Done, "", Approval: decision));
            if (rollback is not null)
                parts.Add(rollback);
            if (rollback?.Error == ChatError.RolledBack && modConflict is not null)
                parts.Add(new(ChatPartKind.BuildStatus, ChatPartState.Done, modConflict.RollbackStatus));
            return message with { Parts = parts };
        }

        AgentAuditEntry Entry(ToolStage stage, string? code = null, ToolEffect? effect = null) =>
            new(session.Id, message.Id, request.CallId, request.Name, request.RequiresApproval ? "write" : "read",
                summary, decision, started, stage == ToolStage.Running ? null : DateTimeOffset.UtcNow, stage, code, effect);

        void Report(ToolProgress progress)
        {
            // The game and Fabric API downloads can report from different worker threads.
            lock (progressLock)
            {
                if (finished || (progress.Stage == execution.Stage && Stopwatch.GetElapsedTime(lastUpdate).TotalMilliseconds < 100))
                    return;
                lastUpdate = Stopwatch.GetTimestamp();
                execution = execution with { Stage = progress.Stage, Percent = progress.Percent };
                publish(new(AgentEventKind.ToolExecutionUpdate, Snapshot(ChatPartState.Streaming), Tool: execution));
            }
        }

        publish(new(AgentEventKind.ToolExecutionStart, Snapshot(ChatPartState.Pending), Tool: execution));
        logger.LogInformation("AI tool started. Message={MessageId} Tool={Tool} Write={Write}", message.Id,
            registry.Tools.ContainsKey(request.Name) ? request.Name : "unknown", request.RequiresApproval);
        try
        {
            if (context.ToolsDisabled)
                throw new ToolException(request.Name == "install_mod" ? "version_not_in_approved_plan" : "tools_disabled");
            // An earlier call in the same model batch can create the instance. Even a
            // previously offered read must not become the host's final verification.
            if (context.Build.Created is not null && !hostBuildStep)
                throw new ToolException(request.Name == "install_mod" ? "version_not_in_approved_plan" : "approved_plan_only");
            if (!registry.Tools.TryGetValue(request.Name, out var tool))
                throw new ToolException("unknown_tool");

            // Providers can emit unadvertised names, including additional calls in a batch.
            // Re-evaluate the state after each result and before any tool preflight.
            if (!offered.Any(t => t.Name == request.Name) ||
                !AgentToolAvailability.Select(context, registry.Definitions).Any(t => t.Name == request.Name))
                throw new ToolException(request.Name switch
                {
                    "install_mod" => "version_not_in_approved_plan",
                    "create_instance" when context.Build.Request.AdviceOnly => "tools_disabled",
                    "create_instance" when context.Build.Target is null || context.Build.Discovery.ResolutionFailed =>
                        "resolve_target_versions_first",
                    "create_instance" when context.Instances is null => "list_instances_first",
                    "get_instance_mods" when context.Build.Created is not null => "verification_failed",
                    _ => "tools_disabled"
                });

            using var document = JsonDocument.Parse(request.Arguments);
            var args = document.RootElement;
            ValidateArguments(args, tool.Parameters);
            if (context.Build.RecoveringVersions && request.Name == "resolve_target_versions" &&
                args.TryGetProperty("fabricApiVersion", out var api) && api.GetString() != "latest_stable")
                throw new ToolException("continue_default_search_only");
            context.Build.Request.CheckArguments(request.Name, args);
            if (context.LinkedInstance is { } linked && args.TryGetProperty("instanceName", out var name) &&
                name.GetString() != linked.InstanceName)
                throw new ToolException("linked_instance_only");
            if (cycle is not null)
                await repairs!.CheckAsync(context, repairWrite, ct).ConfigureAwait(false);
            summary = Summarize(args);
            execution = execution with { Preview = await tool.PrepareAsync(args, context, ct).ConfigureAwait(false) };
            if (execution.Preview?.Plan is { } snapshot)
                summary = JsonSerializer.Serialize(new { snapshot.PlanId, snapshot.Hash, snapshot.Scope,
                    versionId = tool is InstallModTool ? args.GetProperty("versionId").GetString() : null }, AgentPrompt.Json);
            if (execution.Preview is { } preview && (context.LaunchState.InLaunchFlow || context.Inspection is not null))
                summary = SensitiveLogText.Redact(JsonSerializer.Serialize(new
                {
                    preview.InstanceName, options = preview.LaunchOptions?.ToString(), preview.VerifyWorld,
                    preview.Version, preview.PreviousValue, preview.SwitchesLaunchMode,
                    context.LaunchState.Launch?.LaunchId, context.RepairState.Plan?.VersionId,
                    updateVersion = tool is UpdateModTool ? context.Updates[args.GetProperty("updateId").GetString()!].TargetVersion.VersionId : null,
                    change = context.Inspection?.Fingerprint
                }, AgentPrompt.Json));
            if (tool is RecycleRepairBackupTool && execution.Preview is { } backup)
                summary = SensitiveLogText.Redact(JsonSerializer.Serialize(new { backup.InstanceName, backup.Mod, backup.Size }, AgentPrompt.Json));
            if (repairWrite)
                summary = SensitiveLogText.Redact(JsonSerializer.Serialize(new
                {
                    round = cycle!.Round, cycle.Options.MaxRounds, execution.Preview?.InstanceName,
                    execution.Preview?.Mod, execution.Preview?.Version, execution.Preview?.EnableMod, execution.Preview?.PreviousValue
                }, AgentPrompt.Json));
            if (tool.RequiresApproval && execution.Preview is null)
                throw new ToolException("missing_preview");

            decision = AgentApprovalPolicy.Resolve(tool, cycle);
            if (tool.RequiresApproval)
            {
                if (decision == ApprovalDecision.Blocked)
                {
                    var gate = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
                    pending[message.Id] = gate;
                    try
                    {
                        execution = execution with { Stage = ToolStage.Approval };
                        publish(new(AgentEventKind.ApprovalRequested, Snapshot(ChatPartState.Pending), Tool: execution));
                        decision = await gate.Task.WaitAsync(ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        pending.TryRemove(message.Id, out _);
                    }
                }
                if (decision == ApprovalDecision.Rejected)
                    throw new ToolException("user_rejected_stop_or_ask");
                ct.ThrowIfCancellationRequested();
                // Fail closed if a write cannot be recorded before dispatch.
                if (!await AuditAsync(Entry(ToolStage.Running)).ConfigureAwait(false))
                    throw new ChatException(ChatError.Audit);
                ct.ThrowIfCancellationRequested();
                if (repairWrite)
                {
                    await repairs!.CheckAsync(context, true, ct).ConfigureAwait(false);
                    cycle!.Approve(tool.Name);
                    dispatched = true;
                }
                if (tool is CreateInstanceTool)
                    context.Build.ApproveBuild(execution.Preview!.Plan!);
                else if (tool is InstallModTool)
                    context.Build.Approved!.Validate(execution.Preview!.Plan!, context.Build.Target);
                else
                    context.ApproveOnce(tool, execution.Preview!);
            }

            ct.ThrowIfCancellationRequested();
            Report(new(ToolStage.Running));
            result = await tool.ExecuteAsync(args, context, new InlineProgress<ToolProgress>(Report), ct)
                .ConfigureAwait(false);
            if (tool is LaunchInstanceTool && context.LaunchState.Verification is { } probe)
                summary = JsonSerializer.Serialize(new { probe.Launch.LaunchId, probe.Outcome, change = summary }, AgentPrompt.Json);
            if (repairWrite && result.ErrorCode is null)
            {
                applied = true;
                appliedEffect = result.Effect;
                context.BeginRepairVerification();
                Report(new(ToolStage.Verifying));
                result = await repairs!.VerifyAsync(context, execution, result, ct).ConfigureAwait(false);
            }
            if (result.ErrorCode is not null)
                logger.LogWarning("AI tool failed. Message={MessageId} Tool={Tool} Code={Code}",
                    message.Id, tool.Name, result.ErrorCode);
        }
        catch (Exception ex)
        {
            var failure = ex as ToolException;
            if (!ct.IsCancellationRequested && request.Name == "get_instance_mods" && context.Build.Created is not null)
                modConflict = BuildVersionConflict.FromModFailure(failure?.Code, failure?.Detail,
                    context.Build.Approved?.Snapshot.LoaderVersion);
            auditFailed = ex is ChatException { Error: ChatError.Audit };
            if (ct.IsCancellationRequested && decision == ApprovalDecision.Blocked)
                decision = ApprovalDecision.Cancelled;
            result = ToolResult.Failure(ct.IsCancellationRequested ? "cancelled" : ex switch
            {
                ToolException failureCode => failureCode.Code,
                InvalidDataException when request.Name == "recycle_repair_backup" => "backup_unavailable_or_changed",
                JsonException => "invalid_arguments",
                DuplicateGameInstanceNameException or InstanceInstallNameConflictException => "duplicate_instance",
                GameInstanceMutationConflictException => "instance_changed",
                InstanceBusyException or InstanceCleanupBusyException => "instance_busy",
                ModUpdateConflictException => "mod_changed",
                ResourceDependencyInstallException => "dependency_failed",
                ChatException { Error: ChatError.Audit } => "audit_unavailable",
                _ => "tool_failed"
            });
            if (!ct.IsCancellationRequested && failure?.Detail is { } detail && result.ErrorCode is not null)
                result = failure?.Code == "loader_incompatible"
                    ? ToolResult.FailureWithDetails(result.ErrorCode, new { conflict = modConflict })
                    : ToolResult.FailureWithDetails(result.ErrorCode, detail);
            var detailLog = failure?.Code != "loader_incompatible" && failure?.Detail is { } logged
                ? AgentPrompt.Limit(SensitiveLogText.Redact(JsonSerializer.Serialize(logged, AgentPrompt.Json)), 512)
                : null;
            logger.LogWarning("AI tool failed. Message={MessageId} Code={Code} FailureDetail={FailureDetail} Details={Details}",
                message.Id, result.ErrorCode, detailLog, SafeExceptionLog.Format(ex, includeStack: result.ErrorCode == "tool_failed"));
        }
        finally
        {
            lock (progressLock)
                finished = true;
        }

        if (repairWrite && decision == ApprovalDecision.Rejected)
            cycle!.Reject();
        if (dispatched && result.ErrorCode is not null)
        {
            if (appliedEffect is not null)
                result = result with { Effect = appliedEffect };
            cycle!.Record(execution, applied ? "verification_interrupted" : "change_failed");
        }
        if (dispatched && cycle!.Attempts.LastOrDefault() is { } attempt)
            summary = JsonSerializer.Serialize(new { execution.RepairRound, attempt.Outcome, change = summary }, AgentPrompt.Json);

        if (request.Name == "resolve_target_versions" && context.Build.Created is null)
        {
            if (result.ErrorCode is not null)
                context.Build.Discovery.ResolutionFailed = true;
            else
                context.Build.Request.Resolved();
        }
        if (request.Name == "get_mod_recommendations" && result.ErrorCode is null)
            context.Build.RecommendationsLoaded = true;

        var stage = result.ErrorCode switch
        {
            null => ToolStage.Completed,
            "cancelled" => ToolStage.Cancelled,
            "user_rejected_stop_or_ask" => ToolStage.Rejected,
            _ => ToolStage.Failed
        };
        var inspect = context.Build.InspectPartialEffect;
        context.Build.InspectPartialEffect = null;
        if (inspect is not null && stage != ToolStage.Completed)
        {
            try { result = result with { Effect = await inspect().ConfigureAwait(false) }; }
            catch (Exception ex)
            {
                logger.LogWarning("Could not inspect partial AI installation. Message={MessageId} Type={Type}",
                    message.Id, ex.GetType().Name);
            }
        }
        if (!await AuditAsync(Entry(stage, result.ErrorCode, result.Effect)).ConfigureAwait(false))
            auditFailed = true;
        // A blocked stale request has no effects. Return the approved choices and allow correction.
        var blocked = decision == ApprovalDecision.Blocked && result.ErrorCode is
            "version_not_in_approved_plan" or "already_installed" or "approved_plan_only";
        if (blocked)
            result = result with { Content = JsonSerializer.Serialize(new
            {
                error = result.ErrorCode, instance = context.Build.Created?.Name,
                pending = context.ToolsDisabled ? [] : context.Build.RemainingVersionIds
            }, AgentPrompt.Json) };
        if (auditFailed || stage is ToolStage.Rejected or ToolStage.Cancelled
            || !blocked && result.ErrorCode is not (null or "tools_disabled" or "launch_failed") && (context.Build.Rollback is not null ||
                request.RequiresApproval && decision is ApprovalDecision.Once or ApprovalDecision.ApprovedPlan))
        {
            context.Lifetime.StopRun();
            if (context.Build.Rollback is not null)
            {
                rollback = await RollbackAsync(session.Id, message.Id, context).ConfigureAwait(false);
                result = result with { Content = JsonSerializer.Serialize(new
                {
                    error = result.ErrorCode, instance = context.Build.Created!.Name,
                    rollback = context.Build.RollbackStatus, reason = context.Build.RollbackReason,
                    loaderConflict = rollback.Error == ChatError.RolledBack ? modConflict : null,
                    instanceRemoved = rollback.Error == ChatError.RolledBack,
                    manualActionRequired = rollback.Error == ChatError.RollbackFailed
                }, AgentPrompt.Json) };
            }
        }

        execution = execution with
        {
            Result = AgentPrompt.ToolContent(result.Content), ErrorCode = result.ErrorCode,
            Stage = stage, Percent = null
        };
        var final = Snapshot(result.ErrorCode is null ? ChatPartState.Done : ChatPartState.Error,
            auditFailed ? ChatError.Audit : ChatError.None);
        logger.LogInformation("AI tool settled. ChatId={ChatId} Message={MessageId} Status={Status} ElapsedMs={ElapsedMs}",
            session.Id, message.Id, stage, (DateTimeOffset.UtcNow - started).TotalMilliseconds);
        publish(new(AgentEventKind.ToolExecutionEnd, final, Tool: execution));
        return final;
    }

    private static void ValidateArguments(JsonElement args, JsonElement schema)
    {
        if (args.ValueKind != JsonValueKind.Object)
            throw new ToolException("invalid_arguments");
        var allowed = schema.GetProperty("properties");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in args.EnumerateObject())
        {
            if (!seen.Add(item.Name) || !allowed.TryGetProperty(item.Name, out var field))
                throw new ToolException("invalid_arguments");
            if (field.GetProperty("type").GetString() == "integer")
            {
                if (item.Value.ValueKind != JsonValueKind.Number || !item.Value.TryGetInt32(out var number) ||
                    number < field.GetProperty("minimum").GetInt32() || number > field.GetProperty("maximum").GetInt32())
                    throw new ToolException("invalid_arguments");
            }
            else if (field.GetProperty("type").GetString() == "array")
            {
                if (item.Value.ValueKind != JsonValueKind.Array || item.Value.GetArrayLength() > field.GetProperty("maxItems").GetInt32() ||
                    item.Value.EnumerateArray().Any(element => !ValidString(element)) ||
                    item.Value.EnumerateArray().Select(element => element.GetString()).Distinct().Count() != item.Value.GetArrayLength())
                    throw new ToolException("invalid_arguments");
            }
            else if (!ValidString(item.Value))
                throw new ToolException("invalid_arguments");
            else if (field.TryGetProperty("enum", out var values) &&
                !values.EnumerateArray().Any(value => value.GetString() == item.Value.GetString()))
                throw new ToolException(item.Name == "loader" ? "unsupported_loader" : "invalid_arguments");
        }
        if (schema.GetProperty("required").EnumerateArray().Any(field => !seen.Contains(field.GetString()!)))
            throw new ToolException("missing_arguments");

        static bool ValidString(JsonElement value) => value.ValueKind == JsonValueKind.String
            && value.GetString() is { Length: > 0 and <= 128 } text && !string.IsNullOrWhiteSpace(text)
            && !text.Any(char.IsControl);
    }

    private static string Summarize(JsonElement args)
    {
        var fields = new Dictionary<string, object>();
        foreach (var item in args.EnumerateObject())
        {
            fields[item.Name] = item.Name switch
            {
                "instanceName" or "versionId" or "projectId" or "loader" or "type" => item.Value.GetString()!,
                "limit" or "offset" => item.Value.GetInt32(),
                "versionIds" => item.Value.GetArrayLength(),
                "query" => item.Value.GetString()!.Length,
                _ => "<redacted>"
            };
        }
        return AgentPrompt.Limit(SensitiveLogText.Redact(JsonSerializer.Serialize(fields, AgentPrompt.Json)), 384);
    }

    internal async Task<ChatPart> RollbackAsync(Guid session, Guid message, AgentToolContext context)
    {
        var started = DateTimeOffset.UtcNow;
        var removed = false;
        var rollback = context.Build.Rollback!;
        context.Lifetime.StopRun();
        context.Build.Rollback = null;
        try
        {
            removed = await rollback().ConfigureAwait(false);
            if (!removed)
                context.Build.RollbackReason = "delete_returned_false";
        }
        catch (Exception ex)
        {
            context.Build.RollbackReason = ex switch
            {
                ToolException { Code: "instance_changed" } or GameInstanceMutationConflictException => "instance_changed",
                InstanceBusyException or IOException { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) }
                    => "instance_busy",
                UnauthorizedAccessException or IOException { HResult: unchecked((int)0x80070005) } => "access_denied",
                _ => "delete_failed"
            };
            logger.LogError("AI rollback exception. Message={MessageId} Details={Details}",
                message, SafeExceptionLog.Format(ex, includeStack: false));
        }

        var instance = context.Build.Created!.Name;
        context.Build.RollbackStatus = removed ? "rolled_back" : "rollback_failed";
        if (!removed)
            logger.LogError("AI rollback failed. Message={MessageId} Instance={Instance} Reason={Reason} ManualActionRequired=true",
                message, SensitiveLogText.Redact(instance), context.Build.RollbackReason);
        var summary = JsonSerializer.Serialize(new { reason = context.Build.RollbackReason, manualActionRequired = !removed }, AgentPrompt.Json);
        await AuditAsync(new(session, message, Guid.NewGuid().ToString("N"), "rollback", "write", summary,
            ApprovalDecision.Automatic, started, DateTimeOffset.UtcNow, removed ? ToolStage.Completed : ToolStage.Failed,
            removed ? null : context.Build.RollbackStatus, new(instance, [], removed))).ConfigureAwait(false);
        return new(ChatPartKind.Rollback, removed ? ChatPartState.Done : ChatPartState.Error,
            instance, removed ? ChatError.RolledBack : ChatError.RollbackFailed);
    }

    private async Task<bool> AuditAsync(AgentAuditEntry entry)
    {
        try
        {
            await audit.AppendAsync(entry).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError("AI audit unavailable. Message={MessageId} Type={Type} Code={Code}",
                entry.MessageId, ex.GetType().Name, ex.HResult);
            return false;
        }
    }
}

internal sealed class ToolException(string code, object? detail = null) : Exception(code)
{
    internal string Code { get; } = code;
    internal object? Detail { get; } = detail;
}

internal sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
