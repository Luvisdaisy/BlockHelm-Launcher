/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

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
    private readonly DpapiChatConfigurationStore configurationStore;
    private readonly ILogger<OpenAiStreamingClient> logger;

    public OpenAiStreamingClient(DpapiChatConfigurationStore configurationStore, ILogger<OpenAiStreamingClient> logger)
        : this(NetworkHttpClientFactory.CreateApiClient(TimeSpan.FromMinutes(3), allowAutoRedirect: false),
            configurationStore, logger)
    {
    }

    internal OpenAiStreamingClient(HttpClient http, DpapiChatConfigurationStore configurationStore,
        ILogger<OpenAiStreamingClient> logger)
    {
        this.http = http;
        this.configurationStore = configurationStore;
        this.logger = logger;
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(string baseUrl, string? apiKey,
        CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(HttpMethod.Get, baseUrl, "/models", apiKey, cancellationToken)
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

    public async IAsyncEnumerable<LlmDelta> StreamAsync(ChatConfiguration configuration,
        LlmRequest input, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(HttpMethod.Post, configuration.BaseUrl, "/chat/completions",
            configuration.HasApiKey ? null : string.Empty, cancellationToken).ConfigureAwait(false);
        if (configuration.HasApiKey && request.Headers.Authorization is null)
            throw new ChatException(ChatError.Configuration);

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Content = JsonContent.Create(BuildBody(configuration.Model, input));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        CheckStatus(response);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var data = new StringBuilder();
        var decoder = new OpenAiStreamDecoder();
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

    private static Dictionary<string, object> BuildBody(string model, LlmRequest request)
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

        var body = new Dictionary<string, object> { ["model"] = model, ["stream"] = true, ["messages"] = messages };
        if (request.Tools.Count > 0)
        {
            body["tools"] = request.Tools.Select(tool => new { type = "function", function = tool });
            body["tool_choice"] = "auto";
        }
        return body;
    }

    private async Task<HttpRequestMessage> CreateRequestAsync(HttpMethod method, string url, string path,
        string? apiKey, CancellationToken cancellationToken)
    {
        var endpoint = DpapiChatConfigurationStore.NormalizeUrl(url);
        var key = await configurationStore.ResolveKeyAsync(endpoint, apiKey, cancellationToken).ConfigureAwait(false);
        var request = new HttpRequestMessage(method, endpoint + path);
        if (key.Length > 0)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    private void CheckStatus(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
            return;

        logger.LogWarning("AI request failed. HTTP={StatusCode}", (int)response.StatusCode);
        throw new ChatException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ChatError.Authentication,
            HttpStatusCode.BadRequest or HttpStatusCode.NotFound => ChatError.Model,
            HttpStatusCode.TooManyRequests => ChatError.RateLimited,
            _ => ChatError.Network
        });
    }

    public void Dispose() => http.Dispose();
}
