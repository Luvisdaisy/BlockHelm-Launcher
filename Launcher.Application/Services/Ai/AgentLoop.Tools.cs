/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Diagnostics;
using System.Text.Json;
using Launcher.Domain.Models.Ai;
using Microsoft.Extensions.Logging;

namespace Launcher.Application.Services.Ai;

public sealed partial class AgentLoop
{
    private async Task<ChatMessage> ExecuteAsync(ChatSession session, ToolExecution request,
        AgentToolContext context, Action<AgentEvent> publish, CancellationToken ct)
    {
        var message = Next(session, ChatRole.Tool, []);
        var execution = request;
        var decision = ApprovalDecision.Blocked;
        var summary = "{}";
        var started = DateTimeOffset.UtcNow;
        ToolResult result;
        ChatPart? rollback = null;
        var auditFailed = false;
        var progressLock = new object();
        var finished = false;
        long lastUpdate = 0;

        ChatMessage Snapshot(ChatPartState state, ChatError error = ChatError.None)
        {
            var parts = new List<ChatPart> { new(ChatPartKind.ToolExecution, state, "", error, execution) };
            if (request.RequiresApproval && decision is ApprovalDecision.Once or ApprovalDecision.Rejected or ApprovalDecision.Cancelled)
                parts.Add(new(ChatPartKind.Approval, ChatPartState.Done, "", Approval: decision));
            if (rollback is not null)
                parts.Add(rollback);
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
            if (context.Closed || context.Verified)
                throw new ToolException(request.Name == "install_mod" ? "version_not_in_approved_plan" : "tools_disabled");
            if (context.Created is not null && request.Name is not ("install_mod" or "get_instance_mods"))
                throw new ToolException("approved_plan_only");
            if (!registry.Tools.TryGetValue(request.Name, out var tool))
                throw new ToolException("unknown_tool");

            using var document = JsonDocument.Parse(request.Arguments);
            var args = document.RootElement;
            ValidateArguments(args, tool.Parameters);
            summary = Summarize(args);
            execution = execution with { Preview = await tool.PrepareAsync(args, context, ct).ConfigureAwait(false) };
            if (execution.Preview?.Plan is { } snapshot)
                summary = JsonSerializer.Serialize(new { snapshot.PlanId, snapshot.Hash, snapshot.Scope,
                    versionId = tool is InstallModTool ? args.GetProperty("versionId").GetString() : null }, AgentPrompt.Json);
            if (tool.RequiresApproval && execution.Preview is null)
                throw new ToolException("missing_preview");

            decision = ApprovalDecision.Automatic;
            if (tool.RequiresApproval)
            {
                if (tool is InstallModTool)
                {
                    // Preview requires a live grant for this exact instance and version.
                    decision = ApprovalDecision.ApprovedPlan;
                }
                else
                {
                    decision = ApprovalDecision.Blocked;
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
                if (tool is CreateInstanceTool)
                    context.ApproveBuild(execution.Preview!.Plan!);
                else if (tool is InstallModTool)
                    context.Approved!.Validate(execution.Preview!.Plan!, context.Target);
            }

            ct.ThrowIfCancellationRequested();
            Report(new(ToolStage.Running));
            result = await tool.ExecuteAsync(args, context, new InlineProgress<ToolProgress>(Report), ct)
                .ConfigureAwait(false);
            if (result.ErrorCode is not null)
                logger.LogWarning("AI tool failed. Message={MessageId} Tool={Tool} Code={Code}",
                    message.Id, tool.Name, result.ErrorCode);
        }
        catch (Exception ex)
        {
            var failure = ex as ToolException;
            auditFailed = ex is ChatException { Error: ChatError.Audit };
            if (ct.IsCancellationRequested && decision == ApprovalDecision.Blocked)
                decision = ApprovalDecision.Cancelled;
            result = ToolResult.Failure(ct.IsCancellationRequested ? "cancelled" : ex switch
            {
                ToolException failureCode => failureCode.Code,
                JsonException => "invalid_arguments",
                DuplicateGameInstanceNameException or InstanceInstallNameConflictException => "duplicate_instance",
                GameInstanceMutationConflictException => "instance_changed",
                ResourceDependencyInstallException => "dependency_failed",
                ChatException { Error: ChatError.Audit } => "audit_unavailable",
                _ => "tool_failed"
            });
            if (!ct.IsCancellationRequested && failure?.Detail is { } detail && result.ErrorCode is not null)
                result = ToolResult.FailureWithDetails(result.ErrorCode, detail);
            var detailLog = failure?.Detail is { } logged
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

        if (request.Name == "resolve_target_versions" && result.ErrorCode is not null && context.Created is null)
            context.Discovery.ResolutionFailed = true;

        var stage = result.ErrorCode switch
        {
            null => ToolStage.Completed,
            "cancelled" => ToolStage.Cancelled,
            "user_rejected_stop_or_ask" => ToolStage.Rejected,
            _ => ToolStage.Failed
        };
        var inspect = context.InspectPartialEffect;
        context.InspectPartialEffect = null;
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
                error = result.ErrorCode, instance = context.Created?.Name,
                pending = context.Closed || context.Verified ? [] : context.RemainingVersionIds
            }, AgentPrompt.Json) };
        if (auditFailed || stage is ToolStage.Rejected or ToolStage.Cancelled
            || !blocked && result.ErrorCode is not (null or "tools_disabled") && (context.Rollback is not null ||
                request.RequiresApproval && decision is ApprovalDecision.Once or ApprovalDecision.ApprovedPlan))
        {
            context.Closed = true;
            if (context.Rollback is not null)
            {
                rollback = await RollbackAsync(session.Id, message.Id, context).ConfigureAwait(false);
                result = result with { Content = JsonSerializer.Serialize(new
                {
                    error = result.ErrorCode, instance = context.Created!.Name,
                    rollback = context.RollbackStatus, reason = context.RollbackReason,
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

    private async Task<ChatPart> RollbackAsync(Guid session, Guid message, AgentToolContext context)
    {
        var started = DateTimeOffset.UtcNow;
        var removed = false;
        var rollback = context.Rollback!;
        context.Closed = true;
        context.Rollback = null;
        try
        {
            removed = await rollback().ConfigureAwait(false);
            if (!removed)
                context.RollbackReason = "delete_returned_false";
        }
        catch (Exception ex)
        {
            context.RollbackReason = ex switch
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

        var instance = context.Created!.Name;
        context.RollbackStatus = removed ? "rolled_back" : "rollback_failed";
        if (!removed)
            logger.LogError("AI rollback failed. Message={MessageId} Instance={Instance} Reason={Reason} ManualActionRequired=true",
                message, SensitiveLogText.Redact(instance), context.RollbackReason);
        var summary = JsonSerializer.Serialize(new { reason = context.RollbackReason, manualActionRequired = !removed }, AgentPrompt.Json);
        await AuditAsync(new(session, message, Guid.NewGuid().ToString("N"), "rollback", "write", summary,
            ApprovalDecision.Automatic, started, DateTimeOffset.UtcNow, removed ? ToolStage.Completed : ToolStage.Failed,
            removed ? null : context.RollbackStatus, new(instance, [], removed))).ConfigureAwait(false);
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
