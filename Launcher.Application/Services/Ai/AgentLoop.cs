/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text;
using System.Text.Json;
using System.Diagnostics;
using Launcher.Domain.Models.Ai;
using Microsoft.Extensions.Logging;

namespace Launcher.Application.Services.Ai;

public sealed class AgentLoop(
    ILlmClient client, IChatSessionStore store, IAgentToolRegistry registry,
    AgentToolExecutor executor, BuildInstanceWorkflow builds, ILogger<AgentLoop> logger, RepairCoordinator? repairs = null,
    IInstanceInspectionFormatter? inspectionFormatter = null) : IAgentLoop
{
    // Enough for a complete search/version selection cycle for each mod, with bounded retries.
    internal const int MaximumSteps = 80;
    internal const int MaximumPlanRejections = 2;
    public bool Decide(Guid messageId, ApprovalDecision decision) => executor.Decide(messageId, decision);

    public Task RunAsync(ChatSession session, ChatConfiguration configuration, string prompt,
        Action<AgentEvent> publish, CancellationToken cancellationToken) =>
        RunAsync(session, configuration, prompt, publish, cancellationToken, null);

    public async Task RunAsync(ChatSession session, ChatConfiguration configuration, string prompt,
        Action<AgentEvent> publish, CancellationToken cancellationToken, AgentInstanceContext? linkedInstance)
    {
        var started = Stopwatch.GetTimestamp();
        var model = configuration.Model;
        var safeModel = model.Length <= 128 && !model.Contains("sk-", StringComparison.OrdinalIgnoreCase) &&
            model.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or ':')
            ? SensitiveLogText.Redact(model) : "<redacted>";
        logger.LogInformation("AI turn started. ChatId={ChatId} HistoryCount={Count} Provider={Provider} ProviderId={ProviderId} Model={Model}",
            session.Id, session.Messages.Count, configuration.Provider, configuration.ProviderId, safeModel);
        prompt = AnalyzeErrorTextTool.Sanitize(prompt);
        var context = new AgentToolContext
        {
            ChatId = session.Id, LinkedInstance = linkedInstance, UserText = prompt, Environment = configuration.Environment
        };
        var tasks = context.Tasks;
        var turnState = new LlmTurnState();
        var disabledReplies = 0;
        var planRejections = 0;
        publish(new(AgentEventKind.AgentStart));
        var error = ChatError.None;
        ChatMessage? final = null;
        try
        {
            if (configuration.AnalyzeFailure)
            {
                if (linkedInstance is not { HasFailure: true } || repairs is null || session.Messages.Count != 0)
                    throw new ChatException(ChatError.Configuration);
                context.RepairState.Cycle = new(linkedInstance, configuration.Repair is { IsValid: true } options ? options : new());
            }
            else
            {
                context.Build.Request.Read(session, prompt);
                tasks.Plan(context.Build.Request, prompt, configuration.Repair);
                if (!context.Build.Request.Active && !tasks.VerifyWorld)
                    context.Maintenance.Read(prompt);
                if (tasks.Current is not null)
                    logger.LogInformation("AI composite run started. ChatId={ChatId} Task={Task}", session.Id, tasks.Current);
                if (context.Build.Request.HasPins && session.Messages.LastOrDefault() is
                    { Role: ChatRole.Assistant, IsFinal: true } previous)
                    context.Build.SearchCheckpoint = previous.Parts.FirstOrDefault(p => p.Kind == ChatPartKind.BuildStatus &&
                        p.Text.StartsWith("api_search_pending\n", StringComparison.Ordinal))?.Text;
                if (context.Build.Request.Active)
                    context.Build.Proposal = BuildProposal.Read(session, prompt);
                if (context.Build.Request.WantsCreation)
                    context.Build.Retained = context.Build.Request.RecoveredPlan is { } previousPlan
                        ? BuildPlanContinuity.Remaining(previousPlan, context.Build.Request.RetryEdits ?? prompt) ?? previousPlan.Mods
                        : BuildPlanContinuity.Retained(session, prompt);
                if (!tasks.Continuing && linkedInstance is null && !context.Build.Request.InspectBuild && context.Build.Request.RecoveredPlan is null)
                    context.Build.Discovery.Restore(session);
            }
            for (var step = 0; step < MaximumSteps; step++)
            {
                publish(new(AgentEventKind.TurnStart));
                if (step == 0)
                {
                    var user = session.Next(ChatRole.User, [new(ChatPartKind.Text, ChatPartState.Done, prompt)]);
                    session = await CommitAsync(session, user).ConfigureAwait(false);
                    publish(new(AgentEventKind.MessageStart, user));
                    publish(new(AgentEventKind.MessageEnd, user, Session: session));
                    var request = context.Build.Request;
                    if (request.InspectBuild)
                    {
                        await QueryAsync("list_instances", new { }).ConfigureAwait(false);
                        if (BuildInspection.Select(session, context) is { } name)
                            await QueryAsync("get_instance_mods", new { instanceName = name }).ConfigureAwait(false);
                        var report = context.Build.InspectionReport;
                        logger.LogInformation("AI inspection settled. ChatId={ChatId} HasPlan={HasPlan} Files={Files} Conflict={Conflict}",
                            session.Id, report?.HasPlan, report?.Files.Length, report?.ConflictMod is not null);
                        final = Finish(report is not null && inspectionFormatter is not null
                            ? new(ChatPartKind.Text, ChatPartState.Done, inspectionFormatter.Format(report))
                            : new(ChatPartKind.BuildStatus, ChatPartState.Done, "inspection_missing"));
                        break;
                    }
                    if (request.WantsCreation && linkedInstance is not null)
                    {
                        final = session.Next(ChatRole.Assistant,
                            [new(ChatPartKind.BuildStatus, ChatPartState.Done, "linked_instance")]);
                        publish(new(AgentEventKind.MessageStart, final));
                        publish(new(AgentEventKind.MessageEnd, final));
                        publish(new(AgentEventKind.TurnEnd));
                        break;
                    }
                    if (linkedInstance is null && request.Active)
                    {
                        if (request.HasPins)
                            await QueryAsync("resolve_target_versions", new
                            {
                                minecraftVersion = request.Minecraft, loader = "fabric", loaderVersion = request.LoaderVersion,
                                fabricApiVersion = request.Constraints.FabricApiRequired == false ? "none" :
                                    context.Build.SearchCheckpoint is not null ||
                                    request.Constraints.FabricApiRequired == true && context.Build.Target?.Api is null
                                        ? "latest_stable" : null
                            }).ConfigureAwait(false);
                        else if (request.AdviceOnly && request.NeedsMods)
                            await QueryAsync("get_mod_recommendations", new { }).ConfigureAwait(false);
                        if (request.WantsCreation && !context.Build.RecoveringVersions)
                            await QueryAsync("list_instances", new { }).ConfigureAwait(false);
                    }
                }

                if (context.Build.Request.RecoveredPlan is { } retry && !context.Build.RetriedDiscovery &&
                    context.Build.Target is not null && !context.Build.Discovery.ResolutionFailed &&
                    context.Instances is not null && !context.Closed && linkedInstance is null)
                {
                    if (retry.RootHash != context.Build.InstanceRootHash)
                    {
                        final = Finish(new(ChatPartKind.BuildStatus, ChatPartState.Done, "retry_root_changed"));
                        break;
                    }
                    context.Build.RetriedDiscovery = true;
                    logger.LogInformation("AI build retry. ChatId={ChatId} Projects={Count}", session.Id, context.Build.Retained.Count);
                    foreach (var mod in context.Build.Retained)
                    {
                        // Rehydrate project identity only. The tool must fetch a fresh project and version.
                        context.Build.Projects[mod.ProjectId] = new() { ProjectId = mod.ProjectId, Title = mod.Title };
                        context.Build.Discovery.RestoredProjects.Add(mod.ProjectId);
                        await QueryAsync("get_mod_versions", new { projectId = mod.ProjectId }).ConfigureAwait(false);
                    }
                }
                var recovering = context.Build.RecoveringVersions;
                if (recovering)
                    logger.LogInformation("AI version recovery. ChatId={ChatId} Reason={Reason} Steps={Steps}",
                        session.Id, context.Build.PendingIssue!.Split('\n')[0], context.Build.RecoverySteps);
                var hostCall = tasks.NextHostCall(context) ?? context.RepairState.Cycle?.NextHostCall();
                ChatMessage reply;
                IReadOnlyList<AgentToolDefinition> advertised;
                if (hostCall is not null)
                {
                    advertised = AgentToolAvailability.Select(context, registry.Definitions);
                    reply = session.Next(ChatRole.Assistant,
                        [new(ChatPartKind.ToolCall, ChatPartState.Done, "", Tool: hostCall)]);
                    publish(new(AgentEventKind.MessageStart, reply));
                }
                else
                    (reply, advertised) = await GenerateAsync(session, context, turnState, configuration, publish, cancellationToken)
                        .ConfigureAwait(false);
                var calls = reply.Parts.Where(p => p.Kind == ChatPartKind.ToolCall).ToArray();
                error = reply.Parts[0].Error;
                if (recovering && (error is ChatError.Network or ChatError.InvalidResponse or ChatError.ReasoningOnly ||
                    calls.Length != 0 && context.Build.RecoverySteps >= AgentBuildState.MaxRecoverySteps))
                {
                    // Preserve the trusted result even when the model cannot explain it or keeps calling disabled tools.
                    logger.LogWarning("AI version recovery fallback. ChatId={ChatId} Error={Error} Steps={Steps}",
                        session.Id, error, context.Build.RecoverySteps);
                    error = ChatError.None;
                    calls = [];
                    reply = reply with { Parts = [new(ChatPartKind.BuildStatus, ChatPartState.Done, context.Build.PendingIssue!)] };
                }
                if (context.ToolsDisabled && calls.Length > 0 && ++disabledReplies > 2)
                {
                    calls = [];
                    error = ChatError.StepLimit;
                    reply = reply with { Parts = [new(ChatPartKind.Text, ChatPartState.Error, reply.Parts[0].Text, error)] };
                }
                if (tasks.Continuing && calls.Length == 0)
                    reply = reply with { Parts = [tasks.Report(context) with { Error = error }] };
                publish(new(AgentEventKind.MessageEnd, reply));
                // Some models emit the plan as a complete text answer, then need a separate
                // generation to request the approval card. Never infer a tool call from text.
                var followUp = !tasks.Continuing && calls.Length == 0 && error == ChatError.None && !context.Closed
                    && !context.Build.Request.Active && !recovering
                    && !context.LaunchState.InLaunchFlow && context.Inspection is null && !context.Build.PlanFollowUp && context.Build.Created is null && !context.Build.Discovery.ResolutionFailed
                    && context.Build.Prepared is null
                    && context.Build.HasVersions(reply.Parts[0].Text);
                if (!tasks.Continuing && !recovering && context.Build.Created is null && error == ChatError.None)
                    context.Build.RecordPlan(reply.Parts[0].Text);
                if (calls.Length == 0 && !followUp)
                {
                    final = reply;
                    publish(new(AgentEventKind.TurnEnd, Error: error));
                    break;
                }

                var offered = AgentToolAvailability.ForBatch(context, registry, calls, advertised);
                context.Build.PlanFollowUp = followUp;

                session = await CommitAsync(session, reply).ConfigureAwait(false);
                var results = tasks.Continuing ? new List<ToolExecution>(calls.Length) : null;
                foreach (var part in calls)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var result = await executor.ExecuteAsync(session, part.Tool!, context, offered, publish, cancellationToken)
                        .ConfigureAwait(false);
                    session = await CommitAsync(session, result).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (result.Parts[0].Error == ChatError.Audit)
                        throw new ChatException(ChatError.Audit);
                    if (results is not null && result.Parts[0].Tool is { } execution)
                        results.Add(execution);
                    if (context.Build.Request.WantsCreation &&
                        result.Parts[0].Tool is { Name: "create_instance", Stage: ToolStage.Rejected })
                        context.Build.PendingIssue = "rejected";
                    if (result.Parts[0].Tool?.ErrorCode == "present_visible_plan_first"
                        && ++planRejections >= MaximumPlanRejections)
                    {
                        // The error detail lets the model fix a real omission once. After that,
                        // close tools so a repeated identical rejection cannot loop indefinitely.
                        context.Lifetime.StopRun();
                        logger.LogWarning("AI visible plan validation retries exhausted. ChatId={ChatId} Count={Count}",
                            session.Id, planRejections);
                    }
                }
                if (context.Build.PendingIssue == "rejected" && context.Build.Created is null)
                {
                    final = Finish(new(ChatPartKind.BuildStatus, ChatPartState.Done, "rejected"));
                    break;
                }
                if (recovering)
                {
                    context.Build.RecoverySteps++;
                    if (!context.Build.RecoveringVersions && context.Build.Request.WantsCreation &&
                        context.Instances is null && !context.Closed)
                        await QueryAsync("list_instances", new { }).ConfigureAwait(false);
                }
                // Finish the model's batch under its original permissions before
                // dispatching host steps. Never adopt a queued installation request.
                var previousTask = tasks.Current;
                if (hostCall is not null && results is { Count: 1 } &&
                    results[0] is { Stage: ToolStage.Failed, ErrorCode: not "launch_failed" })
                    context.Lifetime.StopRun();
                if (context.Build.Created is not null)
                {
                    var built = await builds.CompleteAsync(session, context, AppendBuildMessageAsync,
                        publish, cancellationToken).ConfigureAwait(false);
                    if (tasks.Current != AgentTaskCoordinator.Step.Build)
                    {
                        final = Finish(built.Report);
                        break;
                    }
                    var checkpoint = session.Next(ChatRole.Assistant, [built.Report]);
                    session = await CommitAsync(session, checkpoint).ConfigureAwait(false);
                    publish(new(AgentEventKind.MessageStart, checkpoint));
                    publish(new(AgentEventKind.MessageEnd, checkpoint));
                    context = tasks.AfterBuild(context, built);
                }
                else if (results is not null)
                {
                    context = tasks.AfterBatch(context, results);
                    if (context.RepairState.Cycle is not null)
                    {
                        var checkpoint = session.Next(ChatRole.Assistant, [tasks.Report(context)]);
                        session = await CommitAsync(session, checkpoint).ConfigureAwait(false);
                        publish(new(AgentEventKind.MessageStart, checkpoint));
                        publish(new(AgentEventKind.MessageEnd, checkpoint));
                        tasks = context.Tasks;
                        logger.LogInformation("AI verification failed. Starting repair analysis. ChatId={ChatId}", session.Id);
                    }
                    else if (tasks.Current is null || context.Lifetime.RunStopped)
                    {
                        final = Finish(tasks.Report(context));
                        break;
                    }
                }
                if (tasks.Current != previousTask)
                    logger.LogInformation("AI task advanced. ChatId={ChatId} Previous={Previous} Next={Next}",
                        session.Id, previousTask, tasks.Current);
                publish(new(AgentEventKind.TurnEnd));
                if (context.RepairState.Cycle?.Terminal is not null)
                    break;
                if (step == MaximumSteps - 1)
                    error = ChatError.StepLimit;
            }
        }
        catch (Exception ex)
        {
            error = cancellationToken.IsCancellationRequested ? ChatError.Stopped :
                ex is ChatException failure ? failure.Error : ChatError.InvalidResponse;
            logger.LogWarning("AI turn interrupted. ChatId={ChatId} Error={Error} Type={Type}",
                session.Id, error, ex.GetType().Name);
            publish(new(AgentEventKind.TurnEnd, Error: error));
        }

        if (final is null && tasks.Continuing)
        {
            final = session.Next(ChatRole.Assistant, [tasks.Report(context) with { Error = error }]);
            publish(new(AgentEventKind.MessageStart, final));
            publish(new(AgentEventKind.MessageEnd, final));
        }
        if (context.RepairState.Cycle is { } cycle && (cycle.Terminal is not null || cycle.Attempts.Count > 0))
        {
            // A tool-free, deterministic conclusion survives provider outages, cancellation and step limits.
            if (final is not null)
            {
                try { session = await CommitAsync(session, final).ConfigureAwait(false); }
                catch (ChatException) { error = ChatError.Storage; }
            }
            var outcome = cycle.Terminal ?? (error == ChatError.Stopped ? "cancelled" : "manual");
            var report = repairs!.Report(cycle, outcome);
            final = session.Next(ChatRole.Assistant, [new(ChatPartKind.Text, ChatPartState.Done, report)]);
            publish(new(AgentEventKind.MessageStart, final));
            publish(new(AgentEventKind.MessageEnd, final));
            logger.LogInformation("AI repair stopped. Chat={Chat} Attempts={Count} Outcome={Outcome}",
                session.Id, cycle.Attempts.Count, outcome);
        }
        publish(new(AgentEventKind.AgentEnd, Error: error));
        if (final is not null)
        {
            final = final with { IsFinal = true, ElapsedMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds };
            try { session = await CommitAsync(session, final).ConfigureAwait(false); }
            catch (ChatException) { error = ChatError.Storage; }
        }

        if (error != ChatError.None && context.Build.Rollback is not null)
        {
            var rollback = await executor.RollbackAsync(session.Id, session.Messages[^1].Id, context).ConfigureAwait(false);
            var notice = session.Next(ChatRole.Assistant, [rollback]);
            publish(new(AgentEventKind.MessageStart, notice));
            publish(new(AgentEventKind.MessageEnd, notice));
            try { session = await CommitAsync(session, notice).ConfigureAwait(false); }
            catch (ChatException) { error = ChatError.Storage; }
        }

        logger.LogInformation("AI turn settled. ChatId={ChatId} Result={Result} ElapsedMs={ElapsedMs}",
            session.Id, error, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        publish(new(AgentEventKind.AgentSettled, Error: error, Session: session));

        // Keep the latest durable parent even if a later step throws and needs rollback.
        async Task<ChatSession> AppendBuildMessageAsync(ChatMessage message) =>
            session = await CommitAsync(session, message).ConfigureAwait(false);

        ChatMessage Finish(ChatPart part)
        {
            var answer = session.Next(ChatRole.Assistant, [part]);
            publish(new(AgentEventKind.MessageStart, answer));
            publish(new(AgentEventKind.MessageEnd, answer));
            publish(new(AgentEventKind.TurnEnd));
            return answer;
        }

        async Task QueryAsync(string name, object args)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var offered = AgentToolAvailability.Select(context, registry.Definitions);
            if (!registry.Tools.TryGetValue(name, out var tool) || tool.RequiresApproval ||
                !offered.Any(definition => definition.Name == name))
                return;
            var request = new ToolExecution($"host_{Guid.NewGuid():N}", name, false,
                JsonSerializer.Serialize(args, AgentPrompt.Json));
            var call = session.Next(ChatRole.Assistant, [new(ChatPartKind.ToolCall, ChatPartState.Done, "", Tool: request)]);
            session = await CommitAsync(session, call).ConfigureAwait(false);
            var result = await executor.ExecuteAsync(session, request, context, offered, publish, cancellationToken)
                .ConfigureAwait(false);
            session = await CommitAsync(session, result).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Parts[0].Error == ChatError.Audit)
                throw new ChatException(ChatError.Audit);
        }
    }

    private async Task<(ChatMessage Reply, IReadOnlyList<AgentToolDefinition> Advertised)> GenerateAsync(
        ChatSession session, AgentToolContext context, LlmTurnState turnState,
        ChatConfiguration configuration, Action<AgentEvent> publish, CancellationToken cancellationToken)
    {
        var reply = session.Next(ChatRole.Assistant, [new(ChatPartKind.Text, ChatPartState.Pending, "")]);
        publish(new(AgentEventKind.MessageStart, reply));
        var text = new StringBuilder();
        var calls = new List<ChatPart>();
        IReadOnlyList<AgentToolDefinition> advertised = [];
        var request = context.Build.Request;
        var thinking = false;
        var redundantRecommendation = false;
        var error = ChatError.None;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var input = AgentPrompt.Build(session, context, registry.Definitions);
            reply = reply with { Parts = [reply.Parts[0] with { State = ChatPartState.Streaming }] };
            await ReadReplyAsync(input).ConfigureAwait(false);
            if (redundantRecommendation && calls.Count == 0 && text.Length == 0)
            {
                logger.LogDebug("AI reused recommendations. ChatId={ChatId}", session.Id);
                await ReadReplyAsync(input with
                {
                    SystemPrompt = input.SystemPrompt + "\n本轮已有模组推荐工具结果，直接使用该结果，不要重复查询。"
                }).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // Hold planning prose until it can be checked against actual tool events.
            // A correction is a new generation, never a synthetic write or consent.
            if (calls.Count == 0 && !context.Closed && input.Tools.Count > 0 && context.Tasks.TryCorrect())
            {
                logger.LogInformation("AI task still pending. ChatId={ChatId} Task={Task}", session.Id, context.Tasks.Current);
                text.Clear();
                await ReadReplyAsync(input with
                {
                    SystemPrompt = input.SystemPrompt + "\n本步尚未完成。若证据充分，请调用本步工具继续；缺少必要信息时停止，不得编造执行结果。"
                }).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            while (calls.Count == 0 && !context.Closed &&
                request.Correct(input, context.Build) is { } correction)
            {
                logger.LogInformation("AI build correction. ChatId={ChatId} Reason={Reason} Attempt={Attempt}",
                    session.Id, request.Blocker(context.Build).Split('\n')[0], request.Corrections);
                text.Clear();
                await ReadReplyAsync(correction).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (context.Tasks.Continuing && calls.Count > 0)
                text.Clear();
            if (request.Review(context.Build, text.ToString(), calls.Count != 0, context.Closed) is { } reviewed)
            {
                if (calls.Count == 0)
                    return (reply with { Parts = reviewed }, advertised);
                text.Clear();
            }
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
            logger.LogWarning("AI stream failed. ChatId={ChatId} Error={Error} Type={Type}",
                session.Id, error, ex.GetType().Name);
        }
        if (error != ChatError.None)
        {
            calls.Clear();
            if (request.Active)
                text.Clear();
        }
        var state = error == ChatError.None ? ChatPartState.Done : ChatPartState.Error;
        return (reply with { Parts = [new(ChatPartKind.Text, state, text.ToString(), error), .. calls] }, advertised);

        async Task ReadReplyAsync(LlmRequest input)
        {
            advertised = input.Tools;
            var prior = reply.Usage;
            // Corrections can further narrow the advertised tools after prompt construction.
            var requestWithState = input with
            {
                ReplyId = reply.Id, TurnState = turnState,
                SystemPrompt = input.SystemPrompt + AgentSkills.Describe(input.Tools)
            };
            await foreach (var delta in client.StreamAsync(configuration, requestWithState, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (delta.Usage is { } usage)
                    reply = reply with { Usage = prior is null ? usage :
                        new(prior.Input + usage.Input, prior.Output + usage.Output, prior.Total + usage.Total) };
                if (delta.Reasoning && !thinking)
                {
                    thinking = true;
                    publish(new(AgentEventKind.Reasoning, reply));
                }
                if (delta.Call is { } call)
                {
                    // This tool has no arguments and returns a static catalog. Do not dispatch or
                    // persist a duplicate call that would require an extra protocol result.
                    if (call.Name == "get_mod_recommendations" &&
                        (context.Build.RecommendationsLoaded || calls.Any(p => p.Tool?.Name == call.Name)))
                    {
                        redundantRecommendation = true;
                        continue;
                    }
                    // Each continuation depends on the previous page. A parallel batch cannot
                    // authorize more pages before seeing the first result.
                    if (context.Build.RecoveringVersions && call.Name == "resolve_target_versions" &&
                        calls.Any(p => p.Tool?.Name == call.Name))
                        continue;
                    var requiresApproval = registry.Tools.TryGetValue(call.Name, out var tool) && tool.RequiresApproval;
                    calls.Add(new(ChatPartKind.ToolCall, ChatPartState.Done, "",
                        Tool: call with { RequiresApproval = requiresApproval }));
                }
                if (delta.Text is not { Length: > 0 } chunk)
                    continue;

                text.Append(chunk);
                if (!request.Active && !context.Tasks.Continuing)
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
            logger.LogWarning("AI history write failed. ChatId={ChatId} Type={Type} Code={Code}",
                session.Id, ex.GetType().Name, ex.HResult);
            throw new ChatException(ChatError.Storage);
        }
    }
}
