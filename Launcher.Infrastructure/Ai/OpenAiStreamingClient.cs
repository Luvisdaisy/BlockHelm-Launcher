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
using Launcher.Application.Services;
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
        await CheckStatusAsync(response, cancellationToken).ConfigureAwait(false);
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

    public async IAsyncEnumerable<LlmDelta> StreamAsync(ChatConfiguration configuration,
        LlmRequest input, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!new ChatGeneration(configuration.Temperature, configuration.MaxTokens).IsValid())
            throw new ChatException(ChatError.Configuration);

        // Retry only until the first observable delta. Never replay a partially delivered turn.
        var disableThinking = false;
        async Task<IAsyncEnumerator<LlmDelta>?> StartAsync()
        {
            var stream = StreamOpenAiAsync(configuration, input, disableThinking, cancellationToken).GetAsyncEnumerator(cancellationToken);
            try
            {
                if (await stream.MoveNextAsync().ConfigureAwait(false))
                    return stream;
            }
            catch (MissingReasoningException) when (!disableThinking)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                // Host queries and restored history have no original reasoning to replay.
                disableThinking = true;
                logger.LogWarning("AI provider rejected missing reasoning. Retrying once with thinking disabled.");
                return await StartAsync().ConfigureAwait(false);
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
        LlmRequest input, bool disableThinking, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(HttpMethod.Post, configuration.BaseUrl, "/chat/completions",
            configuration.HasApiKey ? null : string.Empty, cancellationToken, configuration.ProviderId).ConfigureAwait(false);
        if (configuration.HasApiKey && request.Headers.Authorization is null)
            throw new ChatException(ChatError.Configuration);

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(configuration.Stream ? "text/event-stream" : "application/json"));
        var body = BuildBody(configuration, input);
        if (disableThinking)
            body["thinking"] = new { type = "disabled" };
        request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        var deepSeek = IsDeepSeek(configuration);
        await CheckStatusAsync(response, cancellationToken, deepSeek && !disableThinking && input.Tools.Count > 0)
            .ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var decoder = new OpenAiStreamDecoder(captureReasoning: deepSeek);
        if (!configuration.Stream)
        {
            idle.CancelAfter(TimeSpan.FromMinutes(3));
            var payload = await reader.ReadToEndAsync(idle.Token).ConfigureAwait(false);
            var result = decoder.Read(payload, streaming: false);
            if (!decoder.Finished)
                throw new ChatException(ChatError.InvalidResponse);
            var calls = decoder.Complete();
            SaveReasoning();
            if (result is not null)
                yield return result;
            foreach (var call in calls)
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

        var completedCalls = decoder.Complete();
        SaveReasoning();
        foreach (var call in completedCalls)
            yield return new(Call: call);

        void SaveReasoning()
        {
            if (deepSeek && input.ReplyId != Guid.Empty && input.TurnState is { } state)
                state.Reasoning[input.ReplyId] = decoder.ReasoningContent;
        }
    }

    private static bool IsDeepSeek(ChatConfiguration config) =>
        config.Provider != ChatProvider.Unsloth &&
        (config.Model.StartsWith("deepseek", StringComparison.OrdinalIgnoreCase) ||
         Uri.TryCreate(config.BaseUrl, UriKind.Absolute, out var uri) &&
         (uri.Host.Equals("api.deepseek.com", StringComparison.OrdinalIgnoreCase) ||
          uri.Host.Equals("deepseek.com", StringComparison.OrdinalIgnoreCase)));

    private static Dictionary<string, object> BuildBody(ChatConfiguration config, LlmRequest request)
    {
        var messages = new List<object> { new { role = "system", content = request.SystemPrompt } };
        var includeReasoning = IsDeepSeek(config) && request.Tools.Count > 0;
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
            var reasoning = request.TurnState?.Reasoning.GetValueOrDefault(message.Id) ?? string.Empty;
            if (calls.Length > 0)
                messages.Add(includeReasoning
                    ? new { role = "assistant", content = text, tool_calls = calls, reasoning_content = reasoning }
                    : (object)new { role = "assistant", content = text, tool_calls = calls });
            else if (text.Length > 0)
            {
                if (message.Role == ChatRole.Assistant && includeReasoning)
                    messages.Add(new { role = "assistant", content = text, reasoning_content = reasoning });
                else
                    messages.Add(new { role = message.Role == ChatRole.User ? "user" : "assistant", content = text });
            }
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
        if (config.Provider == ChatProvider.Unsloth)
        {
            // BlockHelm executes its own approval-gated tools. Disable Unsloth's built-in host tools
            // (Python, terminal, web search) so the model cannot run code outside that flow.
            body["enable_tools"] = false;
        }
        return body;
    }

    private async Task<HttpRequestMessage> CreateRequestAsync(HttpMethod method, string url, string path,
        string? apiKey, CancellationToken cancellationToken, Guid providerId)
    {
        var endpoint = endpoints.NormalizeUrl(url);
        var key = await endpoints.ResolveKeyAsync(endpoint, apiKey, cancellationToken, providerId).ConfigureAwait(false);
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

    private sealed class MissingReasoningException : Exception;

    private async Task CheckStatusAsync(HttpResponseMessage response, CancellationToken cancellationToken,
        bool allowThinkingFallback = false)
    {
        if (response.IsSuccessStatusCode)
            return;

        var status = (int)response.StatusCode;
        string? body = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        catch (HttpRequestException)
        {
        }
        catch (IOException)
        {
        }

        var failure = OpenAiStreamDecoder.ReadFailure(body);
        if (allowThinkingFallback && status == 400 && failure?.Message is { } detail &&
            detail.Contains("reasoning_content", StringComparison.OrdinalIgnoreCase) &&
            detail.Contains("must be passed back", StringComparison.OrdinalIgnoreCase))
            throw new MissingReasoningException();
        var transient = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
            or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
        var error = transient
            ? response.StatusCode == HttpStatusCode.TooManyRequests ? ChatError.RateLimited : ChatError.Network
            : ClassifyStatus(status, failure);
        logger.LogWarning(
            "AI request failed. HTTP={StatusCode} Error={Error} ProviderCode={ProviderCode} ProviderType={ProviderType} ProviderMessage={ProviderMessage}",
            status, error, CleanFailureText(failure?.Code, 64), CleanFailureText(failure?.Type, 64),
            CleanFailureText(failure?.Message, 256));

        if (transient)
        {
            var retryAfter = response.Headers.RetryAfter;
            throw new TransientStatus(response.StatusCode == HttpStatusCode.TooManyRequests
                ? ChatError.RateLimited : ChatError.Network, retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow);
        }
        throw new ChatException(error);
    }

    private static ChatError ClassifyStatus(int status, OpenAiStreamDecoder.ProviderFailure? failure)
    {
        if (failure?.Error is ChatError.ContextLimit or ChatError.Authentication or ChatError.RateLimited or ChatError.Model)
            return failure.Error;
        return status switch
        {
            401 or 403 => ChatError.Authentication,
            429 => ChatError.RateLimited,
            400 or 404 => ChatError.Model,
            408 or >= 500 => ChatError.Network,
            _ => failure?.Error == ChatError.InvalidResponse ? ChatError.InvalidResponse : ChatError.Network
        };
    }

    private static string? CleanFailureText(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var redacted = SensitiveLogText.Redact(text.Trim());
        return redacted.Length <= max ? redacted : redacted[..(char.IsHighSurrogate(redacted[max - 1]) ? max - 1 : max)] + "…";
    }

    public void Dispose() => http.Dispose();
}
