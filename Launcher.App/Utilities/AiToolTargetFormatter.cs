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
        var target = execution.RequiresApproval ? WriteTarget(preview, needsApproval) : preview.Mod ?? preview.InstanceName;
        if (needsApproval && preview.PlannedMods is { Length: > 0 } mods)
            target += Environment.NewLine + string.Join(Strings.Ai_ToolStepSeparator, mods);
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
            "get_instance_mods" or "create_instance" or "install_mod" => "instanceName",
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
