/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

namespace Launcher.Application.Services.Ai;

// Instructions describe the tools offered for this step. They never grant permission.
internal static class AgentSkills
{
    internal static string Describe(IReadOnlyList<AgentToolDefinition> tools)
    {
        if (tools.Count == 0)
            return "";

        var entries = tools.Select(tool => (tool.Name, Metadata: AgentToolMetadataCatalog.Describe(tool.Name))).ToArray();
        var lines = new List<string>
        {
            "本步可用工具（后续步骤可能变化，实际调用仍须通过宿主检查）"
        };
        foreach (var group in entries.GroupBy(entry => entry.Metadata.Domain).OrderBy(group => group.Key))
        {
            lines.Add($"{group.Key} · " + string.Join("；", group.Select(entry =>
                $"{entry.Name} [{entry.Metadata.Capabilities}, {entry.Metadata.Risk}]")));
            var capabilities = group.Aggregate(AgentToolCapability.None, (value, entry) => value | entry.Metadata.Capabilities);
            var instruction = Instructions(group.Key, capabilities);
            if (instruction.Length != 0)
                lines.Add(instruction);
        }
        if (entries.Any(entry => entry.Metadata.Risk is AgentToolRisk.ManagedWrite or AgentToolRisk.ProcessExecution))
            lines.Add("写入和启动必须符合用户当前请求及宿主审批范围。以工具返回的实际效果为准。");
        AddPath("resolve_target_versions", "search_mods", "get_mod_versions", "prepare_instance", "create_instance");
        AddPath("list_instances", "get_instance_mods", "check_mod_updates", "update_mod");
        AddPath("inspect_launch", "authorize_launch_option", "launch_instance", "read_launch_diagnostics");
        return "\n" + string.Join("\n", lines);

        void AddPath(params string[] names)
        {
            var path = names.Where(name => entries.Any(entry => entry.Name == name)).ToArray();
            if (path.Length > 1)
                lines.Add("可用检索路径（按需使用） " + string.Join(" → ", path));
        }
    }

    private static string Instructions(AgentToolDomain domain, AgentToolCapability capabilities) => domain switch
    {
        AgentToolDomain.Versions => "固定版本按精确 ID 或唯一精确版本号核对。目录匹配只证明版本存在。",
        AgentToolDomain.Instances => "先确认目标和用户约束。创建以宿主展示并批准的方案为准。",
        AgentToolDomain.Mods when capabilities.HasFlag(AgentToolCapability.Search) =>
            "按已确认的游戏版本和加载器搜索候选，再查询具体文件版本。候选匹配不证明依赖全部兼容。",
        AgentToolDomain.Mods => "核对实例实际模组、文件版本和更新证据。加载器下限通过仍需检查其他依赖并启动验证。",
        AgentToolDomain.Launch when capabilities.HasFlag(AgentToolCapability.Close) =>
            "仅请求当前会话中已确认的游戏窗口正常退出。请求已发出不代表存档或退出完成。",
        AgentToolDomain.Launch => "先列出实例并检查目标的启动设置，再申请启动。read_launch_diagnostics 只读取本会话实际启动的记录。启动请求、进程运行和游戏成功进入分别报告。",
        AgentToolDomain.Diagnostics => "observed 为本次启动里程碑。process_only 仅进程，window_visible 仅窗口，world_loading 开始加载，world_entered 曾进入本地世界。都不能保证持续正常、仍在世界或联机可用。修复须有独立授权。",
        AgentToolDomain.Repair => "根据最新故障证据选择授权范围内的修复。缺失依赖先核对已禁用文件，优先启用原件，禁止为绕过检查而移除重下。修改后等待验证。",
        AgentToolDomain.Optimization => "先列出实例并检查目标和设备信息，再提出有依据的设置调整。未指定内存值时参考 recommendedMb，遵守 maximumMb。设置成功后仍需实际启动验证性能。",
        _ => ""
    };
}
