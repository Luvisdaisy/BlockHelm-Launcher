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
    Task RunAsync(ChatSession session, ChatConfiguration configuration, string prompt,
        Action<AgentEvent> publish, CancellationToken cancellationToken, AgentInstanceContext? linkedInstance) =>
        RunAsync(session, configuration, prompt, publish, cancellationToken);
    bool Decide(Guid messageId, ApprovalDecision decision);
}

public interface IChatSessionStore
{
    Task<IReadOnlyList<ChatSessionSummary>> ListAsync(CancellationToken cancellationToken = default);
    Task<ChatSession> LoadAsync(Guid id, CancellationToken cancellationToken = default);
    Task RenameAsync(Guid id, string title, CancellationToken cancellationToken = default);
    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
    Task AppendAsync(Guid sessionId, ChatMessage message, CancellationToken cancellationToken);
}

public sealed record LlmRequest(string SystemPrompt, IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<AgentToolDefinition> Tools)
{
    public Guid ReplyId { get; init; }
    public LlmTurnState? TurnState { get; init; }
}

// Protocol state belongs to one RunAsync invocation, never to the durable chat or UI events.
public sealed class LlmTurnState
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<Guid, string> Reasoning { get; } = [];
}

public sealed record LlmDelta(string? Text = null, bool Reasoning = false, ToolExecution? Call = null,
    TokenUsage? Usage = null);

public interface ILlmClient
{
    IAsyncEnumerable<LlmDelta> StreamAsync(ChatConfiguration configuration,
        LlmRequest request, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> ListModelsAsync(string baseUrl, string? apiKey, CancellationToken cancellationToken,
        Guid providerId = default);
}

public sealed class ChatException(ChatError error) : Exception(error.ToString())
{
    public ChatError Error { get; } = error;
}

// Immutable request snapshot. A running turn keeps its endpoint and model across settings changes.
public sealed record ChatConfiguration(string BaseUrl, string Model, bool HasApiKey,
    ChatProvider Provider = ChatProvider.OpenAiCompatible, double? Temperature = null, int? MaxTokens = null,
    Guid ProviderId = default, bool Stream = true, RepairOptions? Repair = null)
{
    // Set by the crash dialog for one new turn only. Never stored in settings or history.
    public bool AnalyzeFailure { get; init; }
    public AgentEnvironment? Environment { get; init; }

    public static ChatConfiguration? Resolve(ChatSettings settings, string? selectedModel = null)
    {
        if (settings.DefaultProvider is not { Enabled: true } provider)
            return null;
        var model = selectedModel ?? provider.DefaultModel;
        if (model is null || !provider.Models.Any(m => m.Enabled && m.Id == model))
            return null;
        var generation = settings.CurrentGeneration;
        return new(provider.BaseUrl, model, provider.HasApiKey, provider.Protocol, generation.Temperature,
            generation.MaxTokens, provider.Id, settings.Stream, settings.Repair);
    }
}

public interface IChatEndpointResolver
{
    string NormalizeUrl(string baseUrl);
    Task<string> ResolveKeyAsync(string baseUrl, string? apiKey, CancellationToken cancellationToken,
        Guid providerId = default);
}

public interface IChatConfigurationStore
{
    Task<ChatSettings> LoadSettingsAsync(CancellationToken cancellationToken = default);

    // A null key retains ciphertext only for the same provider and endpoint. Empty explicitly removes it.
    Task<ChatSettings> SaveSettingsAsync(ChatSettings settings, Guid? keyProviderId = null,
        string? apiKey = null, CancellationToken cancellationToken = default);
}

public sealed record AgentToolDefinition(string Name, string Description, JsonElement Parameters);
public sealed record ToolProgress(ToolStage Stage, double? Percent = null);
public sealed record ToolEffect(string Instance, IReadOnlyList<string> Installed, bool Removed = false);
public sealed record ToolResult(string Content, string? ErrorCode = null, ToolEffect? Effect = null)
{
    public static ToolResult Success(object data, ToolEffect? effect = null) =>
        new(JsonSerializer.Serialize(data, AgentPrompt.Json), Effect: effect);

    public static ToolResult Failure(string code) => new(JsonSerializer.Serialize(new { error = code }), code);

    public static ToolResult Failure(string code, object candidates) =>
        new(JsonSerializer.Serialize(new { error = code, candidates }, AgentPrompt.Json), code);

    public static ToolResult FailureWithDetails(string code, object details) =>
        new(JsonSerializer.Serialize(new { error = code, details }, AgentPrompt.Json), code);
}

public interface IAgentTool
{
    string Name { get; }
    AgentToolMetadata Metadata => AgentToolMetadataCatalog.Describe(Name);
    string Description { get; }
    JsonElement Parameters { get; }
    bool RequiresApproval { get; }
    Task<ToolPreview?> PrepareAsync(JsonElement args, AgentToolContext context, CancellationToken ct);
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

internal static class ChatSessionExtensions
{
    internal static ChatMessage Next(this ChatSession session, ChatRole role, IReadOnlyList<ChatPart> parts) =>
        new(Guid.NewGuid(), session.Messages.LastOrDefault()?.Id, DateTimeOffset.UtcNow, role, parts);
}
