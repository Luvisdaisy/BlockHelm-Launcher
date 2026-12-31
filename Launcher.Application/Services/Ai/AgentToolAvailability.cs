/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using System.Text.Json.Nodes;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

internal static class AgentToolAvailability
{
    internal static IReadOnlyList<AgentToolDefinition> ForBatch(AgentToolContext context,
        IAgentToolRegistry registry, IReadOnlyList<ChatPart> calls, IReadOnlyList<AgentToolDefinition> offered)
    {
        // A retry must be based on the new observation, never on a queued write.
        if (context.RepairState.Cycle is not null && calls.Count > 1)
            offered = offered.Where(t => !registry.Tools[t.Name].RequiresApproval).ToArray();
        if (context.RepairState.Cycle is null && calls.Any(p => p.Tool?.Name == "analyze_error_text"))
            offered = offered.Where(t => t.Name == "analyze_error_text").ToArray();
        return offered;
    }

    internal static IReadOnlyList<AgentToolDefinition> Select(AgentToolContext context, IReadOnlyList<AgentToolDefinition> tools)
    {
        var available = SelectCore(context, tools);
        var restricted = context.Tasks.Restrict(available);
        if (context.LinkedInstance is not { } linked)
            return restricted;
        // Advertise the same target that the executor checks. Never modify the registry schema.
        return restricted.Select(tool =>
        {
            var schema = JsonNode.Parse(tool.Parameters.GetRawText())!;
            if (schema["properties"]?["instanceName"] is not JsonObject name)
                return tool;
            name["enum"] = new JsonArray(linked.InstanceName);
            return tool with { Parameters = JsonSerializer.SerializeToElement(schema) };
        }).ToArray();
    }

    private static IReadOnlyList<AgentToolDefinition> SelectCore(AgentToolContext context, IReadOnlyList<AgentToolDefinition> tools)
    {
        if (context.ToolsDisabled)
            return [];
        if (context.RepairState.Cycle is { } cycle)
            return tools.Where(t => cycle.Permits(t.Name, context)).ToArray();
        if (context.Maintenance.Requested)
            return tools.Where(t => context.Maintenance.Permits(t.Name, context)).ToArray();
        if (context.Build.Created is not null)
        {
            var next = context.Build.Installed.Count < context.Build.Plan.Count ? "install_mod" : "get_instance_mods";
            return tools.Where(t => t.Name == next).Select(tool =>
            {
                // Narrow the advertised schema without mutating the shared registry.
                var schema = JsonNode.Parse(tool.Parameters.GetRawText())!;
                var properties = schema["properties"]!;
                properties["instanceName"]!["enum"] = new JsonArray(context.Build.Created.Name);
                if (next == "install_mod")
                    properties["versionId"]!["enum"] = JsonSerializer.SerializeToNode(context.Build.RemainingVersionIds);
                return tool with { Parameters = JsonSerializer.SerializeToElement(schema) };
            }).ToArray();
        }
        if (context.Build.PlanFollowUp && !context.Build.Request.AdviceOnly)
            return tools.Where(t => t.Name == (context.Instances is null ? "list_instances" : "create_instance")).ToArray();
        if (context.LaunchState.Intent is { } intent)
            return tools.Where(t => t.Name == "launch_instance" ||
                t.Name == "authorize_launch_option" && intent.Configured != intent.Approved).ToArray();
        if (context.LaunchState.Launch is { } launch)
            return tools.Where(t => t.Name is "read_launch_diagnostics" or "list_instances" || launch.State == "failed" && t.Name == launch.Failure?.Repair).ToArray();
        if (context.Inspection is not null)
            return tools.Where(t => t.Name is "set_instance_memory" or "set_instance_java" or "check_mod_updates"
                or "inspect_launch" or "get_instance_mods" || t.Name == "update_mod" && context.Updates.Count != 0).ToArray();
        if (context.Build.RecommendationsLoaded)
            tools = tools.Where(t => t.Name != "get_mod_recommendations").ToArray();
        if (context.LinkedInstance is not null)
            return tools.Where(t => t.Name is "list_instances" or "inspect_instance" or "inspect_launch" or
                "read_launch_diagnostics" or "analyze_error_text" or "get_mod_recommendations" ||
                t.Name == "get_instance_mods" && context.Instances is not null).ToArray();
        if (context.Build.RecoveringVersions)
        {
            if (context.Build.RecoverySteps >= AgentBuildState.MaxRecoverySteps)
                return [];
            // Retry a partial search or replace an incompatible, unpinned loader.
            var unfinished = context.Build.PendingIssue!.StartsWith("api_search_pending\n", StringComparison.Ordinal);
            return tools.Where(t => t.Name == "get_loader_versions" ||
                (unfinished || context.Build.CanReselectLoader) && t.Name == "resolve_target_versions").ToArray();
        }
        return tools.Where(t => t.Name switch
        {
            "list_minecraft_versions" or "get_loader_versions" or "resolve_target_versions" or "list_instances" => true,
            "get_mod_recommendations" => true,
            "read_launch_diagnostics" or "analyze_error_text" => !context.Build.Request.Active,
            "inspect_instance" or "inspect_launch" or "get_instance_mods" =>
                !context.Build.Request.Active && context.Instances is not null,
            "search_mods" => context.Build.Target is { LoaderKind: not LoaderKind.Vanilla },
            "get_mod_versions" => context.Build.Projects.Count > 0,
            "prepare_instance" => context.Build.Target is not null && !context.Build.Discovery.ResolutionFailed,
            "create_instance" => !context.Build.Request.AdviceOnly && context.Build.Target is not null &&
                context.Instances is not null && !context.Build.Discovery.ResolutionFailed,
            _ => false
        }).Select(tool => ConstrainDraft(tool, context.Build.Discovery.Draft)).ToArray();
    }

    private static AgentToolDefinition ConstrainDraft(AgentToolDefinition tool, InstancePlan? draft)
    {
        if (tool.Name != "create_instance")
            return tool;
        var schema = JsonNode.Parse(tool.Parameters.GetRawText())!;
        var properties = schema["properties"]!.AsObject();
        if (draft is null)
            properties.Remove("planId");
        else
            properties["planId"]!["enum"] = new JsonArray(draft.PlanId.ToString());
        return tool with { Parameters = JsonSerializer.SerializeToElement(schema) };
    }
}
