/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Launcher.Application.Services;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;
using Launcher.Infrastructure.Minecraft;
using Launcher.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Ai;

public sealed class RepairBackupCleanupService : IRepairBackupCleanupService
{
    private static readonly TimeSpan TimestampTolerance = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan GrantLifetime = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions AuditOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) }
    };

    private readonly LauncherPathProvider paths;
    private readonly IChatSessionStore sessions;
    private readonly IGameInstanceService instances;
    private readonly ISettingsService settingsService;
    private readonly InstanceActivityCoordinator activity;
    private readonly ILogger<RepairBackupCleanupService> logger;
    private readonly Action<string> recycle;
    private readonly ConcurrentDictionary<Guid, Grant> grants = new();

    public RepairBackupCleanupService(LauncherPathProvider paths, IChatSessionStore sessions,
        IGameInstanceService instances, ISettingsService settingsService, InstanceActivityCoordinator activity,
        ILogger<RepairBackupCleanupService> logger)
        : this(paths, sessions, instances, settingsService, activity, logger, StrictWindowsRecycleBin.MoveFile) { }

    internal RepairBackupCleanupService(LauncherPathProvider paths, IChatSessionStore sessions,
        IGameInstanceService instances, ISettingsService settingsService, InstanceActivityCoordinator activity,
        ILogger<RepairBackupCleanupService> logger, Action<string> recycle)
    {
        this.paths = paths;
        this.sessions = sessions;
        this.instances = instances;
        this.settingsService = settingsService;
        this.activity = activity;
        this.logger = logger;
        this.recycle = recycle;
    }

    private sealed record Grant(Guid SessionId, string Root, string InstanceName, string VersionName,
        string MinecraftDirectory, DateTimeOffset InstanceCreatedAt, string FileName, string Hash,
        long Size, DateTimeOffset AuditEnd, DateTimeOffset Expires);
    private sealed record Audit(Guid SessionId, Guid MessageId, string CallId, string ToolName,
        string Risk, ApprovalDecision Decision, DateTimeOffset? EndedAt, ToolStage Status,
        string? ErrorCode, AuditEffect? Effect);
    private sealed record AuditEffect(string Instance, string[] Installed);

    public async Task<IReadOnlyList<RepairBackupCandidate>> PrepareAsync(Guid sessionId, GameInstance instance,
        LauncherSettings settings, CancellationToken ct)
    {
        if (sessionId == Guid.Empty) return [];
        var (current, prefs) = await CurrentAsync(instance, settings, ct).ConfigureAwait(false);
        var root = ValidateRoot(current, prefs);
        var evidence = await EvidenceAsync(sessionId, current.Name, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in grants)
            if (pair.Value.Expires <= now) grants.TryRemove(pair.Key, out _);

        var result = new List<RepairBackupCandidate>();
        foreach (var (fileName, ended) in evidence)
        {
            ct.ThrowIfCancellationRequested();
            if (result.Count >= 64 || current.CreatedAt > ended + TimestampTolerance) continue;
            var path = BackupPath(root, fileName);
            var snapshot = await SnapshotAsync(path, ended, ct).ConfigureAwait(false);
            if (snapshot is null) continue;
            var id = Guid.NewGuid();
            grants[id] = new(sessionId, root, current.Name, current.VersionName, prefs.MinecraftDirectory,
                current.CreatedAt, fileName, snapshot.Value.Hash, snapshot.Value.Size, ended, now + GrantLifetime);
            result.Add(new(id, fileName + ".removed", snapshot.Value.Size));
        }
        return result;
    }

    public async Task RecycleAsync(Guid sessionId, GameInstance instance, LauncherSettings settings,
        Guid candidateId, CancellationToken ct)
    {
        if (!grants.TryRemove(candidateId, out var grant) || grant.SessionId != sessionId ||
            grant.Expires <= DateTimeOffset.UtcNow)
            throw new InvalidDataException("Repair backup approval expired or does not match.");

        using var lease = activity.EnterCleanup(grant.Root);
        var (current, prefs) = await CurrentAsync(instance, settings, ct).ConfigureAwait(false);
        var root = ValidateRoot(current, prefs);
        if (!Same(root, grant.Root) || current.Name != grant.InstanceName ||
            current.VersionName != grant.VersionName || current.CreatedAt != grant.InstanceCreatedAt ||
            !Same(prefs.MinecraftDirectory, grant.MinecraftDirectory))
            throw new InvalidDataException("Repair instance changed.");

        var evidence = await EvidenceAsync(sessionId, current.Name, ct).ConfigureAwait(false);
        if (!evidence.TryGetValue(grant.FileName, out var ended) || ended != grant.AuditEnd)
            throw new InvalidDataException("Repair backup evidence changed.");

        var path = BackupPath(root, grant.FileName);
        var snapshot = await SnapshotAsync(path, ended, ct).ConfigureAwait(false);
        if (snapshot is null || snapshot.Value.Size != grant.Size || snapshot.Value.Hash != grant.Hash)
            throw new InvalidDataException("Repair backup changed.");

        ct.ThrowIfCancellationRequested();
        // Keep the verified file open while the shell recycles its original path.
        // Delete sharing is required for the shell move; writes remain blocked.
        await using var locked = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var lockedHash = Convert.ToHexString(await SHA256.HashDataAsync(locked, ct).ConfigureAwait(false));
        if (locked.Length != grant.Size || lockedHash != grant.Hash)
            throw new InvalidDataException("Repair backup changed.");
        MinecraftPathGuard.EnsureSafeFileDestination(path, root, "Repair backup");
        ct.ThrowIfCancellationRequested();
        logger.LogInformation("Recycling repair backup. Session={Session} Size={Size}", sessionId, grant.Size);
        try
        {
            recycle(path);
            if (File.Exists(path)) throw new IOException("Repair backup was not recycled.");
            logger.LogInformation("Repair backup recycled. Session={Session}", sessionId);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Repair backup recycling failed. Session={Session} Type={Type}",
                sessionId, ex.GetType().Name);
            throw;
        }
    }
    private async Task<(GameInstance, LauncherSettings)> CurrentAsync(GameInstance requested,
        LauncherSettings requestedSettings, CancellationToken ct)
    {
        var prefs = await settingsService.LoadAsync(ct).ConfigureAwait(false);
        if (!Same(prefs.MinecraftDirectory, requestedSettings.MinecraftDirectory))
            throw new InvalidDataException("Minecraft directory changed.");
        var all = await instances.GetStoredInstancesAsync(prefs, ct).ConfigureAwait(false);
        var matches = all.Where(i => Same(i.InstanceDirectory, requested.InstanceDirectory) &&
            i.Name == requested.Name && i.VersionName == requested.VersionName).ToArray();
        if (matches.Length != 1) throw new InvalidDataException("Repair instance changed.");
        return (matches[0], prefs);
    }

    private static string ValidateRoot(GameInstance instance, LauncherSettings settings)
    {
        var version = string.IsNullOrWhiteSpace(instance.VersionName) ? instance.MinecraftVersion : instance.VersionName;
        if (!VersionDirectoryName.IsSafeDirectoryName(version) || !Path.IsPathFullyQualified(settings.MinecraftDirectory) ||
            !Path.IsPathFullyQualified(instance.InstanceDirectory) ||
            !Same(Path.Combine(settings.MinecraftDirectory, "versions", version), instance.InstanceDirectory) ||
            !Directory.Exists(instance.InstanceDirectory))
            throw new InvalidDataException("Invalid repair instance.");
        MinecraftPathGuard.EnsureNoReparsePoints(settings.MinecraftDirectory, instance.InstanceDirectory, "Repair instance");
        return Path.GetFullPath(instance.InstanceDirectory);
    }

    private static string BackupPath(string root, string fileName)
    {
        if (!VersionDirectoryName.IsSafeDirectoryName(fileName) ||
            !(fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
              fileName.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Invalid repair backup name.");
        return MinecraftPathGuard.EnsureSafeFileDestination(
            Path.Combine(root, "mods", fileName + ".removed"), root, "Repair backup");
    }

    private static bool Same(string left, string right) =>
        !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) &&
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);

    private static async Task<(string Hash, long Size)?> SnapshotAsync(string path, DateTimeOffset ended,
        CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                info.CreationTimeUtc > ended.UtcDateTime + TimestampTolerance ||
                info.LastWriteTimeUtc > ended.UtcDateTime + TimestampTolerance) return null;
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
            return (hash, file.Length);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private async Task<Dictionary<string, DateTimeOffset>> EvidenceAsync(Guid sessionId, string instanceName,
        CancellationToken ct)
    {
        var found = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var aiRoot = paths.AiDataDirectory;
        var sessionPath = Path.Combine(aiRoot, "sessions", sessionId.ToString("N") + ".jsonl");
        var auditDir = Path.Combine(aiRoot, "audit");
        MinecraftPathGuard.EnsureNoReparsePoints(aiRoot, sessionPath, "AI session");
        MinecraftPathGuard.EnsureNoReparsePoints(aiRoot, auditDir, "AI audit");
        if (!File.Exists(sessionPath) || !Directory.Exists(auditDir)) return found;

        var session = await sessions.LoadAsync(sessionId, ct).ConfigureAwait(false);
        var messages = session.Messages.Where(m => m.Role == ChatRole.Tool).ToDictionary(m => m.Id);
        foreach (var path in Directory.EnumerateFiles(auditDir, "audit-*.jsonl"))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (name.Length != 18 || !name.AsSpan(6, 6).ToString().All(char.IsAsciiDigit)) continue;
            MinecraftPathGuard.EnsureNoReparsePoints(aiRoot, path, "AI audit");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (line.Length > 65536) continue;
                Audit? entry;
                try { entry = JsonSerializer.Deserialize<Audit>(line, AuditOptions); }
                catch (JsonException) { continue; }
                if (entry is null || entry.SessionId != sessionId || entry.ToolName != "remove_mod" ||
                    entry.Risk != "write" || entry.Status != ToolStage.Completed || entry.ErrorCode is not null ||
                    entry.Decision is not (ApprovalDecision.Once or ApprovalDecision.Session or ApprovalDecision.ApprovedPlan) ||
                    entry.EndedAt is not { } ended || entry.Effect?.Instance != instanceName ||
                    entry.Effect.Installed is not { Length: 1 } files || !messages.TryGetValue(entry.MessageId, out var message))
                    continue;
                var file = files[0];
                if (string.IsNullOrEmpty(file) || !VersionDirectoryName.IsSafeDirectoryName(file) ||
                    !(file.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                      file.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))) continue;
                var execution = message.Parts.FirstOrDefault(p => p.Kind == ChatPartKind.ToolExecution)?.Tool;
                if (execution is null || execution.CallId != entry.CallId || execution.Name != "remove_mod" ||
                    !execution.RequiresApproval || execution.Stage != ToolStage.Completed ||
                    execution.ErrorCode is not null || execution.Preview?.InstanceName != instanceName ||
                    execution.Preview.Mod != file ||
                    !message.Parts.Any(p => p.Kind == ChatPartKind.Approval &&
                        p.Approval == entry.Decision)) continue;
                if (!found.TryGetValue(file, out var previous) || ended > previous) found[file] = ended;
            }
        }
        return found;
    }
}
