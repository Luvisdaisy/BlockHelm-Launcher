/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Net;
using System.Text.Json;
using Launcher.App.Services;
using Launcher.App.ViewModels.Ai;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;
using Launcher.Infrastructure;
using Launcher.Infrastructure.Ai;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed class ChatIntegrationTests : TestTempDirectory
{
    private const string Url = "https://model.example/v1";
    private const string Stream = """
        : keep-alive

        data: {"choices":[{"delta":{"role":"assistant"}}]}

        data: {"choices":[{"delta":{"content":"hello "}}]}

        data: {"choices":[{"delta":{"content":"世界"}}]}

        data: {"choices":[],"usage":{}}

        data: [DONE]

        """;

    private LauncherPathProvider Paths => new(TempRoot, TempRoot);
    private DpapiChatConfigurationStore Configuration => new(Paths, NullLogger<DpapiChatConfigurationStore>.Instance);
    private JsonlChatSessionStore History => new(Paths, NullLogger<JsonlChatSessionStore>.Instance);

    [Fact]
    public async Task LocalModelListIsOptionalAndOnlyUsesTheRequestedEndpoint()
    {
        var handler = new TestHandler("""{"data":[{"id":"model-b"},{"id":"model-a"},{"id":"model-b"}]}""");
        using var client = CreateClient(handler);
        var models = await client.ListModelsAsync("http://127.0.0.1:11434/v1/", string.Empty, default);
        Assert.Equal("http://127.0.0.1:11434/v1/models", handler.Url);
        Assert.Null(handler.Authorization);
        Assert.Equal(new[] { "model-a", "model-b" }, models);
    }

    [Theory]
    [InlineData("http://remote.example/v1")]
    [InlineData("https://user:password@example.com/v1")]
    [InlineData("https://example.com/v1?token=key")]
    public async Task InvalidEndpointCannotPersistSecretsOrSendRequests(string url)
    {
        var handler = new TestHandler(Stream);
        using var client = CreateClient(handler);
        await Assert.ThrowsAsync<ChatException>(() => Configuration.SaveAsync(url, "demo", "secret"));
        await Assert.ThrowsAsync<ChatException>(() => client.ListModelsAsync(url, "secret", default));
        Assert.Null(handler.Url);
        Assert.Null(await Configuration.LoadAsync());
    }

    [Fact]
    public async Task SavedKeyIsEncryptedBoundToItsEndpointAndNeverSentInChatContent()
    {
        var config = Configuration;
        const string secret = "test-secret-for-dpapi";
        await config.SaveAsync(Url + "/", "first", secret);
        await config.SaveAsync(Url, "second", null);
        var restored = await Configuration.LoadAsync();
        Assert.Equal(new ChatConfiguration(Url, "second", true), restored);
        var path = Path.Combine(Paths.AiDataDirectory, "config.json");
        var json = await File.ReadAllTextAsync(path);
        Assert.DoesNotContain(secret, json);

        var handler = new TestHandler(Stream);
        using var client = CreateClient(handler);
        var events = await RunAsync(client, restored!);
        Assert.Equal(ChatError.None, events.Last().Error);
        Assert.Equal("Bearer " + secret, handler.Authorization);
        Assert.DoesNotContain(secret, handler.Body);
        Assert.DoesNotContain(secret, await File.ReadAllTextAsync(HistoryPath()));

        const string other = "https://other.example/v1";
        await File.WriteAllTextAsync(path, json.Replace(Url, other));
        var failure = await Assert.ThrowsAsync<ChatException>(() => config.ResolveKeyAsync(other, null, default));
        Assert.Equal(ChatError.Configuration, failure.Error);
        await File.WriteAllTextAsync(path, json);
        Assert.False((await config.SaveAsync(other, "second", null)).HasApiKey);
    }

    [Fact]
    public async Task StreamPersistsTheChainAndResumesTheRightHistoryAfterRestart()
    {
        var handler = new TestHandler(Stream);
        using var client = CreateClient(handler);
        var settings = new ChatConfiguration("http://localhost:11434/v1", "local", false);
        var events = await RunAsync(client, settings);
        Assert.Equal(new[]
        {
            AgentEventKind.AgentStart, AgentEventKind.TurnStart,
            AgentEventKind.MessageStart, AgentEventKind.MessageEnd,
            AgentEventKind.MessageStart, AgentEventKind.MessageUpdate, AgentEventKind.MessageUpdate,
            AgentEventKind.MessageEnd, AgentEventKind.TurnEnd, AgentEventKind.AgentEnd, AgentEventKind.AgentSettled
        }, events.Select(e => e.Kind));
        Assert.Null(handler.Authorization);
        Assert.Equal("http://localhost:11434/v1/chat/completions", handler.Url);
        var summary = Assert.Single(await History.ListAsync());
        var loaded = await History.LoadAsync(summary.Id);
        Assert.Equal("hello 世界", loaded.Messages[1].Parts[0].Text);
        Assert.Equal(loaded.Messages[0].Id, loaded.Messages[1].ParentId);

        await RunAsync(client, settings, loaded);
        using var body = JsonDocument.Parse(handler.Body);
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        var context = body.RootElement.GetProperty("messages");
        Assert.Equal(4, context.GetArrayLength());
        Assert.Equal("system", context[0].GetProperty("role").GetString());
        Assert.Equal("assistant", context[2].GetProperty("role").GetString());
        Assert.Equal("hello 世界", context[2].GetProperty("content").GetString());
        var continued = await History.LoadAsync(summary.Id);
        Assert.Equal(loaded.Messages[1].Id, continued.Messages[2].ParentId);
        Assert.Equal(5, File.ReadLines(HistoryPath()).Count());
    }

    [Fact]
    public async Task CancellationKeepsPartialTextAndUiWaitsForCommitBeforeSwitching()
    {
        var store = new PausedStore(History);
        using var client = CreateClient(new TestHandler(Stream));
        var config = Configuration;
        await config.SaveAsync(Url, "demo", string.Empty);
        var vm = new AiChatViewModel(NewLoop(client, store), store,
            new AiConfigurationViewModel(config, client, NullLogger<AiConfigurationViewModel>.Instance),
            ImmediateUiDispatcher.Instance, new ClipboardService(ImmediateUiDispatcher.Instance,
                NullLogger<ClipboardService>.Instance), new FloatingMessageService(), NullLogger<AiChatViewModel>.Instance);
        await vm.InitializeAsync();
        vm.Messages.CollectionChanged += (_, _) =>
        {
            if (vm.Messages.Count == 2)
                vm.Messages[1].Parts[0].PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(ChatPartViewModel.Text))
                        vm.SendCommand.Cancel();
                };
        };

        vm.Prompt = "question";
        var sending = vm.SendCommand.ExecuteAsync(null);
        await store.Committing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.True(vm.IsGenerating);
            Assert.False(vm.CanStop);
            vm.NewChatCommand.Execute(null);
            Assert.Equal(2, vm.Messages.Count);
        }
        finally
        {
            store.Resume.SetResult();
        }
        await sending;
        Assert.True(vm.IsIdle);
        vm.NewChatCommand.Execute(null);
        Assert.Empty(vm.Messages);
        var summary = Assert.Single(vm.Sessions);
        await vm.OpenSessionCommand.ExecuteAsync(summary);
        Assert.Equal("hello ", vm.Messages[1].Parts[0].Text);
        Assert.Equal(ChatError.Stopped, (await History.LoadAsync(summary.Id)).Messages[1].Parts[0].Error);
        var next = new TestHandler(Stream);
        using var resume = CreateClient(next);
        await RunAsync(resume, new(Url, "demo", false), await History.LoadAsync(summary.Id));
        using var body = JsonDocument.Parse(next.Body);
        Assert.Equal(2, body.RootElement.GetProperty("messages").GetArrayLength());
    }

    [Fact]
    public async Task LegacyTextSessionCanBeReadAndContinuedWithoutRewritingExistingLines()
    {
        var id = Guid.NewGuid();
        var directory = Directory.CreateDirectory(Path.Combine(Paths.AiDataDirectory, "sessions"));
        var path = Path.Combine(directory.FullName, $"{id:N}.jsonl");
        var original = $$"""
            {"type":"session","id":"{{id}}","title":"legacy","timestamp":"2025-01-01T00:00:00Z"}
            {"id":"{{Guid.NewGuid()}}","parentId":null,"timestamp":"2025-01-01T00:00:00Z","role":"user","parts":[{"kind":"text","state":"done","text":"legacy","error":"none"}]}
            """ + "\n";
        await File.WriteAllTextAsync(path, original);
        var session = await History.LoadAsync(id);
        Assert.Equal("legacy", session.Messages[0].Parts[0].Text);
        using var client = CreateClient(new TestHandler(Stream));
        var result = await RunAsync(client, new(Url, "demo", false), session);
        Assert.Equal(ChatError.None, result.Last().Error);
        Assert.StartsWith(original, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public void InterleavedCallsAreOrderedByIndexAndRequireAnExplicitFinish()
    {
        var decoder = new OpenAiStreamDecoder();
        decoder.Read("""{"choices":[{"delta":{"tool_calls":[{"index":1,"id":"second","function":{"name":"search_mods","arguments":"{\"query\":"}},{"index":0,"id":"first","function":{"name":"list_instances","arguments":"{}"}}]}}]}""");
        Assert.Throws<ChatException>(() => decoder.Complete());
        decoder.Read("""{"choices":[{"delta":{"tool_calls":[{"index":1,"function":{"arguments":"\"mod\"}"}}]},"finish_reason":"tool_calls"}]}""");
        Assert.Collection(decoder.Complete(),
            call => Assert.Equal("first", call.CallId),
            call => Assert.Equal("""{"query":"mod"}""", call.Arguments));
    }

    [Fact]
    public async Task ThinkingWithoutTextIsDistinctFromAnEmptyResponse()
    {
        using var client = CreateClient(new TestHandler("""
            data: {"choices":[{"delta":{"reasoning_content":"private"},"finish_reason":"stop"}]}

            data: [DONE]

            """));
        var events = await RunAsync(client, new(Url, "demo", false));
        Assert.Equal(ChatError.ReasoningOnly, events.Last().Error);
        Assert.DoesNotContain("private", await File.ReadAllTextAsync(HistoryPath()));
    }

    [Fact]
    public void ContextDropsOldExchangesWithoutSplittingToolPairsOrReplayingPendingCalls()
    {
        var messages = new List<ChatMessage>();
        void Add(ChatRole role, ChatPart part) =>
            messages.Add(new(Guid.NewGuid(), messages.LastOrDefault()?.Id, DateTimeOffset.UtcNow, role, [part]));
        var call = new ToolExecution("call_1", "list_instances", false);
        Add(ChatRole.User, new(ChatPartKind.Text, ChatPartState.Done, "old"));
        Add(ChatRole.Assistant, new(ChatPartKind.Text, ChatPartState.Done, new string('a', 50000)));
        Add(ChatRole.User, new(ChatPartKind.Text, ChatPartState.Done, "aborted"));
        Add(ChatRole.Assistant, new(ChatPartKind.ToolCall, ChatPartState.Done, "", Tool: call));
        Add(ChatRole.User, new(ChatPartKind.Text, ChatPartState.Done, "new"));
        Add(ChatRole.Assistant, new(ChatPartKind.ToolCall, ChatPartState.Done, "", Tool: call));
        var content = AgentPrompt.ToolContent(JsonSerializer.Serialize(new string('"', 9000)));
        Assert.True(content.Length <= 3600);
        Assert.True(JsonSerializer.Deserialize<JsonElement>(content).GetProperty("truncated").GetBoolean());
        Add(ChatRole.Tool, new(ChatPartKind.ToolExecution, ChatPartState.Done, "", Tool: call with { Result = content }));
        var request = AgentPrompt.Build(new(Guid.NewGuid(), messages), new(), []);
        Assert.Equal(new[] { ChatRole.User, ChatRole.Assistant, ChatRole.Tool }, request.Messages.Select(m => m.Role));
        Assert.Equal("new", request.Messages[0].Parts[0].Text);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, ChatError.Authentication)]
    [InlineData(HttpStatusCode.TooManyRequests, ChatError.RateLimited)]
    [InlineData(HttpStatusCode.OK, ChatError.InvalidResponse)]
    public async Task FailuresSettleWithoutPersistingServerErrorDetails(HttpStatusCode status, ChatError error)
    {
        var truncated = Stream.Replace("data: [DONE]", "");
        using var client = CreateClient(new TestHandler(status == HttpStatusCode.OK ? truncated : "sensitive error", status));
        var events = await RunAsync(client, new(Url, "model", false));
        Assert.Equal(AgentEventKind.AgentSettled, events.Last().Kind);
        Assert.Equal(error, events.Last().Error);
        var reply = events.Last().Session!.Messages.Last().Parts.Single();
        Assert.Equal(ChatPartState.Error, reply.State);
        Assert.Equal(error, reply.Error);
        Assert.DoesNotContain("sensitive error", File.ReadAllText(HistoryPath()));
    }

    [Fact]
    public async Task StaleParentOrTruncatedTailCannotOverwriteHistory()
    {
        using var client = CreateClient(new TestHandler(Stream));
        var events = await RunAsync(client, new(Url, "model", false));
        var session = events.Last().Session!;
        var path = HistoryPath();
        var original = await File.ReadAllTextAsync(path);
        await Assert.ThrowsAsync<InvalidDataException>(() => History.AppendAsync(session.Id, session.Messages[1], default));
        var handler = new TestHandler(Stream);
        using var blocked = CreateClient(handler);
        var rejected = await RunAsync(blocked, new(Url, "model", false), session with { Messages = [session.Messages[0]] });
        Assert.Equal(AgentEventKind.AgentSettled, rejected.Last().Kind);
        Assert.Equal(ChatError.Storage, rejected.Last().Error);
        Assert.Null(handler.Url);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        await File.AppendAllTextAsync(path, "{");
        var next = session.Messages[0] with { Id = Guid.NewGuid(), ParentId = session.Messages[1].Id };
        await Assert.ThrowsAsync<InvalidDataException>(() => History.AppendAsync(session.Id, next, default));
        Assert.Equal(original + "{", await File.ReadAllTextAsync(path));
    }

    private string HistoryPath() => Directory.GetFiles(Path.Combine(Paths.AiDataDirectory, "sessions"), "*.jsonl").Single();

    private OpenAiStreamingClient CreateClient(HttpMessageHandler handler) =>
        new(new HttpClient(handler), Configuration, NullLogger<OpenAiStreamingClient>.Instance);

    private async Task<List<AgentEvent>> RunAsync(ILlmClient client, ChatConfiguration config, ChatSession? session = null)
    {
        var events = new List<AgentEvent>();
        await NewLoop(client, History)
            .RunAsync(session ?? ChatSession.Create(), config, "test\nquestion", events.Add, default);
        return events;
    }

    private AgentLoop NewLoop(ILlmClient client, IChatSessionStore store) =>
        new(client, store, new AgentToolRegistry([]), new JsonlAgentAuditLogger(Paths, "test"), NullLogger<AgentLoop>.Instance);

    private sealed class TestHandler(string response, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public string? Url { get; private set; }
        public string? Authorization { get; private set; }
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Url = request.RequestUri?.AbsoluteUri;
            Authorization = request.Headers.Authorization?.ToString();
            Body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(token);
            return new(status) { Content = new StringContent(response) };
        }
    }

    private sealed class PausedStore(IChatSessionStore inner) : IChatSessionStore
    {
        public TaskCompletionSource Committing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<ChatSessionSummary>> ListAsync(CancellationToken token) => inner.ListAsync(token);

        public Task<ChatSession> LoadAsync(Guid id, CancellationToken token) => inner.LoadAsync(id, token);

        public async Task AppendAsync(Guid id, ChatMessage message, CancellationToken token)
        {
            if (message.Role == ChatRole.Assistant)
            {
                Committing.SetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            await inner.AppendAsync(id, message, token);
        }
    }
}
