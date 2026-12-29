/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

public interface IAgentLoop
{
    Task RunAsync(ChatSession session, ChatConfiguration configuration, string prompt,
        Action<AgentEvent> publish, CancellationToken cancellationToken);
    bool Decide(Guid messageId, ApprovalDecision decision);
}

public interface IChatSessionStore
{
    Task<IReadOnlyList<ChatSessionSummary>> ListAsync(CancellationToken cancellationToken = default);
    Task<ChatSession> LoadAsync(Guid id, CancellationToken cancellationToken = default);
    Task AppendAsync(Guid sessionId, ChatMessage message, CancellationToken cancellationToken);
}

public sealed record LlmRequest(string SystemPrompt, IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<AgentToolDefinition> Tools);

public sealed record LlmDelta(string? Text = null, bool Reasoning = false, ToolExecution? Call = null);

public interface ILlmClient
{
    IAsyncEnumerable<LlmDelta> StreamAsync(ChatConfiguration configuration,
        LlmRequest request, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> ListModelsAsync(string baseUrl, string? apiKey, CancellationToken cancellationToken);
}

public sealed class ChatException(ChatError error) : Exception(error.ToString())
{
    public ChatError Error { get; } = error;
}

// Secrets never flow back to the UI. A null key means reuse only for the same endpoint.
public sealed record ChatConfiguration(string BaseUrl, string Model, bool HasApiKey);

public interface IChatConfigurationStore
{
    Task<ChatConfiguration?> LoadAsync(CancellationToken cancellationToken = default);
    Task<ChatConfiguration> SaveAsync(string baseUrl, string model, string? apiKey,
        CancellationToken cancellationToken = default);
}

public sealed record AgentToolDefinition(string Name, string Description, JsonElement Parameters);
public sealed record ToolProgress(ToolStage Stage, double? Percent = null);
public sealed record ToolEffect(string Instance, IReadOnlyList<string> Installed, bool Removed = false);
public sealed record ToolResult(string Content, string? ErrorCode = null, ToolEffect? Effect = null)
{
    public static ToolResult Success(object data, ToolEffect? effect = null) =>
        new(JsonSerializer.Serialize(data, AgentPrompt.Json), Effect: effect);

    public static ToolResult Failure(string code) => new(JsonSerializer.Serialize(new { error = code }), code);
}

public interface IAgentTool
{
    string Name { get; }
    string Description { get; }
    JsonElement Parameters { get; }
    bool RequiresApproval { get; }
    ToolPreview? Preview(JsonElement args, AgentToolContext context) => null;
    Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
        IProgress<ToolProgress> progress, CancellationToken cancellationToken);
}

public interface IAgentToolRegistry
{
    IReadOnlyDictionary<string, IAgentTool> Tools { get; }
    IReadOnlyList<AgentToolDefinition> Definitions { get; }
}

public sealed class AgentToolRegistry(IEnumerable<IAgentTool> tools) : IAgentToolRegistry
{
    public IReadOnlyDictionary<string, IAgentTool> Tools { get; } =
        tools.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
    public IReadOnlyList<AgentToolDefinition> Definitions { get; } = tools
        .Select(tool => new AgentToolDefinition(tool.Name, tool.Description, tool.Parameters)).ToArray();
}

public sealed record AgentAuditEntry(Guid SessionId, Guid MessageId, string CallId, string ToolName,
    string Risk, string ArgumentSummary, ApprovalDecision Decision, DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt, ToolStage Status, string? ErrorCode, ToolEffect? Effect);

public interface IAgentAuditLogger
{
    Task AppendAsync(AgentAuditEntry entry);
}
