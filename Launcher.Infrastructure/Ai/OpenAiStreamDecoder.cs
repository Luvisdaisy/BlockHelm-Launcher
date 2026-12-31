/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text;
using System.Text.Json;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;

namespace Launcher.Infrastructure.Ai;

internal sealed class OpenAiStreamDecoder(bool captureReasoning = false)
{
    private sealed class PendingCall
    {
        internal string Id = string.Empty;
        internal string Name = string.Empty;
        internal readonly StringBuilder Arguments = new();
    }

    private readonly SortedDictionary<int, PendingCall> calls = [];
    private readonly StringBuilder reasoning = new();
    private string? finish;
    private bool thinking;

    public bool Finished => finish is not null;
    internal string ReasoningContent => reasoning.ToString();

    public LlmDelta? Read(string payload, bool streaming = true)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error))
                throw new ChatException(ErrorFor(error));

            var usage = root.TryGetProperty("usage", out var counters)
                ? ReadUsage(counters, "prompt_tokens", "completion_tokens") : null;
            var usageOnly = usage is null ? null : new LlmDelta(Usage: usage);
            if (!root.TryGetProperty("choices", out var choices) && usage is null)
                throw new ChatException(ChatError.InvalidResponse);
            if (choices.ValueKind == JsonValueKind.Undefined || choices.GetArrayLength() == 0)
                return usageOnly;

            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                finish = reason.GetString();
            if (!choice.TryGetProperty(streaming ? "delta" : "message", out var delta) || delta.ValueKind != JsonValueKind.Object)
                return usageOnly;

            if (delta.TryGetProperty("tool_calls", out var chunks) && chunks.ValueKind == JsonValueKind.Array)
                foreach (var chunk in chunks.EnumerateArray())
                    Append(chunk, streaming ? chunk.GetProperty("index").GetInt32() : calls.Count);

            // DeepSeek requires reasoning_content on subsequent tool-enabled requests.
            // Keep it separate from user-visible text and never log or persist it.
            var hasReasoning = HasText(delta, "reasoning_content") || HasText(delta, "reasoning");
            if (captureReasoning && delta.TryGetProperty("reasoning_content", out var content)
                && content.ValueKind == JsonValueKind.String)
                reasoning.Append(content.GetString());
            var signal = !thinking && hasReasoning;
            if (signal)
                thinking = true;
            if (delta.TryGetProperty("content", out var text) && text.GetString() is { Length: > 0 } value)
                return new(Text: value, Reasoning: signal, Usage: usage);

            if (signal)
            {
                return new(Reasoning: true, Usage: usage);
            }
            return usageOnly;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new ChatException(ChatError.InvalidResponse);
        }
    }

    internal static TokenUsage? ReadUsage(JsonElement counters, string inputName, string outputName)
    {
        int? Count(string name) => counters.ValueKind == JsonValueKind.Object
            && counters.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var count) && count >= 0 ? count : null;

        var input = Count(inputName);
        var output = Count(outputName);
        long? total = Count("total_tokens") ?? ((long?)input + output);
        return total is { } count ? new(input, output, count) : null;
    }

    internal sealed record ProviderFailure(ChatError Error, string? Code, string? Type, string? Message);

    internal static ProviderFailure? ReadFailure(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            if (document.RootElement.TryGetProperty("error", out var error))
                return ParseFailure(error);
            if (document.RootElement.TryGetProperty("message", out _) ||
                document.RootElement.TryGetProperty("code", out _) ||
                document.RootElement.TryGetProperty("type", out _))
                return ParseFailure(document.RootElement);
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static ChatError ErrorFor(JsonElement error)
    {
        if (error.ValueKind == JsonValueKind.String)
            return ErrorFor(null, null, error.GetString());
        if (error.ValueKind != JsonValueKind.Object)
            return ChatError.InvalidResponse;
        return ErrorFor(Text(error, "code"), Text(error, "type"), Text(error, "message"));
    }

    internal static ChatError ErrorFor(string? code, string? type, string? message)
    {
        if (MentionsContext(code) || MentionsContext(type) || MentionsContext(message))
            return ChatError.ContextLimit;
        if (Matches(code, type, "401", "403", "invalid_api_key", "authentication_error"))
            return ChatError.Authentication;
        if (Matches(code, type, "429", "rate_limit_exceeded", "rate_limit_error"))
            return ChatError.RateLimited;
        if (Matches(code, type, "404", "model_not_found"))
            return ChatError.Model;
        return ChatError.InvalidResponse;
    }

    private static ProviderFailure ParseFailure(JsonElement error)
    {
        if (error.ValueKind == JsonValueKind.String)
        {
            var message = error.GetString();
            return new(ErrorFor(null, null, message), null, null, message);
        }
        if (error.ValueKind != JsonValueKind.Object)
            return new(ChatError.InvalidResponse, null, null, null);
        var code = Text(error, "code");
        var type = Text(error, "type");
        var detail = Text(error, "message");
        return new(ErrorFor(code, type, detail), code, type, detail);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null
            } : null;

    private static bool Matches(string? code, string? type, params string[] expected) =>
        expected.Any(value => string.Equals(code, value, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, value, StringComparison.OrdinalIgnoreCase));

    private static bool MentionsContext(string? text) => text is not null &&
        (text.Contains("context_length", StringComparison.OrdinalIgnoreCase)
            || text.Contains("context length", StringComparison.OrdinalIgnoreCase)
            || text.Contains("maximum context", StringComparison.OrdinalIgnoreCase)
            || text.Contains("too many tokens", StringComparison.OrdinalIgnoreCase)
            || text.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase)
            || text.Contains("input length exceeds", StringComparison.OrdinalIgnoreCase));

    private static bool HasText(JsonElement delta, string key) =>
        delta.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString()?.Length > 0;

    private void Append(JsonElement chunk, int index)
    {
        if (index is < 0 or >= 32)
            throw new ChatException(ChatError.InvalidResponse);
        if (!calls.TryGetValue(index, out var call))
            calls[index] = call = new PendingCall();

        if (chunk.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } key)
        {
            if (call.Id.Length > 0 && call.Id != key)
                throw new ChatException(ChatError.InvalidResponse);
            call.Id = key;
        }
        if (chunk.TryGetProperty("function", out var function))
        {
            if (function.TryGetProperty("name", out var name))
                call.Name += name.GetString();
            if (function.TryGetProperty("arguments", out var args))
                call.Arguments.Append(args.ValueKind == JsonValueKind.Object ? args.GetRawText() : args.GetString());
        }
        if (call.Id.Length > 256 || call.Name.Length > 96 || call.Arguments.Length > 16384)
            throw new ChatException(ChatError.InvalidResponse);
    }

    public IReadOnlyList<ToolExecution> Complete()
    {
        // Never dispatch writes from truncated streams, even when the buffered JSON happens to be valid.
        if (finish == "length")
            throw new ChatException(ChatError.OutputLimit);
        if (finish is not (null or "tool_calls" or "stop") || (finish == "tool_calls" && calls.Count == 0)
            || (calls.Count > 0 && !Finished) || calls.Values.Any(c => string.IsNullOrWhiteSpace(c.Name)
                || string.IsNullOrWhiteSpace(c.Id)) || calls.Values.Select(c => c.Id).Distinct().Count() != calls.Count)
            throw new ChatException(ChatError.InvalidResponse);

        return calls.Values.Select(c => new ToolExecution(c.Id, c.Name, false,
            c.Arguments.Length == 0 ? "{}" : c.Arguments.ToString())).ToArray();
    }
}
