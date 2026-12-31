/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

public interface IInstanceInspectionFormatter
{
    string Format(InstanceInspectionReport report);
}

public sealed record InstanceInspectionReport(string Name, string[] Files, bool HasPlan, string[] Missing,
    string[] Extra, string[] Duplicates, string[] Disabled, string? Loader, string? Minimum, string? ConflictMod);

internal static class BuildInspection
{
    // Resolve "just created" from a completed, verified write. Never infer it from a draft or model text.
    internal static string? Select(ChatSession session, AgentToolContext context)
    {
        var verified = false;
        foreach (var message in session.Messages.Reverse())
        {
            if (message.Role == ChatRole.User)
                verified = false;
            if (message.Role == ChatRole.Assistant && message.Parts.Any(p => p.Kind == ChatPartKind.Verification))
                verified = true;
            if (!verified || message.Role != ChatRole.Tool)
                continue;
            var tool = message.Parts.Select(p => p.Tool).FirstOrDefault(t =>
                t is { Name: "create_instance", Stage: ToolStage.Completed, RequiresApproval: true });
            if (tool?.Preview?.Plan is not { } plan)
                continue;
            if (!PreparedBuild.IsValid(plan) || plan.RootHash != context.Build.InstanceRootHash ||
                context.Instances?.Count(i => i.Name == plan.InstanceName && i.MinecraftVersion == plan.Minecraft &&
                    i.Loader == plan.LoaderKind && i.LoaderVersion == plan.LoaderVersion) != 1)
                return null;
            try
            {
                using var result = JsonDocument.Parse(tool.Result ?? "{}");
                if (result.RootElement.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
                    context.Build.ExpectedInventory = [.. plan.Mods.Select(m => m.FileName),
                        .. files.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.String).Select(f => f.GetString()!)];
            }
            catch (JsonException) { /* Older, truncated tool results cannot establish a complete baseline. */ }
            return plan.InstanceName;
        }
        return null;
    }

    internal static InstanceInspectionReport Compare(AgentBuildState build, GameInstance instance,
        IReadOnlyList<LocalMod> installed, IFabricLoaderRequirements? requirements, CancellationToken ct)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var files = installed.Where(m => m.IsEnabled).Select(m => m.FileName).Order(comparer).ToArray();
        var duplicates = installed.Where(m => m.IsEnabled)
            .GroupBy(m => string.IsNullOrWhiteSpace(m.ModId) ? m.FileName : m.ModId, comparer)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
        var expected = build.ExpectedInventory;
        string? highest = null;
        string? conflict = null;
        if (requirements is not null && instance.Loader == LoaderKind.Fabric)
        {
            foreach (var mod in installed.Where(m => m.IsEnabled))
            {
                ct.ThrowIfCancellationRequested();
                var minimum = requirements.ReadInstalledMinimum(instance, mod);
                if (TargetVersionCatalog.TryCompareLoader(highest ?? instance.LoaderVersion, minimum, out var order) && order < 0)
                {
                    highest = minimum;
                    conflict = mod.FileName;
                }
            }
        }
        return new(instance.Name, files, expected is not null,
            expected?.Except(files, comparer).ToArray() ?? [], expected is null ? [] : files.Except(expected, comparer).ToArray(),
            duplicates, installed.Where(m => !m.IsEnabled).Select(m => m.FileName).ToArray(),
            instance.LoaderVersion, highest, conflict);
    }
}
