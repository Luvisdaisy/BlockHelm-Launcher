/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;
using Launcher.Infrastructure;
using Launcher.Infrastructure.Ai;
using Launcher.Tests.Fakes;
using Launcher.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed class RepairBackupCleanupTests : TestTempDirectory
{
    private const string FileName = "cloth-config-21.11.153-fabric.jar.disabled";
    private readonly Guid sessionId = Guid.NewGuid();

    private async Task<(RepairBackupCleanupService Service, GameInstance Instance, LauncherSettings Settings,
        string Backup)> CreateAsync(Action<string> recycle, bool approved = true)
    {
        var paths = new LauncherPathProvider(TempRoot, Path.Combine(TempRoot, "appdata"));
        var settings = new LauncherSettings { MinecraftDirectory = Path.Combine(TempRoot, ".minecraft") };
        var root = Path.Combine(settings.MinecraftDirectory, "versions", "Pack");
        Directory.CreateDirectory(Path.Combine(root, "mods"));
        var instance = new GameInstance
        {
            Name = "Pack", VersionName = "Pack", InstanceDirectory = root,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-1)
        };
        var backup = Path.Combine(root, "mods", FileName + ".removed");
        await File.WriteAllTextAsync(backup, "original");
        var store = new JsonlChatSessionStore(paths, NullLogger<JsonlChatSessionStore>.Instance);
        var messageId = Guid.NewGuid();
        var decision = approved ? ApprovalDecision.Once : ApprovalDecision.Rejected;
        var execution = new ToolExecution("call", "remove_mod", true, Stage: ToolStage.Completed,
            Preview: new("Pack", Mod: FileName));
        await store.AppendAsync(sessionId, new ChatMessage(messageId, null, DateTimeOffset.UtcNow, ChatRole.Tool,
        [
            new(ChatPartKind.ToolExecution, ChatPartState.Done, "Removed", Tool: execution),
            new(ChatPartKind.Approval, ChatPartState.Done, "", Approval: decision)
        ]), default);
        var audit = new JsonlAgentAuditLogger(paths, "test");
        var now = DateTimeOffset.UtcNow;
        await audit.AppendAsync(new(sessionId, messageId, "call", "remove_mod", "write", "{}",
            decision, now, now, ToolStage.Completed, null, new("Pack", [FileName])));
        var instances = new FakeGameInstanceService();
        instances.CreatedInstances.Add(instance);
        var service = new RepairBackupCleanupService(paths, store, instances, new TestSettingsService(settings),
            new InstanceActivityCoordinator(), NullLogger<RepairBackupCleanupService>.Instance, recycle);
        return (service, instance, settings, backup);
    }

    [Fact]
    public async Task OnlyApprovedSessionEvidenceCanCreateCandidate()
    {
        var (service, instance, settings, _) = await CreateAsync(_ => throw new Exception(), approved: false);
        Assert.Empty(await service.PrepareAsync(sessionId, instance, settings, default));
        Assert.Empty(await service.PrepareAsync(Guid.NewGuid(), instance, settings, default));
    }

    [Fact]
    public async Task ReplacementAfterApprovalIsRejected()
    {
        var called = false;
        var (service, instance, settings, backup) = await CreateAsync(_ => called = true);
        var candidate = Assert.Single(await service.PrepareAsync(sessionId, instance, settings, default));
        await File.WriteAllTextAsync(backup, "changed!");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.RecycleAsync(sessionId, instance, settings, candidate.Id, default));
        Assert.False(called);
        Assert.Equal("changed!", await File.ReadAllTextAsync(backup));
    }

    [Fact]
    public async Task ChangedInstanceAndLaterFilesAreRejected()
    {
        var called = false;
        var (service, instance, settings, backup) = await CreateAsync(_ => called = true);
        var candidate = Assert.Single(await service.PrepareAsync(sessionId, instance, settings, default));
        instance.CreatedAt = instance.CreatedAt.AddMinutes(1);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.RecycleAsync(sessionId, instance, settings, candidate.Id, default));
        File.SetLastWriteTimeUtc(backup, DateTime.UtcNow.AddMinutes(1));
        Assert.Empty(await service.PrepareAsync(sessionId, instance, settings, default));
        Assert.False(called);
        Assert.True(File.Exists(backup));
    }

    [Fact]
    public async Task FailedRecycleRestoresOriginalAndConsumesApproval()
    {
        var (service, instance, settings, backup) = await CreateAsync(_ => throw new IOException("Unavailable"));
        var candidate = Assert.Single(await service.PrepareAsync(sessionId, instance, settings, default));
        await Assert.ThrowsAsync<IOException>(() => service.RecycleAsync(sessionId, instance, settings, candidate.Id, default));
        Assert.Equal("original", await File.ReadAllTextAsync(backup));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.RecycleAsync(sessionId, instance, settings, candidate.Id, default));
    }

    [Fact]
    public async Task RecyclesOnlyTheApprovedBackup()
    {
        string? destination = null;
        var (service, instance, settings, backup) = await CreateAsync(path => File.Move(path, destination!));
        destination = Path.Combine(TempRoot, "recycled");
        var other = Path.Combine(Path.GetDirectoryName(backup)!, "other.jar.removed");
        await File.WriteAllTextAsync(other, "keep");
        var candidate = Assert.Single(await service.PrepareAsync(sessionId, instance, settings, default));
        Assert.Equal(FileName + ".removed", candidate.FileName);
        await service.RecycleAsync(sessionId, instance, settings, candidate.Id, default);
        Assert.False(File.Exists(backup));
        Assert.Equal("original", await File.ReadAllTextAsync(destination));
        Assert.Equal("keep", await File.ReadAllTextAsync(other));
    }
}
