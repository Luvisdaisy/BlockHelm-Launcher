/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Launcher.Application.Services;
using Launcher.Application.Services.Ai;

namespace Launcher.Infrastructure.Ai;

public sealed class JsonlAgentAuditLogger(LauncherPathProvider paths, string appVersion) : IAgentAuditLogger
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };
    private readonly SemaphoreSlim writer = new(1, 1);

    public async Task AppendAsync(AgentAuditEntry entry)
    {
        var timestamp = DateTimeOffset.UtcNow;
        var directory = Path.Combine(paths.AiDataDirectory, "audit");
        var path = Path.Combine(directory, $"audit-{timestamp:yyyyMM}.jsonl");
        var line = JsonSerializer.Serialize(new
        {
            timestamp, appVersion, entry.SessionId, entry.MessageId,
            callId = Clean(entry.CallId), toolName = Clean(entry.ToolName), entry.Risk,
            argumentSummary = Clean(entry.ArgumentSummary), entry.Decision,
            entry.StartedAt, entry.EndedAt, entry.Status, entry.ErrorCode,
            effect = entry.Effect is { } effect ? new
            {
                instance = Clean(effect.Instance), installed = effect.Installed.Select(Clean), effect.Removed
            } : null
        }, Options);
        await writer.WaitAsync().ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(directory);
            await File.AppendAllTextAsync(path, line + "\n", new UTF8Encoding(false)).ConfigureAwait(false);
        }
        finally
        {
            writer.Release();
        }
    }

    private static string Clean(string value)
    {
        var safe = SensitiveLogText.Redact(value);
        if (safe.Contains("sk-", StringComparison.OrdinalIgnoreCase))
            return "<redacted>";
        return safe.Length <= 384 ? safe : safe[..384];
    }
}
