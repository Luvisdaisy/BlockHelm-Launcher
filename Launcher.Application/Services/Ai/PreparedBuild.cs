/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

// The public snapshot is safe to persist. Only the current turn holds its live catalog objects.
internal sealed record PreparedBuild(InstancePlan Snapshot, ImmutableDictionary<string, ModChoice> Choices)
{
    private const string Scope = "new_instance_with_required_dependencies";

    internal static string Digest<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, AgentPrompt.Json)));

    private static PlannedMod Describe(ModChoice c) => new(c.Project.ProjectId, c.Version.VersionId,
        c.Project.Title, c.Version.VersionNumber, c.Version.FileName, Digest(new
        {
            c.Version.ExpectedFileSize, hashes = c.Version.FileHashes.OrderBy(h => h.Algorithm),
            required = c.Version.RequiredDependencies.Select(d => new { d.Project.ProjectId, d.VersionId })
                .OrderBy(d => d.ProjectId).ThenBy(d => d.VersionId)
        }));

    internal static PreparedBuild Create(ResolvedTarget target, string name, ModChoice[] mods, LauncherSettings settings,
        Guid? planId)
    {
        var snapshot = new InstancePlan(planId ?? Guid.NewGuid(), "", target.TargetId, name, target.Minecraft,
            target.LoaderKind, target.LoaderVersion, target.Api?.VersionId, target.Api?.VersionNumber,
            mods.Select(Describe).ToImmutableArray(), Scope, Digest(settings.MinecraftDirectory));
        return new(snapshot with { Hash = Digest(snapshot) },
            mods.ToImmutableDictionary(c => c.Version.VersionId, StringComparer.Ordinal));
    }

    internal static bool IsValid(InstancePlan plan) =>
        plan.PlanId != Guid.Empty && plan.Scope == Scope && !plan.Mods.IsDefault && plan.Mods.Length <= 32 &&
        plan.Mods.All(m => m is not null && !string.IsNullOrWhiteSpace(m.VersionId)) &&
        plan.Hash == Digest(plan with { Hash = "" });

    internal void Validate(InstancePlan expected, ResolvedTarget? target)
    {
        if (expected.PlanId != Snapshot.PlanId || expected.Hash != Snapshot.Hash || !IsValid(expected) ||
            target?.TargetId != Snapshot.TargetId || target.Minecraft != Snapshot.Minecraft ||
            target.LoaderKind != Snapshot.LoaderKind || target.LoaderVersion != Snapshot.LoaderVersion ||
            target.Api?.VersionId != Snapshot.FabricApiId || target.Api?.VersionNumber != Snapshot.FabricApiVersion ||
            Snapshot.Mods.Length != Choices.Count ||
            Snapshot.Mods.Any(m => !Choices.TryGetValue(m.VersionId, out var c) || Describe(c) != m))
            throw new ToolException("plan_changed", new
            {
                expected = expected.PlanId, actual = Snapshot.PlanId,
                targetChanged = expected.TargetId != target?.TargetId, rootChanged = expected.RootHash != Snapshot.RootHash,
                changedVersionIds = expected.Mods.Except(Snapshot.Mods).Select(m => m.VersionId),
                recovery = "prepare_instance"
            });
    }

    internal void CheckScope(LauncherSettings settings)
    {
        if (Snapshot.RootHash != Digest(settings.MinecraftDirectory))
            throw new ToolException("plan_changed", new { rootChanged = true, recovery = "list_instances" });
    }

    internal ToolPreview Preview() => new(Snapshot.InstanceName, Snapshot.Minecraft, Snapshot.LoaderVersion,
        Snapshot.FabricApiVersion, PlannedMods: Snapshot.Mods.Select(m => $"{m.Title} {m.VersionNumber}").ToArray(),
        LoaderKind: Snapshot.LoaderKind, Plan: Snapshot);
}
