/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models.Ai;
using Microsoft.Extensions.Logging;

namespace Launcher.Application.Services.Ai;

internal sealed record VerifiedBuild(AgentInstanceContext Target, ChatPart Report);

// The live creation grant is the only entry point. Reuse the tool executor for its
// preflight, audit, progress, partial effects and rollback, without another model call.
public sealed class BuildInstanceWorkflow(AgentToolExecutor executor, IAgentToolRegistry registry,
    ILogger<BuildInstanceWorkflow> logger)
{
    internal async Task<VerifiedBuild> CompleteAsync(ChatSession session, AgentToolContext context,
        Func<ChatMessage, Task<ChatSession>> append, Action<AgentEvent> publish, CancellationToken ct)
    {
        var build = context.Build;
        if (context.ToolsDisabled || build.Rollback is null || build.Approved is not { } approved ||
            build.Created?.Name != approved.Snapshot.InstanceName)
            throw new ChatException(ChatError.Unverified);

        var plan = approved.Snapshot;
        logger.LogInformation("AI build started. ChatId={ChatId} PlanId={PlanId} Mods={Count}",
            session.Id, plan.PlanId, plan.Mods.Length);
        // Dictionary enumeration order is not the order shown on the approval card.
        foreach (var mod in plan.Mods)
            await RunStepAsync("install_mod", new { instanceName = plan.InstanceName, versionId = mod.VersionId })
                .ConfigureAwait(false);

        await RunStepAsync("get_instance_mods", new { instanceName = plan.InstanceName }).ConfigureAwait(false);
        if (!build.Verified || build.VerifiedTarget is not { } target)
            throw new ChatException(ChatError.Unverified);

        // Verification and its audit and history entries are durable. Failure to
        // save the subsequent user-facing report must not delete the instance.
        build.Rollback = null;
        logger.LogInformation("AI build verified. ChatId={ChatId} PlanId={PlanId} Files={Count}",
            session.Id, plan.PlanId, build.ExpectedFiles.Count);
        return new(target, new(ChatPartKind.Verification, ChatPartState.Done,
            string.Join(Environment.NewLine, [plan.InstanceName, build.Target!.PlanLine,
                .. plan.Mods.Select(mod => approved.Choices[mod.VersionId].Label), .. build.ExpectedFiles.Order()])));

        async Task RunStepAsync(string name, object arguments)
        {
            ct.ThrowIfCancellationRequested();
            var offered = AgentToolAvailability.Select(context, registry.Definitions);
            if (!offered.Any(t => t.Name == name) || !registry.Tools.TryGetValue(name, out var tool))
                throw new ChatException(ChatError.Unverified);

            var request = new ToolExecution($"host_{Guid.NewGuid():N}", name, tool.RequiresApproval,
                JsonSerializer.Serialize(arguments, AgentPrompt.Json));
            var call = session.Next(ChatRole.Assistant, [new(ChatPartKind.ToolCall, ChatPartState.Done, "", Tool: request)]);
            session = await append(call).ConfigureAwait(false);
            var result = await executor.ExecuteAsync(session, request, context, offered, publish, ct,
                hostBuildStep: true).ConfigureAwait(false);
            session = await append(result).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (result.Parts[0].Error == ChatError.Audit)
                throw new ChatException(ChatError.Audit);
            if (result.Parts[0].Tool?.Stage != ToolStage.Completed)
                throw new ChatException(ChatError.Unverified);
        }
    }
}
