/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Collections.Concurrent;
using System.Text;
using Launcher.Domain.Models.Ai;
using Microsoft.Extensions.Logging;

namespace Launcher.Application.Services.Ai;

public sealed partial class AgentLoop(
    ILlmClient client, IChatSessionStore store, IAgentToolRegistry registry,
    IAgentAuditLogger audit, ILogger<AgentLoop> logger) : IAgentLoop
{
    // Enough for a complete search/version/install cycle for each mod, with bounded retries.
    internal const int MaximumSteps = 80;
    internal const int MaximumPlanRejections = 2;
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<ApprovalDecision>> pending = new();
    private readonly ConcurrentDictionary<(Guid Session, string Tool), byte> grants = new();

    public bool Decide(Guid messageId, ApprovalDecision decision) =>
        decision is ApprovalDecision.Once or ApprovalDecision.Session or ApprovalDecision.Rejected
        && pending.TryGetValue(messageId, out var gate) && gate.TrySetResult(decision);

    public async Task RunAsync(ChatSession session, ChatConfiguration configuration, string prompt,
        Action<AgentEvent> publish, CancellationToken cancellationToken)
    {
        logger.LogInformation("AI turn started. Session={SessionId} HistoryCount={Count}",
            session.Id, session.Messages.Count);
        var context = new AgentToolContext();
        var disabledReplies = 0;
        var planRejections = 0;
        publish(new(AgentEventKind.AgentStart));
        var error = ChatError.None;
        ChatMessage? final = null;
        try
        {
            for (var step = 0; step < MaximumSteps; step++)
            {
                publish(new(AgentEventKind.TurnStart));
                if (step == 0)
                {
                    var user = Next(session, ChatRole.User, [new(ChatPartKind.Text, ChatPartState.Done, prompt)]);
                    session = await CommitAsync(session, user).ConfigureAwait(false);
                    publish(new(AgentEventKind.MessageStart, user));
                    publish(new(AgentEventKind.MessageEnd, user, Session: session));
                }

                var reply = await GenerateAsync(session, context, configuration, publish, cancellationToken)
                    .ConfigureAwait(false);
                var calls = reply.Parts.Where(p => p.Kind == ChatPartKind.ToolCall).ToArray();
                error = reply.Parts[0].Error;
                if (calls.Length == 0 && error == ChatError.None && context.Rollback is not null && !context.Verified)
                {
                    error = ChatError.Unverified;
                    reply = reply with { Parts = [new(ChatPartKind.Text, ChatPartState.Error, "", error)] };
                }
                if ((context.Closed || context.Verified) && calls.Length > 0 && ++disabledReplies > 2)
                {
                    calls = [];
                    error = ChatError.StepLimit;
                    reply = reply with { Parts = [new(ChatPartKind.Text, ChatPartState.Error, reply.Parts[0].Text, error)] };
                }
                if (context.Verified && error != ChatError.None && error != ChatError.Stopped)
                {
                    // The installation is committed even if the provider fails to write a final answer.
                    logger.LogWarning("AI summary unavailable after verification. Session={SessionId} Error={Error}", session.Id, error);
                    error = ChatError.None;
                    reply = reply with { Parts = [new(ChatPartKind.Verification, ChatPartState.Done,
                        string.Join(Environment.NewLine, [context.Created!.Name, context.Target!.PlanLine,
                            .. context.Plan.Values.Select(choice => choice.Label), .. context.ExpectedFiles.Order()]))] };
                }
                publish(new(AgentEventKind.MessageEnd, reply));
                // Some models emit the plan as a complete text answer, then need a separate
                // generation to request the approval card. Never infer a tool call from text.
                var followUp = calls.Length == 0 && error == ChatError.None && !context.Closed
                    && !context.PlanFollowUp && context.Created is null && context.Instances is not null
                    && context.HasVersions(reply.Parts[0].Text) && !grants.ContainsKey((session.Id, "create_instance"));
                if (calls.Length == 0 && !followUp)
                {
                    final = reply;
                    publish(new(AgentEventKind.TurnEnd, Error: error));
                    break;
                }

                if (context.Created is null)
                    context.RecordPlan(reply.Parts[0].Text);
                context.PlanFollowUp = followUp;

                session = await CommitAsync(session, reply).ConfigureAwait(false);
                foreach (var part in calls)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var result = await ExecuteAsync(session, part.Tool!, context, publish, cancellationToken)
                        .ConfigureAwait(false);
                    session = await CommitAsync(session, result).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (result.Parts[0].Error == ChatError.Audit)
                        throw new ChatException(ChatError.Audit);
                    if (result.Parts[0].Tool?.ErrorCode == "present_visible_plan_first"
                        && ++planRejections >= MaximumPlanRejections)
                    {
                        // The error detail lets the model fix a real omission once. After that,
                        // close tools so a repeated identical rejection cannot loop indefinitely.
                        context.Closed = true;
                        logger.LogWarning("AI visible plan validation retries exhausted. Session={SessionId} Count={Count}",
                            session.Id, planRejections);
                    }
                    if (context.Verified)
                        context.Rollback = null;
                }
                publish(new(AgentEventKind.TurnEnd));
                if (step == MaximumSteps - 1)
                    error = ChatError.StepLimit;
            }
        }
        catch (Exception ex)
        {
            error = cancellationToken.IsCancellationRequested ? ChatError.Stopped :
                ex is ChatException failure ? failure.Error : ChatError.InvalidResponse;
            logger.LogWarning("AI turn interrupted. Session={SessionId} Error={Error} Type={Type}",
                session.Id, error, ex.GetType().Name);
            publish(new(AgentEventKind.TurnEnd, Error: error));
        }

        publish(new(AgentEventKind.AgentEnd, Error: error));
        if (final is not null)
        {
            try { session = await CommitAsync(session, final).ConfigureAwait(false); }
            catch (ChatException) { error = ChatError.Storage; }
        }

        if (error != ChatError.None && context.Rollback is not null)
        {
            var rollback = await RollbackAsync(session.Id, session.Messages[^1].Id, context).ConfigureAwait(false);
            var notice = Next(session, ChatRole.Assistant, [rollback]);
            publish(new(AgentEventKind.MessageStart, notice));
            publish(new(AgentEventKind.MessageEnd, notice));
            try { session = await CommitAsync(session, notice).ConfigureAwait(false); }
            catch (ChatException) { error = ChatError.Storage; }
        }

        logger.LogInformation("AI turn settled. Session={SessionId} Result={Result}", session.Id, error);
        publish(new(AgentEventKind.AgentSettled, Error: error, Session: session));
    }

    private static ChatMessage Next(ChatSession session, ChatRole role, IReadOnlyList<ChatPart> parts) =>
        new(Guid.NewGuid(), session.Messages.LastOrDefault()?.Id, DateTimeOffset.UtcNow, role, parts);

    private async Task<ChatMessage> GenerateAsync(ChatSession session, AgentToolContext context,
        ChatConfiguration configuration, Action<AgentEvent> publish, CancellationToken cancellationToken)
    {
        var reply = Next(session, ChatRole.Assistant, [new(ChatPartKind.Text, ChatPartState.Pending, "")]);
        publish(new(AgentEventKind.MessageStart, reply));
        var text = new StringBuilder();
        var calls = new List<ChatPart>();
        var thinking = false;
        var error = ChatError.None;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var input = AgentPrompt.Build(session, context, registry.Definitions);
            reply = reply with { Parts = [reply.Parts[0] with { State = ChatPartState.Streaming }] };
            await ReadReplyAsync(input).ConfigureAwait(false);
            if (calls.Count == 0 && context.Rollback is not null && !context.Verified && !context.Closed)
            {
                // One chance to finish the approved work. Never derive a write request from prose.
                cancellationToken.ThrowIfCancellationRequested();
                text.Clear();
                await ReadReplyAsync(input with
                {
                    SystemPrompt = input.SystemPrompt + "\n安装尚未核验。现在只调用当前可用的工具，完成核验后再总结。"
                }).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (calls.Count == 0 && string.IsNullOrWhiteSpace(text.ToString()))
                error = thinking ? ChatError.ReasoningOnly : ChatError.InvalidResponse;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            error = ChatError.Stopped;
        }
        catch (Exception ex)
        {
            error = ex is ChatException failure ? failure.Error : ChatError.Network;
            logger.LogWarning("AI stream failed. Session={SessionId} Error={Error} Type={Type}",
                session.Id, error, ex.GetType().Name);
        }
        if (error != ChatError.None)
            calls.Clear();
        var state = error == ChatError.None ? ChatPartState.Done : ChatPartState.Error;
        return reply with { Parts = [new(ChatPartKind.Text, state, text.ToString(), error), .. calls] };

        async Task ReadReplyAsync(LlmRequest input)
        {
            await foreach (var delta in client.StreamAsync(configuration, input, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (delta.Usage is { } usage)
                    reply = reply with { Usage = usage };
                if (delta.Reasoning && !thinking)
                {
                    thinking = true;
                    publish(new(AgentEventKind.Reasoning, reply));
                }
                if (delta.Call is { } call)
                {
                    var requiresApproval = registry.Tools.TryGetValue(call.Name, out var tool) && tool.RequiresApproval;
                    calls.Add(new(ChatPartKind.ToolCall, ChatPartState.Done, "",
                        Tool: call with { RequiresApproval = requiresApproval }));
                }
                if (delta.Text is not { Length: > 0 } chunk)
                    continue;

                text.Append(chunk);
                // Hold unverified claims while writes are in progress.
                if (context.Created is null || context.Verified || context.Closed)
                    publish(new(AgentEventKind.MessageUpdate, reply, Delta: chunk));
            }
        }
    }

    private async Task<ChatSession> CommitAsync(ChatSession session, ChatMessage message)
    {
        try
        {
            await store.AppendAsync(session.Id, message, CancellationToken.None).ConfigureAwait(false);
            return session with { Messages = [.. session.Messages, message] };
        }
        catch (Exception ex)
        {
            logger.LogWarning("AI history write failed. Session={SessionId} Type={Type} Code={Code}",
                session.Id, ex.GetType().Name, ex.HResult);
            throw new ChatException(ChatError.Storage);
        }
    }
}
