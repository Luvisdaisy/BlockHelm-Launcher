/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

public sealed class CheckModUpdatesTool(AgentLaunchScope scope, IModService mods, IModUpdateService updates)
    : AgentTool("check_mod_updates", "Check installed mods on the inspected instance. Only use returned updateIds. " +
        "Use offset for more. An available update is not evidence of a performance gain.", false, Integer("offset", 0, 100000))
{
    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        var inspected = context.Inspection ?? throw new ToolException("inspect_instance_first");
        var (instance, _) = await inspected.CheckAsync(scope, cancellationToken);
        var offset = args.TryGetProperty("offset", out var field) ? field.GetInt32() : 0;
        if (offset == 0)
        {
            context.Updates.Clear();
            var installed = await mods.GetModsAsync(instance, cancellationToken);
            var result = await updates.CheckManyAsync(instance, installed, cancellationToken: cancellationToken);
            var paths = installed.ToDictionary(m => m.FullPath, StringComparer.OrdinalIgnoreCase);
            foreach (var item in result.Items)
            {
                if (item.Result is not { Status: ModUpdateCheckStatus.UpdateAvailable, Candidate: { } choice } ||
                    !paths.TryGetValue(choice.LocalFile.FullPath, out var mod) || choice.LocalFile.IsEnabled != mod.IsEnabled ||
                    !Compatible(instance, choice))
                    continue;
                context.Updates.Add($"u{context.Updates.Count + 1}", choice);
            }
            if (result.Items.Count > 0 && result.Items.All(i => i.Result.Status == ModUpdateCheckStatus.Unavailable))
                throw new ToolException("update_check_unavailable");
        }

        return ToolResult.Success(new
        {
            count = context.Updates.Count,
            nextOffset = offset + 8 < context.Updates.Count ? (int?)(offset + 8) : null,
            updates = context.Updates.Skip(offset).Take(8).Select(pair => new
            {
                updateId = pair.Key, source = pair.Value.Source.ToString(), pair.Value.ProjectId,
                pair.Value.CurrentVersionNumber, pair.Value.TargetVersion.FileName, pair.Value.TargetVersion.VersionNumber
            })
        });
    }

    private static bool Compatible(GameInstance instance, ModUpdateCandidate choice)
    {
        var version = choice.TargetVersion;
        return version.Kind == ResourceProjectKind.Mod && version.VersionId.Length != 0 &&
            version.VersionId != choice.CurrentVersionId && version.FileHashes.Count != 0 &&
            version.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) &&
            VersionDirectoryName.IsSafeDirectoryName(version.FileName) &&
            version.GameVersions.Contains(instance.MinecraftVersion, StringComparer.OrdinalIgnoreCase) &&
            version.Loaders.Contains(instance.Loader.ToString(), StringComparer.OrdinalIgnoreCase);
    }
}

public sealed class UpdateModTool(AgentLaunchScope scope, IModUpdateService updates, InstanceActivityCoordinator activity)
    : AgentTool("update_mod", "Ask to update one existing mod to its checked version. Each update has " +
        "its own approval, file transaction and backup. Previous successful updates are retained.", true, Text("updateId"))
{
    public override ToolPreview Preview(JsonElement args, AgentToolContext context)
    {
        if (context.Inspection is not { } inspection || !context.Updates.TryGetValue(Field(args, "updateId"), out var choice))
            throw new ToolException("unknown_update");
        return new(inspection.Instance.Name, Mod: $"{choice.TargetVersion.FileName} ({choice.Source}/{choice.ProjectId})",
            Version: choice.TargetVersion.VersionNumber, PreviousValue: choice.CurrentVersionNumber,
            Size: choice.TargetVersion.ExpectedFileSize);
    }

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken)
    {
        if (context.ConsumeApproval(this) != Preview(args, context))
            throw new ToolException("update_changed");
        var inspected = context.Inspection!;
        using var lease = activity.EnterCleanup(inspected.Instance.InstanceDirectory);
        var (instance, _) = await inspected.CheckAsync(scope, cancellationToken);
        var id = Field(args, "updateId");
        var choice = context.Updates[id];
        context.Updates.Remove(id);
        // The transaction rechecks the source hash and target conflict immediately before
        // publishing. It restores the original file on failure; no instance rollback is installed.
        await updates.UpdateAsync(instance, choice,
            new InlineProgress<LauncherProgress>(p => progress.Report(new(ToolStage.Installing, p.Percent))), cancellationToken);
        return ToolResult.Success(new { choice.ProjectId, choice.TargetVersion.VersionNumber, backupCreated = true },
            new(instance.Name, [choice.TargetVersion.FileName]));
    }
}
