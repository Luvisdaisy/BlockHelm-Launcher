/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

namespace Launcher.Application.Services.Ai;

public enum AgentToolDomain
{
    Unknown,
    Versions,
    Instances,
    Mods,
    Launch,
    Diagnostics,
    Repair,
    Optimization
}

[Flags]
public enum AgentToolCapability
{
    None = 0,
    Inspect = 1 << 0,
    Search = 1 << 1,
    Resolve = 1 << 2,
    Plan = 1 << 3,
    Modify = 1 << 4,
    Authorize = 1 << 5,
    Launch = 1 << 6,
    Diagnose = 1 << 7,
    Repair = 1 << 8,
    Close = 1 << 9
}

// Describes potential effects. Approval and execution policies remain separate.
public enum AgentToolRisk
{
    Unknown,
    ReadOnly,
    SessionState,
    ManagedWrite,
    ProcessExecution
}

public sealed record AgentToolMetadata(
    AgentToolDomain Domain, AgentToolCapability Capabilities, AgentToolRisk Risk);

public static class AgentToolMetadataCatalog
{
    private static readonly AgentToolMetadata Unknown =
        new(AgentToolDomain.Unknown, AgentToolCapability.None, AgentToolRisk.Unknown);

    private static readonly IReadOnlyDictionary<string, AgentToolMetadata> Entries = CreateEntries();

    public static AgentToolMetadata Describe(string name) =>
        name is not null && Entries.TryGetValue(name, out var metadata) ? metadata : Unknown;

    private static IReadOnlyDictionary<string, AgentToolMetadata> CreateEntries()
    {
        var entries = new Dictionary<string, AgentToolMetadata>(StringComparer.Ordinal);
        void Add(AgentToolDomain domain, AgentToolCapability capabilities, AgentToolRisk risk, params string[] names)
        {
            var metadata = new AgentToolMetadata(domain, capabilities, risk);
            foreach (var name in names)
                entries.Add(name, metadata);
        }

        Add(AgentToolDomain.Versions, AgentToolCapability.Inspect, AgentToolRisk.ReadOnly,
            "list_minecraft_versions", "get_loader_versions");
        Add(AgentToolDomain.Versions, AgentToolCapability.Resolve, AgentToolRisk.ReadOnly,
            "resolve_target_versions");
        Add(AgentToolDomain.Instances, AgentToolCapability.Inspect, AgentToolRisk.ReadOnly,
            "list_instances");
        Add(AgentToolDomain.Mods, AgentToolCapability.Search, AgentToolRisk.ReadOnly,
            "search_mods", "get_mod_recommendations");
        Add(AgentToolDomain.Mods, AgentToolCapability.Inspect, AgentToolRisk.ReadOnly,
            "get_mod_versions", "get_instance_mods", "check_mod_updates");
        Add(AgentToolDomain.Instances, AgentToolCapability.Plan, AgentToolRisk.SessionState,
            "prepare_instance");
        Add(AgentToolDomain.Instances, AgentToolCapability.Modify | AgentToolCapability.Plan, AgentToolRisk.ManagedWrite,
            "create_instance");
        Add(AgentToolDomain.Mods, AgentToolCapability.Modify, AgentToolRisk.ManagedWrite,
            "install_mod", "update_mod");
        Add(AgentToolDomain.Repair, AgentToolCapability.Modify | AgentToolCapability.Repair, AgentToolRisk.ManagedWrite,
            "disable_mod", "remove_mod", "add_repair_mod", "install_missing_mod", "repair_game_files",
            "install_required_java");
        Add(AgentToolDomain.Launch, AgentToolCapability.Inspect, AgentToolRisk.ReadOnly,
            "inspect_launch");
        Add(AgentToolDomain.Launch, AgentToolCapability.Authorize, AgentToolRisk.SessionState,
            "authorize_launch_option");
        Add(AgentToolDomain.Launch, AgentToolCapability.Launch, AgentToolRisk.ProcessExecution,
            "launch_instance");
        Add(AgentToolDomain.Launch, AgentToolCapability.Close, AgentToolRisk.ProcessExecution, "close_game");
        Add(AgentToolDomain.Mods, AgentToolCapability.Modify, AgentToolRisk.ManagedWrite, "recycle_repair_backup");
        Add(AgentToolDomain.Diagnostics, AgentToolCapability.Diagnose, AgentToolRisk.ReadOnly,
            "analyze_error_text", "read_launch_diagnostics");
        Add(AgentToolDomain.Optimization, AgentToolCapability.Inspect, AgentToolRisk.ReadOnly,
            "inspect_instance");
        Add(AgentToolDomain.Optimization, AgentToolCapability.Modify, AgentToolRisk.ManagedWrite,
            "set_instance_memory", "set_instance_java");
        return entries;
    }
}
