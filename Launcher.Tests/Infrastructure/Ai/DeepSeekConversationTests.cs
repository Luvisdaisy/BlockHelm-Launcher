/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Net;
using System.Text.Json;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;
using Launcher.Infrastructure;
using Launcher.Infrastructure.Ai;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed class DeepSeekConversationTests : TestTempDirectory
{
    [Fact]
    public async Task MissingReasoningOnHostToolExchangeRetriesOnceWithThinkingDisabled()
    {
        var paths = new LauncherPathProvider(TempRoot, TempRoot);
        var configStore = new DpapiChatConfigurationStore(paths, NullLogger<DpapiChatConfigurationStore>.Instance);
        var handler = new ReasoningRejectedHandler();
        using var client = new OpenAiStreamingClient(new HttpClient(handler), configStore,
            NullLogger<OpenAiStreamingClient>.Instance);
        var call = new ToolExecution("host_123", "list_instances", false, Result: """{"instances":[]}""");
        static ChatMessage Message(ChatRole role, ChatPart part) =>
            new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, role, [part]);
        var messages = new[]
        {
            Message(ChatRole.User, new(ChatPartKind.Text, ChatPartState.Done, "old question")),
            Message(ChatRole.Assistant, new(ChatPartKind.Text, ChatPartState.Done, "历史摘要")),
            Message(ChatRole.User, new(ChatPartKind.Text, ChatPartState.Done, "current question")),
            Message(ChatRole.Assistant, new(ChatPartKind.ToolCall, ChatPartState.Done, "", Tool: call)),
            Message(ChatRole.Tool, new(ChatPartKind.ToolExecution, ChatPartState.Done, "", Tool: call))
        };
        var tool = new AgentToolDefinition("list_instances", "List instances",
            JsonSerializer.SerializeToElement(new { type = "object", properties = new { } }));
        var config = new ChatConfiguration("https://api.deepseek.com/v1", "deepseek-flash", false, Stream: false);
        var deltas = new List<LlmDelta>();
        await foreach (var delta in client.StreamAsync(config, new("system", messages, [tool]), default))
            deltas.Add(delta);

        Assert.Contains(deltas, d => d.Text == "完成");
        Assert.Equal(2, handler.Requests.Count);
        var first = handler.Requests[0];
        var retry = handler.Requests[1];
        Assert.True(first.TryGetProperty("tools", out _));
        Assert.True(retry.TryGetProperty("tools", out _));
        var firstMessages = first.GetProperty("messages").EnumerateArray().ToArray();
        var retryMessages = retry.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Contains(firstMessages, m => m.GetProperty("role").GetString() == "assistant" &&
            m.TryGetProperty("content", out var content) && content.GetString() == "历史摘要");
        foreach (var assistant in firstMessages.Where(m => m.GetProperty("role").GetString() == "assistant"))
            Assert.Equal("", assistant.GetProperty("reasoning_content").GetString());
        var firstCall = Assert.Single(firstMessages, m => m.TryGetProperty("tool_calls", out _));
        Assert.Equal("host_123", firstCall.GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("disabled", retry.GetProperty("thinking").GetProperty("type").GetString());
        var retryCall = Assert.Single(retryMessages, m => m.TryGetProperty("tool_calls", out _));
        Assert.Equal(firstCall.GetProperty("tool_calls").GetRawText(), retryCall.GetProperty("tool_calls").GetRawText());
        var retryResult = Assert.Single(retryMessages, m => m.GetProperty("role").GetString() == "tool");
        Assert.Equal("host_123", retryResult.GetProperty("tool_call_id").GetString());
        Assert.Equal(call.Result, retryResult.GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task ToolContinuationPreservesReasoningOnlyForDeepSeekAndNeverStoresIt(bool stream, bool deepSeek)
    {
        var paths = new LauncherPathProvider(TempRoot, TempRoot);
        var history = new JsonlChatSessionStore(paths, NullLogger<JsonlChatSessionStore>.Instance);
        var configStore = new DpapiChatConfigurationStore(paths, NullLogger<DpapiChatConfigurationStore>.Instance);
        var handler = new ConversationHandler(stream);
        using var client = new OpenAiStreamingClient(new HttpClient(handler), configStore,
            NullLogger<OpenAiStreamingClient>.Instance);
        var registry = new AgentToolRegistry([new ReadInstancesTool()]);
        var executor = new AgentToolExecutor(registry, new JsonlAgentAuditLogger(paths, "test"),
            NullLogger<AgentToolExecutor>.Instance);
        var loop = new AgentLoop(client, history, registry, executor,
            new BuildInstanceWorkflow(executor, registry, NullLogger<BuildInstanceWorkflow>.Instance),
            NullLogger<AgentLoop>.Instance);
        var config = new ChatConfiguration(deepSeek ? "https://api.deepseek.com/v1" : "https://model.example/v1",
            deepSeek ? "deepseek-flash" : "demo", false, Stream: stream);
        var session = ChatSession.Create();
        var events = new List<AgentEvent>();
        await loop.RunAsync(session, config, "hello", events.Add, default);
        Assert.Equal(ChatError.None, events.Last().Error);
        Assert.Equal(2, handler.Requests.Count);

        var continuation = handler.Requests[1].GetProperty("messages").EnumerateArray().ToArray();
        var call = Assert.Single(continuation, m => m.TryGetProperty("tool_calls", out _));
        if (deepSeek)
            Assert.Equal("private-first-part-private-second-part", call.GetProperty("reasoning_content").GetString());
        else
            Assert.False(call.TryGetProperty("reasoning_content", out _));
        Assert.Contains(continuation, m => m.GetProperty("role").GetString() == "tool");

        var saved = await history.LoadAsync(session.Id);
        await loop.RunAsync(saved, config, "继续", events.Add, default);
        Assert.Equal(ChatError.None, events.Last().Error);
        Assert.Equal(3, handler.Requests.Count);
        var previousAnswers = handler.Requests[2].GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "assistant").ToArray();
        Assert.NotEmpty(previousAnswers);
        foreach (var answer in previousAnswers)
        {
            if (deepSeek)
                Assert.Equal("", answer.GetProperty("reasoning_content").GetString());
            else
                Assert.False(answer.TryGetProperty("reasoning_content", out _));
        }

        var historyPath = Path.Combine(paths.AiDataDirectory, "sessions", $"{session.Id:N}.jsonl");
        Assert.DoesNotContain("private-", await File.ReadAllTextAsync(historyPath));
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(events));
    }

    private sealed class ReadInstancesTool : IAgentTool
    {
        public string Name => "list_instances";
        public string Description => "List instances";
        public JsonElement Parameters => JsonSerializer.SerializeToElement(new { type = "object", properties = new { } });
        public bool RequiresApproval => false;
        public Task<ToolPreview?> PrepareAsync(JsonElement args, AgentToolContext context, CancellationToken ct) =>
            Task.FromResult<ToolPreview?>(null);
        public Task<ToolResult> ExecuteAsync(JsonElement args, AgentToolContext context,
            IProgress<ToolProgress> progress, CancellationToken cancellationToken) =>
            Task.FromResult(ToolResult.Success(new { instances = Array.Empty<string>() }));
    }

    private sealed class ReasoningRejectedHandler : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token)));
            return Requests.Count == 1
                ? new(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"The `reasoning_content` in the thinking mode must be passed back to the API.","type":"invalid_request_error"}}""")
                }
                : new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"choices":[{"message":{"role":"assistant","content":"完成"},"finish_reason":"stop"}]}""")
                };
        }
    }

    private sealed class ConversationHandler(bool stream) : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token)));
            var first = Requests.Count == 1;
            var call = new { index = 0, id = "call_1", type = "function", function = new { name = "list_instances", arguments = "{}" } };
            string payload;
            if (stream)
            {
                static string Chunk(object delta, string? finish_reason = null) =>
                    "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta, finish_reason } } }) + "\n\n";
                payload = first
                    ? Chunk(new { reasoning_content = "private-first-part-" }) +
                      Chunk(new { reasoning_content = "private-second-part" }) +
                      Chunk(new { tool_calls = new[] { call } }, "tool_calls")
                    : Chunk(new { content = "完成" }, "stop");
                payload += "data: [DONE]\n\n";
            }
            else
            {
                object message = first
                    ? new { role = "assistant", reasoning_content = "private-first-part-private-second-part", tool_calls = new[] { call } }
                    : new { role = "assistant", content = "完成" };
                payload = JsonSerializer.Serialize(new { choices = new[] { new { message, finish_reason = first ? "tool_calls" : "stop" } } });
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(payload) };
        }
    }
}
