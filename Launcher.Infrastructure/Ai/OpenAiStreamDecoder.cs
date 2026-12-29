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

internal sealed class OpenAiStreamDecoder
{
    private sealed class PendingCall
    {
        internal string Id = string.Empty;
        internal string Name = string.Empty;
        internal readonly StringBuilder Arguments = new();
    }

    private readonly SortedDictionary<int, PendingCall> calls = [];
    private string? finish;
    private bool thinking;

    public bool Finished => finish is not null;

    public LlmDelta? Read(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out _))
                throw new ChatException(ChatError.InvalidResponse);

            var choices = root.GetProperty("choices");
            if (choices.GetArrayLength() == 0)
                return null;

            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                finish = reason.GetString();
            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                return null;

            if (delta.TryGetProperty("tool_calls", out var chunks) && chunks.ValueKind == JsonValueKind.Array)
                foreach (var chunk in chunks.EnumerateArray())
                    Append(chunk);

            if (delta.TryGetProperty("content", out var text) && text.GetString() is { Length: > 0 } value)
                return new(Text: value);

            // Thinking is a UI signal, never send private reasoning to the transcript, logs or next request.
            if (!thinking && (HasText(delta, "reasoning_content") || HasText(delta, "reasoning")))
            {
                thinking = true;
                return new(Reasoning: true);
            }
            return null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new ChatException(ChatError.InvalidResponse);
        }
    }

    private static bool HasText(JsonElement delta, string key) =>
        delta.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString()?.Length > 0;

    private void Append(JsonElement chunk)
    {
        var index = chunk.GetProperty("index").GetInt32();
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
        if (finish is not (null or "tool_calls" or "stop") || (finish == "tool_calls" && calls.Count == 0)
            || (calls.Count > 0 && !Finished) || calls.Values.Any(c => string.IsNullOrWhiteSpace(c.Name)
                || string.IsNullOrWhiteSpace(c.Id)) || calls.Values.Select(c => c.Id).Distinct().Count() != calls.Count)
            throw new ChatException(ChatError.InvalidResponse);

        return calls.Values.Select(c => new ToolExecution(c.Id, c.Name, false,
            c.Arguments.Length == 0 ? "{}" : c.Arguments.ToString())).ToArray();
    }
}
