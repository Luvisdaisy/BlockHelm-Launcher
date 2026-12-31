/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.App.Resources;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.App.Utilities;

internal static class AiToolTargetFormatter
{
    public static string? Format(ToolExecution execution, bool needsApproval)
    {
        if (execution.Preview is not { } preview)
            return FromArguments(execution);
        if (preview.Plan is { } plan && execution.Name is "prepare_instance" or "create_instance")
        {
            var summary = WriteTarget(new(plan.InstanceName, plan.Minecraft, plan.LoaderVersion, plan.FabricApiVersion,
                LoaderKind: plan.LoaderKind), needsApproval);
            if (!needsApproval)
                return summary;
            if (plan.FabricApiId is not null)
                summary += $" ({plan.FabricApiId})";
            var selected = plan.Mods.IsDefaultOrEmpty ? Strings.Ai_NoPlannedMods :
                string.Join(Environment.NewLine, plan.Mods.Select(m => $"{m.Title} {m.VersionNumber} ({m.ProjectId}/{m.VersionId})"));
            return string.Join(Environment.NewLine, summary, selected,
                string.Format(Strings.Ai_PlanReference, plan.PlanId.ToString("N")[..8], plan.Hash[..Math.Min(12, plan.Hash.Length)]));
        }
        if (execution.Name == "close_game")
            return $"{preview.InstanceName} · {preview.Version}";
        if (execution.Name == "recycle_repair_backup" || preview.EnableMod)
            return $"{preview.InstanceName} · {preview.Mod}";
        if (preview.PreviousValue is { } previous)
        {
            string Setting(string? value) => (execution.Name, value) switch
            {
                ("set_instance_memory", "Auto") => Strings.Settings_MemoryModeAuto,
                ("set_instance_memory", _) => $"{value} MB",
                ("set_instance_java", "Manual") => Strings.Settings_JavaSelectionManual,
                ("set_instance_java", "Auto") => Strings.Settings_JavaSelectionAuto,
                _ => value ?? ""
            };
            var title = preview.Mod is null ? preview.InstanceName : $"{preview.InstanceName} · {preview.Mod}";
            return $"{title} · {Setting(previous)} → {Setting(preview.Version)}";
        }
        if (preview.LaunchOptions is not null || execution.Name is "repair_game_files" or "install_required_java")
        {
            var summary = WriteTarget(preview, false);
            if (execution.Name == "repair_game_files")
                return summary + Environment.NewLine + string.Format(Strings.Ai_FileCount, preview.Version);
            if (execution.Name == "install_required_java")
                return $"{summary} · Java {preview.Version}";
            if (preview.LaunchOptions?.HasFlag(LaunchExtras.PreLaunchCommand) == true)
                summary += Environment.NewLine + Strings.Ai_PreCommand;
            if (preview.LaunchOptions?.HasFlag(LaunchExtras.PostExitCommand) == true)
                summary += Environment.NewLine + Strings.Ai_PostCommand;
            if (preview.LaunchOptions?.HasFlag(LaunchExtras.AutoRepair) == true)
                summary += Environment.NewLine + Strings.Ai_AutoRepair;
            return summary;
        }
        var target = execution.RequiresApproval ? WriteTarget(preview, needsApproval) : preview.Mod ?? preview.InstanceName;
        if (needsApproval && preview.PlannedMods is { } mods)
            target += Environment.NewLine + (mods.Length == 0 ? Strings.Ai_NoPlannedMods : string.Join(Environment.NewLine, mods));
        return target;
    }

    private static string WriteTarget(ToolPreview p, bool needsApproval)
    {
        if (!string.IsNullOrWhiteSpace(p.Mod))
            return needsApproval
                ? string.Format(Strings.Ai_ModPreview, p.InstanceName, p.Mod, p.Version,
                    p.Size is long size ? string.Format(Strings.Ai_ByteSize, size) : Strings.Ai_UnknownSize)
                : string.Format(Strings.Ai_ModTarget, p.InstanceName, p.Mod, p.Version);
        if (string.IsNullOrWhiteSpace(p.Minecraft))
            return p.InstanceName;
        // Older sessions stored the Fabric loader version without a loader kind.
        var loader = LoaderDisplayNameProvider.GetDisplayName(p.LoaderKind ?? LoaderKind.Fabric);
        if (!string.IsNullOrWhiteSpace(p.Loader))
            loader += " " + p.Loader;
        var summary = string.Format(Strings.Ai_CreatePreview, p.InstanceName, p.Minecraft, loader);
        if (needsApproval && p.LoaderKind == LoaderKind.Fabric && string.IsNullOrWhiteSpace(p.FabricApi))
            return string.Format(Strings.Ai_ApiPreview, summary, Strings.Ai_ApiDisabled);
        return string.IsNullOrWhiteSpace(p.FabricApi)
            ? summary : string.Format(Strings.Ai_ApiPreview, summary, p.FabricApi);
    }

    // Early events and older sessions may not include a typed preview. Only
    // known display fields are eligible, never the argument or result payload.
    private static string? FromArguments(ToolExecution execution)
    {
        var field = execution.Name switch
        {
            "search_mods" or "list_minecraft_versions" => "query",
            "get_loader_versions" or "resolve_target_versions" => "minecraftVersion",
            "get_instance_mods" or "prepare_instance" or "create_instance" or "install_mod" => "instanceName",
            "get_mod_versions" => "projectId",
            _ => null
        };
        if (field is null || execution.Arguments is not { Length: > 0 and <= 8192 } args)
            return null;
        try
        {
            using var document = JsonDocument.Parse(args);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(field, out var value)
                || value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 128 } text
                || text.Any(char.IsControl) || SensitiveLogText.Redact(text) != text)
                return null;
            return text.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
