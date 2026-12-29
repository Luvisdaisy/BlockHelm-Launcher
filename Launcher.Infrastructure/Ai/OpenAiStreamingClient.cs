/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;
using Launcher.Infrastructure.Network;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Ai;

public sealed class OpenAiStreamingClient : ILlmClient, IDisposable
{
    private readonly HttpClient http;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly IChatEndpointResolver endpoints;
    private readonly ILogger<OpenAiStreamingClient> logger;

    public OpenAiStreamingClient(IChatEndpointResolver endpoints, ILogger<OpenAiStreamingClient> logger)
        : this(NetworkHttpClientFactory.CreateApiClient(TimeSpan.FromMinutes(3), allowAutoRedirect: false),
            endpoints, logger)
    {
    }

    internal OpenAiStreamingClient(HttpClient http, IChatEndpointResolver endpoints,
        ILogger<OpenAiStreamingClient> logger, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        this.delay = delay ?? Task.Delay;
        this.http = http;
        this.endpoints = endpoints;
        this.logger = logger;
    }

    public Task<IReadOnlyList<string>> ListModelsAsync(string baseUrl, string? apiKey,
        CancellationToken cancellationToken, Guid providerId = default) =>
        RetryAsync(() => ListOnceAsync(baseUrl, apiKey, cancellationToken, providerId), cancellationToken);

    private async Task<IReadOnlyList<string>> ListOnceAsync(string baseUrl, string? apiKey,
        CancellationToken cancellationToken, Guid providerId)
    {
        using var request = await CreateRequestAsync(HttpMethod.Get, baseUrl, "/models", apiKey, cancellationToken, providerId)
            .ConfigureAwait(false);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        CheckStatus(response);
        using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken).ConfigureAwait(false);
        if (doc is null || !doc.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
            throw new ChatException(ChatError.InvalidResponse);

        return data.EnumerateArray()
            .Select(item => item.GetProperty("id").GetString())
            .OfType<string>()
            .Where(model => !string.IsNullOrWhiteSpace(model))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private const int OllamaContextTokens = 16384;

    public async IAsyncEnumerable<LlmDelta> StreamAsync(ChatConfiguration configuration,
        LlmRequest input, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!new ChatGeneration(configuration.Temperature, configuration.MaxTokens).IsValid())
            throw new ChatException(ChatError.Configuration);

        // Retry only until the first observable delta. Never replay a partially delivered turn.
        async Task<IAsyncEnumerator<LlmDelta>?> StartAsync()
        {
            var source = configuration.Provider == ChatProvider.Ollama
                ? StreamOllamaAsync(configuration, input, cancellationToken)
                : StreamOpenAiAsync(configuration, input, cancellationToken);
            var stream = source.GetAsyncEnumerator(cancellationToken);
            try
            {
                if (await stream.MoveNextAsync().ConfigureAwait(false))
                    return stream;
            }
            catch
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            await stream.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        await using var stream = await RetryAsync(StartAsync, cancellationToken).ConfigureAwait(false);
        if (stream is null)
            yield break;
        do
        {
            yield return stream.Current;
        } while (await stream.MoveNextAsync().ConfigureAwait(false));
    }

    private async IAsyncEnumerable<LlmDelta> StreamOpenAiAsync(ChatConfiguration configuration,
        LlmRequest input, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(HttpMethod.Post, configuration.BaseUrl, "/chat/completions",
            configuration.HasApiKey ? null : string.Empty, cancellationToken, configuration.ProviderId).ConfigureAwait(false);
        if (configuration.HasApiKey && request.Headers.Authorization is null)
            throw new ChatException(ChatError.Configuration);

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(configuration.Stream ? "text/event-stream" : "application/json"));
        request.Content = JsonContent.Create(BuildBody(configuration, input));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        CheckStatus(response);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var decoder = new OpenAiStreamDecoder();
        if (!configuration.Stream)
        {
            idle.CancelAfter(TimeSpan.FromMinutes(3));
            var payload = await reader.ReadToEndAsync(idle.Token).ConfigureAwait(false);
            var result = decoder.Read(payload, streaming: false);
            if (!decoder.Finished)
                throw new ChatException(ChatError.InvalidResponse);
            if (result is not null)
                yield return result;
            foreach (var call in decoder.Complete())
                yield return new(Call: call);
            yield break;
        }

        var data = new StringBuilder();
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromMinutes(3));
            var line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false);
            if (line is { Length: > 0 })
            {
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (data.Length > 0)
                        data.Append('\n');
                    data.Append(line.AsSpan(5).TrimStart());
                    if (data.Length > 1024 * 1024)
                        throw new ChatException(ChatError.InvalidResponse);
                }
                continue;
            }

            if (data.Length > 0)
            {
                var payload = data.ToString().Trim();
                data.Clear();
                if (payload == "[DONE]")
                    break;
                if (decoder.Read(payload) is { } delta)
                    yield return delta;
            }

            if (line is null)
            {
                if (!decoder.Finished)
                    throw new ChatException(ChatError.InvalidResponse);
                break;
            }
        }

        foreach (var call in decoder.Complete())
            yield return new(Call: call);
    }

    private async IAsyncEnumerable<LlmDelta> StreamOllamaAsync(ChatConfiguration configuration,
        LlmRequest input, [EnumeratorCancellation] CancellationToken cancellationToken, bool visibleOnly = false)
    {
        using var request = await CreateRequestAsync(HttpMethod.Post, configuration.BaseUrl,
            "/api/chat", configuration.HasApiKey ? null : string.Empty, cancellationToken, configuration.ProviderId).ConfigureAwait(false);
        if (configuration.HasApiKey && request.Headers.Authorization is null)
            throw new ChatException(ChatError.Configuration);

        var body = BuildOllamaBody(configuration, input);
        if (visibleOnly)
            body["think"] = false;
        request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        CheckStatus(response);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var thinking = false;
        var hasText = false;
        var pending = new SortedDictionary<int, PendingOllamaCall>();
        string? finish = null;
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromMinutes(3));
            var line = configuration.Stream
                ? await reader.ReadLineAsync(idle.Token).ConfigureAwait(false)
                : await reader.ReadToEndAsync(idle.Token).ConfigureAwait(false);
            if (line is null || (!configuration.Stream && line.Length == 0))
                break;
            line = line.Trim();
            if (line.Length == 0)
                continue;

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                throw new ChatException(ChatError.InvalidResponse);
            }
            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new ChatException(ChatError.InvalidResponse);
                if (root.TryGetProperty("error", out var error))
                    throw new ChatException(OpenAiStreamDecoder.ErrorFor(error));
                if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
                {
                    if (!thinking && message.TryGetProperty("thinking", out var thinkingText)
                        && thinkingText.ValueKind == JsonValueKind.String && thinkingText.GetString() is { Length: > 0 })
                    {
                        thinking = true;
                        yield return new(Reasoning: true);
                    }
                    if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
                        && content.GetString() is { Length: > 0 } text)
                    {
                        hasText |= !string.IsNullOrWhiteSpace(text);
                        yield return new(Text: text);
                    }
                    if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                        AppendOllamaCalls(calls, pending);
                }
                if (root.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True)
                {
                    if (OpenAiStreamDecoder.ReadUsage(root, "prompt_eval_count", "eval_count") is { } usage)
                        yield return new(Usage: usage);
                    finish = root.TryGetProperty("done_reason", out var reason) && reason.ValueKind == JsonValueKind.String
                        ? reason.GetString() : "stop";
                    break;
                }
            }
        }

        if (finish == "length")
            throw new ChatException(ChatError.OutputLimit);
        if (finish is not ("stop" or "tool_calls"))
            throw new ChatException(ChatError.InvalidResponse);
        if (thinking && !hasText && pending.Count == 0 && !body.ContainsKey("think"))
        {
            // No action or answer was produced. Retry only this generation, never a tool.
            logger.LogInformation("Ollama returned reasoning only. Requesting a visible response.");
            await foreach (var delta in StreamOllamaAsync(configuration, input, cancellationToken, visibleOnly: true)
                .ConfigureAwait(false))
                yield return delta;
            yield break;
        }
        foreach (var pair in pending)
        {
            var call = pair.Value;
            if (string.IsNullOrWhiteSpace(call.Name))
                throw new ChatException(ChatError.InvalidResponse);
            var id = call.Id.Length > 0 ? call.Id : $"call_{pair.Key}_{Guid.NewGuid():N}";
            yield return new(Call: new ToolExecution(id, call.Name, false,
                call.Arguments.Length == 0 ? "{}" : call.Arguments.ToString()));
        }
    }

    private static void AppendOllamaCalls(JsonElement chunks, SortedDictionary<int, PendingOllamaCall> pending)
    {
        var position = 0;
        foreach (var chunk in chunks.EnumerateArray())
        {
            if (chunk.ValueKind != JsonValueKind.Object
                || !chunk.TryGetProperty("function", out var function) || function.ValueKind != JsonValueKind.Object)
                throw new ChatException(ChatError.InvalidResponse);
            var index = position++;
            if (function.TryGetProperty("index", out var rawIndex) && rawIndex.ValueKind == JsonValueKind.Number
                && rawIndex.TryGetInt32(out var parsedIndex))
                index = parsedIndex;
            if (index is < 0 or >= 32)
                throw new ChatException(ChatError.InvalidResponse);
            if (!pending.TryGetValue(index, out var call))
                pending[index] = call = new PendingOllamaCall();
            if (chunk.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                && id.GetString() is { Length: > 0 } idText)
            {
                if (call.Id.Length > 0 && call.Id != idText)
                    throw new ChatException(ChatError.InvalidResponse);
                call.Id = idText;
            }
            if (function.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && name.GetString() is { Length: > 0 } nameText)
                call.Name += nameText;
            if (function.TryGetProperty("arguments", out var args))
            {
                if (args.ValueKind == JsonValueKind.String)
                    call.Arguments.Append(args.GetString());
                else if (args.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    call.Arguments.Append(args.GetRawText());
            }
            if (call.Id.Length > 256 || call.Name.Length > 96 || call.Arguments.Length > 16384)
                throw new ChatException(ChatError.InvalidResponse);
        }
    }

    private static Dictionary<string, object?> BuildOllamaBody(ChatConfiguration config, LlmRequest request)
    {
        var messages = new List<object> { new { role = "system", content = request.SystemPrompt } };
        foreach (var message in request.Messages)
        {
            if (message.Role == ChatRole.Tool)
            {
                var tool = message.Parts.First(p => p.Kind == ChatPartKind.ToolExecution).Tool!;
                messages.Add(new { role = "tool", content = tool.Result ?? string.Empty, tool_name = tool.Name });
                continue;
            }

            var text = string.Concat(message.Parts
                .Where(p => p.Kind == ChatPartKind.Text && p.State == ChatPartState.Done)
                .Select(p => p.Text));
            var calls = message.Parts.Where(p => p.Kind == ChatPartKind.ToolCall && p.Tool is not null).ToArray();
            if (calls.Length > 0)
            {
                messages.Add(new
                {
                    role = "assistant",
                    content = text,
                    tool_calls = calls.Select(p => new
                    {
                        id = p.Tool!.CallId,
                        function = new { name = p.Tool.Name, arguments = OllamaArguments(p.Tool.Arguments) }
                    }).ToArray()
                });
            }
            else if (text.Length > 0)
            {
                messages.Add(new { role = message.Role == ChatRole.User ? "user" : "assistant", content = text });
            }
        }

        var options = new Dictionary<string, object> { ["num_ctx"] = OllamaContextTokens };
        if (config.Temperature is { } temperature)
            options["temperature"] = temperature;
        if (config.MaxTokens is { } limit)
            options["num_predict"] = limit;
        var body = new Dictionary<string, object?>
        {
            ["model"] = config.Model,
            ["messages"] = messages,
            ["stream"] = config.Stream,
            ["options"] = options
        };
        if (request.Tools.Count > 0)
        {
            body["tools"] = request.Tools.Select(tool => new
            {
                type = "function",
                function = new { name = tool.Name, description = tool.Description, parameters = tool.Parameters }
            }).ToArray();
        }
        else if (request.Messages.LastOrDefault()?.Role == ChatRole.Tool)
        {
            // Ask Ollama for visible text when the agent has finished all tool work.
            body["think"] = false;
        }
        return body;
    }

    private static JsonElement OllamaArguments(string arguments)
    {
        try
        {
            using var document = JsonDocument.Parse(arguments);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                return document.RootElement.Clone();
        }
        catch (JsonException)
        {
        }
        return JsonSerializer.SerializeToElement(new Dictionary<string, object>());
    }

    private sealed class PendingOllamaCall
    {
        internal string Id = string.Empty;
        internal string Name = string.Empty;
        internal readonly StringBuilder Arguments = new();
    }

    private static Dictionary<string, object> BuildBody(ChatConfiguration config, LlmRequest request)
    {
        var messages = new List<object> { new { role = "system", content = request.SystemPrompt } };
        foreach (var message in request.Messages)
        {
            if (message.Role == ChatRole.Tool)
            {
                var tool = message.Parts.First(p => p.Kind == ChatPartKind.ToolExecution).Tool!;
                messages.Add(new { role = "tool", tool_call_id = tool.CallId, content = tool.Result });
                continue;
            }

            var text = string.Concat(message.Parts
                .Where(p => p.Kind == ChatPartKind.Text && p.State == ChatPartState.Done)
                .Select(p => p.Text));
            var calls = message.Parts.Where(p => p.Kind == ChatPartKind.ToolCall && p.Tool is not null)
                .Select(p => new
                {
                    id = p.Tool!.CallId, type = "function",
                    function = new { name = p.Tool.Name, arguments = p.Tool.Arguments }
                }).ToArray();
            if (calls.Length > 0)
                messages.Add(new { role = "assistant", content = text, tool_calls = calls });
            else if (text.Length > 0)
                messages.Add(new { role = message.Role == ChatRole.User ? "user" : "assistant", content = text });
        }

        var body = new Dictionary<string, object> { ["model"] = config.Model, ["stream"] = config.Stream, ["messages"] = messages };
        if (config.Stream)
            body["stream_options"] = new { include_usage = true };
        if (config.Temperature is { } temperature)
            body["temperature"] = temperature;
        if (config.MaxTokens is { } limit)
            body["max_tokens"] = limit;
        if (request.Tools.Count > 0)
        {
            body["tools"] = request.Tools.Select(tool => new { type = "function", function = tool });
            body["tool_choice"] = "auto";
        }
        return body;
    }

    private async Task<HttpRequestMessage> CreateRequestAsync(HttpMethod method, string url, string path,
        string? apiKey, CancellationToken cancellationToken, Guid providerId)
    {
        var endpoint = endpoints.NormalizeUrl(url);
        var key = await endpoints.ResolveKeyAsync(endpoint, apiKey, cancellationToken, providerId).ConfigureAwait(false);
        if (path == "/api/chat" && endpoint.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            endpoint = endpoint[..^3];
        var request = new HttpRequestMessage(method, endpoint + path);
        if (key.Length > 0)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    private sealed class TransientStatus(ChatError error, TimeSpan? retryAfter) : Exception
    {
        internal ChatError Error => error;
        internal TimeSpan? RetryAfter => retryAfter;
    }

    private async Task<T> RetryAsync<T>(Func<Task<T>> send, CancellationToken token)
    {
        const int maxRetries = 2;
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return await send().ConfigureAwait(false); }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is
                HttpRequestException or IOException or OperationCanceledException or TransientStatus
                or ChatException { Error: ChatError.RateLimited })
            {
                var status = ex as TransientStatus;
                var error = status?.Error ?? (ex as ChatException)?.Error ?? ChatError.Network;
                var wait = TimeSpan.FromMilliseconds(500 << attempt);
                if (status?.RetryAfter is { } requested && requested > wait)
                    wait = requested;
                // Do not retry earlier than the server allows or keep the UI waiting indefinitely.
                if (attempt >= maxRetries || wait > TimeSpan.FromSeconds(15))
                    throw new ChatException(error);
                logger.LogWarning("AI request retry. Error={Error} Attempt={Attempt} DelayMs={DelayMs}",
                    error, attempt + 1, wait.TotalMilliseconds);
                await delay(wait, token).ConfigureAwait(false);
            }
        }
    }

    private void CheckStatus(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
            return;

        logger.LogWarning("AI request failed. HTTP={StatusCode}", (int)response.StatusCode);
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
            or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
        {
            var retry = response.Headers.RetryAfter;
            throw new TransientStatus(response.StatusCode == HttpStatusCode.TooManyRequests
                ? ChatError.RateLimited : ChatError.Network, retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow);
        }
        throw new ChatException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ChatError.Authentication,
            HttpStatusCode.BadRequest or HttpStatusCode.NotFound => ChatError.Model,
            _ => ChatError.Network
        });
    }

    public void Dispose() => http.Dispose();
}
