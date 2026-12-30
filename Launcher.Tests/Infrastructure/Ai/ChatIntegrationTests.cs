/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Net;
using System.Text;
using Launcher.Infrastructure.Accounts.Credentials;
using System.Text.Json;
using Launcher.App.Resources;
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
    public async Task NetworkAndRateLimitRetryOnlyBeforeFirstDeltaAndRespectRetryAfter()
    {
        var handler = new RetryHandler(attempt => attempt switch
        {
            1 => throw new HttpRequestException(),
            2 => new(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new(TimeSpan.FromSeconds(4)) }
            },
            _ => new(HttpStatusCode.OK) { Content = new StringContent(Stream) }
        });
        var waits = new List<TimeSpan>();
        using var client = new OpenAiStreamingClient(new HttpClient(handler), new StubEndpoints(),
            NullLogger<OpenAiStreamingClient>.Instance, (wait, _) => { waits.Add(wait); return Task.CompletedTask; });
        var events = await RunAsync(client, new(Url, "demo", false));
        Assert.Equal(ChatError.None, events.Last().Error);
        Assert.Equal("hello 世界", events.Last().Session!.Messages.Last().Parts[0].Text);
        Assert.Equal(new[] { TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(4) }, waits);
    }

    [Fact]
    public async Task RateLimitAfterPartialReplyIsNeverReplayed()
    {
        var handler = new RetryHandler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent(Stream.Replace("[DONE]", """{"error":{"code":"rate_limit_exceeded"}}"""))
        });
        using var client = CreateClient(handler);
        var events = await RunAsync(client, new(Url, "demo", false));
        Assert.Equal(ChatError.RateLimited, events.Last().Error);
        Assert.Equal("hello 世界", events.Last().Session!.Messages.Last().Parts[0].Text);
        Assert.Equal(1, handler.Attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelListBackoffIsBoundedAndCancellable(bool cancel)
    {
        var handler = new RetryHandler(_ => new(HttpStatusCode.TooManyRequests));
        using var cts = new CancellationTokenSource();
        using var client = new OpenAiStreamingClient(new HttpClient(handler), new StubEndpoints(),
            NullLogger<OpenAiStreamingClient>.Instance, (_, token) =>
            {
                if (cancel)
                    cts.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ListModelsAsync(Url, "", cts.Token));
        else
            Assert.Equal(ChatError.RateLimited, (await Assert.ThrowsAsync<ChatException>(() =>
                client.ListModelsAsync(Url, "", cts.Token))).Error);
        Assert.Equal(cancel ? 1 : 3, handler.Attempts);
    }

    private sealed class StubEndpoints : IChatEndpointResolver
    {
        public string NormalizeUrl(string url) => url;
        public Task<string> ResolveKeyAsync(string url, string? key, CancellationToken token, Guid profileId) =>
            Task.FromResult(key ?? "");
    }

    private sealed class RetryHandler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Attempts { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(++Attempts));
    }

    [Fact]
    public async Task LocalModelListIsOptionalAndOnlyUsesTheRequestedEndpoint()
    {
        var handler = new TestHandler("""{"data":[{"id":"model-b"},{"id":"model-a"},{"id":"model-b"}]}""");
        using var client = CreateClient(handler);
        var models = await client.ListModelsAsync("http://127.0.0.1:8888/v1/", string.Empty, default);
        Assert.Equal("http://127.0.0.1:8888/v1/models", handler.Url);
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
        await Assert.ThrowsAsync<ChatException>(() => SaveAsync(url, "demo", "secret"));
        await Assert.ThrowsAsync<ChatException>(() => client.ListModelsAsync(url, "secret", default));
        Assert.Null(handler.Url);
        Assert.Null(await LoadAsync());
    }

    [Fact]
    public async Task SavedKeyIsEncryptedBoundToItsEndpointAndNeverSentInChatContent()
    {
        var config = Configuration;
        const string secret = "test-secret-for-dpapi";
        await SaveAsync(Url + "/", "first", secret);
        await SaveAsync(Url, "second", null);
        var restored = await LoadAsync();
        Assert.Equal(new ChatConfiguration(Url, "second", true, Repair: new(5, 60, 180)), restored);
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
        Assert.False((await SaveAsync(other, "second", null)).HasApiKey);
    }

    [Fact]
    public async Task LegacyProfilesMigrateAtomicallyWithoutCombiningAccountsOrLosingOptions()
    {
        var second = Guid.NewGuid();
        var path = Path.Combine(Directory.CreateDirectory(Paths.AiDataDirectory).FullName, "config.json");
        byte[] Protect(string key) => WindowsDpapiProtector.Protect(Encoding.UTF8.GetBytes(Url + "\n" + key));
        var profiles = new[]
        {
            new { baseUrl = Url, model = "legacy", protectedKey = Protect("first-secret"), profileId = Guid.Empty,
                profileName = "First", temperature = 0.25, maxTokens = 128 },
            new { baseUrl = Url, model = "second", protectedKey = Protect("second-secret"), profileId = second,
                profileName = "Other", temperature = 0.0, maxTokens = 512 }
        };
        var config = Configuration;
        var invalid = JsonSerializer.Serialize(new[] { profiles[0], profiles[0] });
        await File.WriteAllTextAsync(path, invalid);
        await Assert.ThrowsAsync<ChatException>(() => config.LoadSettingsAsync());
        Assert.Equal(invalid, await File.ReadAllTextAsync(path));

        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(profiles));
        var settings = await config.LoadSettingsAsync();
        Assert.Equal(Guid.Empty, settings.DefaultProviderId);
        Assert.Equal(new[] { "First", "Other" }, settings.Providers.Select(p => p.Name));
        Assert.Equal("legacy", settings.DefaultProvider!.DefaultModel);
        Assert.Equal(new ChatGeneration(0.25, 128), settings.CurrentGeneration);
        Assert.Equal(new ChatGeneration(0, 512), (settings with { DefaultProviderId = second }).CurrentGeneration);
        Assert.Equal("second-secret", await config.ResolveKeyAsync(Url, null, default, second));
        Assert.Equal("first-secret", await config.ResolveKeyAsync(Url, null, default));
        Assert.Empty(await config.ResolveKeyAsync(Url, null, default, Guid.NewGuid()));
        await Assert.ThrowsAsync<ChatException>(() => config.SaveSettingsAsync(settings with { Generation = new(2.1) }));
        var json = await File.ReadAllTextAsync(path);
        Assert.Contains("\"providers\"", json);
        Assert.DoesNotContain("secret", json);
        Assert.Equal("legacy", (await Configuration.LoadSettingsAsync()).DefaultProvider!.DefaultModel);
        Assert.Equal(new RepairOptions(5, 60, 180), settings.Repair);
        var savedBehavior = await config.SaveSettingsAsync(settings with { Stream = false, Repair = new(2, 10, 50) });
        Assert.Equal(new RepairOptions(2, 10, 50), (await config.LoadSettingsAsync()).Repair);
        Assert.Equal(new ChatGeneration(0, 512), (savedBehavior with { DefaultProviderId = second }).CurrentGeneration);
    }

    [Fact]
    public async Task ProviderDraftDiscoverySelectionAndHistoryShareTheSavedStateWithChat()
    {
        var handler = new TestHandler("""{"data":[{"id":"alpha"},{"id":"beta"},{"id":"unused"}]}""");
        using var client = CreateClient(handler);
        var store = History;
        using var assistant = CreateClient(new TestHandler(Stream));
        await RunAsync(assistant, new(Url, "example", false));
        var chat = CreateChat(client, store);
        using var persistence = new SettingsPersistenceCoordinator(new TestSettingsService(new()), new StatusService(), NullLogger.Instance);
        var vm = new AiSettingsViewModel(persistence, chat, client, NullLogger<AiSettingsViewModel>.Instance);
        await vm.InitializeAsync();
        Assert.Single(chat.Sessions);
        var navigated = false;
        chat.SettingsRequested += () => navigated = true;
        chat.Prompt = "hello";
        await chat.SendCommand.ExecuteAsync(null);
        Assert.True(navigated);
        Assert.Equal("hello", chat.Prompt);

        vm.AddProviderCommand.Execute(null);
        var draft = vm.Draft!;
        draft.Preset = draft.Presets[^1];
        draft.Name = "My endpoint";
        draft.BaseUrl = "http://remote.example";
        draft.UpdateKey("never-send");
        await vm.TestConnectionCommand.ExecuteAsync(null);
        Assert.Null(handler.Url);
        Assert.NotEmpty(vm.Error);
        Assert.True(draft.HasDraftKey);
        draft.BaseUrl = Url;
        Assert.False(draft.HasDraftKey);
        draft.UpdateKey("secret-4321");
        vm.CloseDialogCommand.Execute(null);
        vm.AddProviderCommand.Execute(null);
        await vm.TestConnectionCommand.ExecuteAsync(null);
        Assert.Equal("Bearer secret-4321", handler.Authorization);
        Assert.Empty((await Configuration.LoadSettingsAsync()).Providers);
        await vm.SaveProviderCommand.ExecuteAsync(null);
        Assert.Equal("My endpoint", vm.Detail!.Title);
        Assert.Equal("4321", vm.Detail!.Entry.KeySuffix);
        Assert.Empty(vm.Models);
        await vm.SearchModelsCommand.ExecuteAsync(null);
        vm.Query = "ALP";
        Assert.Single(vm.Results.Cast<AiModelChoice>()).Selected = true;
        vm.Query = "beta";
        Assert.Single(vm.Results.Cast<AiModelChoice>()).Selected = true;
        await vm.AddModelsCommand.ExecuteAsync(null);
        Assert.Equal(new[] { "alpha", "beta" }, chat.Configuration.Models);
        chat.Configuration.SelectedModel = "beta";
        Assert.Equal("beta", chat.Configuration.Current!.Model);
        chat.NewChatCommand.Execute(null);
        Assert.Equal("alpha", chat.Configuration.Current!.Model);
        await vm.DefaultModelCommand.ExecuteAsync(vm.Models[1]);
        Assert.Equal("beta", chat.Configuration.Current!.Model);
        await vm.ToggleModelCommand.ExecuteAsync(vm.Models[1]);
        Assert.Equal("alpha", chat.Configuration.Current!.Model);

        vm.EditProviderCommand.Execute(null);
        vm.Draft!.UpdateKey("replacement-7654");
        vm.CloseDialogCommand.Execute(null);
        vm.ShowProvidersCommand.Execute(null);
        vm.Stream = false;
        await vm.SaveBehaviorCommand.ExecuteAsync(null);
        Assert.Equal("secret-4321", await Configuration.ResolveKeyAsync(Url, null, default, draft.Id));
        var active = ChatConfiguration.Resolve(await Configuration.LoadSettingsAsync());
        Assert.Equal(new(Url, "alpha", true, ProviderId: draft.Id, Stream: false, Repair: new(5, 60, 180)), active);
        vm.ShowProviderCommand.Execute(vm.Sections[0]);
        vm.EditProviderCommand.Execute(null);
        await vm.SaveProviderCommand.ExecuteAsync(null);
        Assert.Equal("replacement-7654", await Configuration.ResolveKeyAsync(Url, null, default, draft.Id));

        vm.AskClearCommand.Execute(null);
        Assert.Single(await History.ListAsync());
        await vm.ConfirmClearCommand.ExecuteAsync(null);
        Assert.Empty(chat.Sessions);
        Assert.Empty(await History.ListAsync());
        Assert.NotNull(chat.Configuration.Current);
    }

    [Fact]
    public async Task ChangingPresetResetsKeyAndPreservesCustomNameAndSelectedModels()
    {
        await SaveAsync(Url, "local", "original-1234");
        var provider = (await Configuration.LoadSettingsAsync()).DefaultProvider! with { Name = "Custom" };
        var draft = new AiProviderDraft(provider);
        draft.UpdateKey("unsaved-4321");
        draft.Preset = draft.Presets.Single(p => p.Protocol == ChatProvider.Unsloth);
        Assert.Equal(ChatProvider.Unsloth, draft.Protocol);
        Assert.False(draft.HasDraftKey);
        Assert.Throws<ChatException>(() => draft.Build(provider));
        draft.UpdateKey("replacement-9876");
        var updated = draft.Build(provider);
        var saved = await Configuration.SaveSettingsAsync(ChatSettings.Empty.WithProvider(updated), draft.Id, draft.KeyInput);
        Assert.Equal("Custom", saved.DefaultProvider!.Name);
        Assert.Equal("local", saved.DefaultProvider.DefaultModel);
        Assert.Equal(ChatProvider.Unsloth, saved.DefaultProvider.Protocol);
        Assert.Empty(await Configuration.ResolveKeyAsync(Url, null, default, draft.Id));
        Assert.Equal("replacement-9876", await Configuration.ResolveKeyAsync(draft.Preset.Url!, null, default, draft.Id));
        var edit = new AiProviderDraft(saved.DefaultProvider) { Protocol = ChatProvider.OpenAiCompatible };
        Assert.Equal(ChatProvider.OpenAiCompatible, edit.Build(saved.DefaultProvider).Protocol);
    }

    [Fact]
    public async Task ConfirmedRemovalDropsOnlyItsOwnKeyAndSelectsTheFirstUsableProvider()
    {
        await SaveAsync(Url, "first", "original-1234");
        var fallback = Guid.NewGuid();
        var settings = (await Configuration.LoadSettingsAsync())
            .WithProvider(new(Guid.NewGuid(), "Disabled", Url, ChatProvider.OpenAiCompatible, [new("off")], "off", false))
            .WithProvider(new(Guid.NewGuid(), "Empty", Url, ChatProvider.OpenAiCompatible, []))
            .WithProvider(new(fallback, "Backup", Url, ChatProvider.OpenAiCompatible, [new("other")], "other"));
        await Configuration.SaveSettingsAsync(settings with
        {
            LegacyOverrides = new Dictionary<Guid, ChatGeneration> { [Guid.Empty] = new(0.5), [fallback] = new(1) }
        }, fallback, "backup-9876");
        using var client = CreateClient(new TestHandler(Stream));
        var chat = CreateChat(client, History);
        using var persistence = new SettingsPersistenceCoordinator(new TestSettingsService(new()), new StatusService(), NullLogger.Instance);
        var vm = new AiSettingsViewModel(persistence, chat, client, NullLogger<AiSettingsViewModel>.Instance);
        await vm.InitializeAsync();
        vm.ShowProviderCommand.Execute(vm.Sections[0]);
        vm.AskDeleteProviderCommand.Execute(null);
        Assert.Contains("Backup", vm.DeleteProviderWarning);
        vm.CloseDialogCommand.Execute(null);
        await vm.ConfirmDeleteProviderCommand.ExecuteAsync(null);
        Assert.Equal(4, (await Configuration.LoadSettingsAsync()).Providers.Count);

        vm.AskDeleteProviderCommand.Execute(null);
        chat.IsGenerating = true;
        await vm.ConfirmDeleteProviderCommand.ExecuteAsync(null);
        await vm.DefaultProviderCommand.ExecuteAsync(vm.Sections[3]);
        Assert.Equal(Guid.Empty, chat.Configuration.Current!.ProviderId);
        Assert.Equal("original-1234", await Configuration.ResolveKeyAsync(Url, null, default));
        chat.IsGenerating = false;
        await vm.ConfirmDeleteProviderCommand.ExecuteAsync(null);
        Assert.True(vm.IsOverview);
        Assert.False(vm.IsDeletingProvider);
        Assert.Empty(vm.Models);
        Assert.Equal(fallback, Assert.Single(vm.Sections.OfType<AiProviderCard>().Where(c => c.IsDefault)).Entry.Id);
        Assert.Equal("other", chat.Configuration.Current!.Model);
        Assert.Empty(await Configuration.ResolveKeyAsync(Url, null, default));
        Assert.Equal("backup-9876", await Configuration.ResolveKeyAsync(Url, null, default, fallback));
        var saved = await Configuration.LoadSettingsAsync();
        Assert.Equal(fallback, Assert.Single(saved.LegacyOverrides!).Key);
        Assert.Equal(fallback, saved.DefaultProviderId);
        Assert.Equal(fallback, saved.WithoutProvider(saved.Providers[0].Id).DefaultProviderId);

        await Configuration.SaveSettingsAsync(saved with { Providers = saved.Providers.Take(2).ToArray() });
        var remaining = await Configuration.LoadSettingsAsync();
        Assert.Null(remaining.DefaultProviderId);
        Assert.Null(remaining.LegacyOverrides);
        Assert.Null(ChatConfiguration.Resolve(remaining));
        Assert.Empty(await Configuration.ResolveKeyAsync(Url, null, default, fallback));
        await Configuration.SaveSettingsAsync(ChatSettings.Empty);
        Assert.Empty((await Configuration.LoadSettingsAsync()).Providers);
    }

    [Fact]
    public async Task DisablingDefaultProviderPausesSendingWithoutRoutingToAnotherProvider()
    {
        var handler = new TestHandler(Stream);
        using var client = CreateClient(handler);
        var store = History;
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var settings = ChatSettings.Empty
            .WithProvider(new(first, "A", Url, ChatProvider.OpenAiCompatible, [new("a-model")], "a-model"))
            .WithProvider(new(second, "B", "https://other.example/v1", ChatProvider.OpenAiCompatible,
                [new("b-model")], "b-model"))
            with { DefaultProviderId = first };
        await Configuration.SaveSettingsAsync(settings, first, "key");
        var chat = CreateChat(client, store);
        await chat.InitializeAsync();
        chat.Prompt = "first";
        await chat.SendCommand.ExecuteAsync(null);
        Assert.Equal(1, handler.Requests);
        var messages = chat.Messages.Count;

        await chat.Configuration.SaveAsync(settings.WithProvider(settings.Providers[0] with { Enabled = false }));
        var navigated = 0;
        chat.SettingsRequested += () => navigated++;
        chat.Prompt = "second";
        await chat.SendCommand.ExecuteAsync(null);
        Assert.Null(chat.Configuration.Current);
        Assert.Empty(chat.Configuration.Models);
        Assert.Equal(1, navigated);
        Assert.Equal(1, handler.Requests);
        Assert.Equal(messages, chat.Messages.Count);
        Assert.Equal("second", chat.Prompt);
    }

    [Theory]
    [InlineData(ChatProvider.OpenAiCompatible)]
    [InlineData(ChatProvider.Unsloth)]
    public async Task NonStreamingRequestsPreserveToolCallsAndUsage(ChatProvider protocol)
    {
        var handler = new TestHandler("""
            {"choices":[{"message":{"content":"ok","tool_calls":[{"id":"a","function":{"name":"query","arguments":"{}"}}]},
              "finish_reason":"tool_calls"}],"usage":{"prompt_tokens":10,"completion_tokens":2}}
            """);
        using var client = CreateClient(handler);
        var deltas = new List<LlmDelta>();
        await foreach (var delta in client.StreamAsync(new(Url, "demo", false, protocol, Stream: false),
            new("system", [], []), default))
            deltas.Add(delta);
        Assert.Equal("ok", deltas.Single(d => d.Text is not null).Text);
        Assert.Equal(12, deltas.Single(d => d.Usage is not null).Usage!.Total);
        Assert.Equal("query", deltas.Single(d => d.Call is not null).Call!.Name);
        using var body = JsonDocument.Parse(handler.Body);
        Assert.False(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.False(body.RootElement.TryGetProperty("stream_options", out _));
        if (protocol == ChatProvider.Unsloth)
            Assert.False(body.RootElement.GetProperty("enable_tools").GetBoolean());
        else
            Assert.False(body.RootElement.TryGetProperty("enable_tools", out _));
    }

    [Theory]
    [InlineData(ChatProvider.OpenAiCompatible)]
    [InlineData(ChatProvider.Unsloth)]
    public async Task UsageAndGenerationOptionsRoundTripWithoutReplayingUsage(ChatProvider provider)
    {
        var handler = new TestHandler(
            Stream.Replace("\"usage\":{}", "\"usage\":{\"prompt_tokens\":11,\"completion_tokens\":3,\"total_tokens\":14}"));
        using var client = CreateClient(handler);
        var settings = await SaveAsync(Url, "demo", "key", provider, new(0.25, 100));
        var events = await RunAsync(client, settings);
        Assert.Equal("Bearer key", handler.Authorization);
        var saved = await History.LoadAsync(events.Last().Session!.Id);
        Assert.Equal(new TokenUsage(11, 3, 14), saved.Messages.Last().Usage);
        await RunAsync(client, settings, saved);
        using var body = JsonDocument.Parse(handler.Body);
        var root = body.RootElement;
        Assert.Equal(0.25, root.GetProperty("temperature").GetDouble());
        Assert.Equal(100, root.GetProperty("max_tokens").GetInt32());
        Assert.True(root.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.DoesNotContain("usage", root.GetProperty("messages").GetRawText());
    }

    [Fact]
    public async Task SessionManagementPreservesMessagesAndExcludesUnrelatedFiles()
    {
        using var client = CreateClient(new TestHandler(Stream));
        var config = await SaveAsync(Url, "demo", null);
        var session = (await RunAsync(client, config)).Last().Session!;
        var path = HistoryPath();
        var original = File.ReadAllLines(path).Skip(1).ToArray();
        await History.RenameAsync(session.Id, "Renamed");
        Assert.Equal(original, File.ReadAllLines(path).Skip(1));
        var loaded = await History.LoadAsync(session.Id);
        Assert.Equal("Renamed", loaded.Summary().Title);
        await RunAsync(client, config, loaded);
        Assert.Equal("Renamed", Assert.Single(await History.ListAsync()).Title);

        var other = (await RunAsync(client, config)).Last().Session!;
        await History.DeleteAsync(session.Id);
        Assert.Equal(other.Id, Assert.Single(await History.ListAsync()).Id);
        var unrelated = Path.Combine(Path.GetDirectoryName(path)!, "other.jsonl");
        await File.WriteAllTextAsync(unrelated, "keep");
        await History.ClearAsync();
        Assert.Empty(await History.ListAsync());
        Assert.Equal("keep", await File.ReadAllTextAsync(unrelated));
        Assert.Equal(config, await LoadAsync());
    }

    [Fact]
    public async Task StreamPersistsTheChainAndResumesTheRightHistoryAfterRestart()
    {
        var handler = new TestHandler(Stream);
        using var client = CreateClient(handler);
        var settings = new ChatConfiguration("http://localhost:8888/v1", "local", false);
        var events = await RunAsync(client, settings);
        Assert.Equal(new[]
        {
            AgentEventKind.AgentStart, AgentEventKind.TurnStart,
            AgentEventKind.MessageStart, AgentEventKind.MessageEnd,
            AgentEventKind.MessageStart, AgentEventKind.MessageUpdate, AgentEventKind.MessageUpdate,
            AgentEventKind.MessageEnd, AgentEventKind.TurnEnd, AgentEventKind.AgentEnd, AgentEventKind.AgentSettled
        }, events.Select(e => e.Kind));
        Assert.Null(handler.Authorization);
        Assert.Equal("http://localhost:8888/v1/chat/completions", handler.Url);
        var summary = Assert.Single(await History.ListAsync());
        var loaded = await History.LoadAsync(summary.Id);
        Assert.Equal("hello 世界", loaded.Messages[1].Parts[0].Text);
        Assert.False(loaded.Messages[0].IsFinal);
        Assert.True(loaded.Messages[1].IsFinal);
        Assert.True(loaded.Messages[1].ElapsedMs >= 0);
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
        await SaveAsync(Url, "demo", string.Empty);
        var vm = CreateChat(client, store);
        await vm.InitializeAsync();
        vm.Messages.CollectionChanged += (_, _) =>
        {
            if (vm.Messages.Count == 2)
                vm.Messages[1].Parts.Last().PropertyChanged += (_, e) =>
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
            Assert.False(Assert.IsType<ChatTurnViewModel>(vm.Messages[1]).IsSettled);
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
        var restored = Assert.IsType<ChatTurnViewModel>(vm.Messages[1]);
        Assert.Equal("hello ", restored.Conclusion);
        Assert.Equal(Strings.Ai_Stopped, restored.Notice);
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
        var userId = Guid.NewGuid();
        var directory = Directory.CreateDirectory(Path.Combine(Paths.AiDataDirectory, "sessions"));
        var path = Path.Combine(directory.FullName, $"{id:N}.jsonl");
        var original = $$"""
            {"type":"session","id":"{{id}}","title":"legacy","timestamp":"2025-01-01T00:00:00Z"}
            {"id":"{{userId}}","parentId":null,"timestamp":"2025-01-01T00:00:00Z","role":"user","parts":[{"kind":"text","state":"done","text":"legacy","error":"none"}]}
            {"id":"{{Guid.NewGuid()}}","parentId":"{{userId}}","timestamp":"2025-01-01T00:00:01Z","role":"assistant","parts":[{"kind":"text","state":"done","text":"old","error":"none"}]}
            """ + "\n";
        await File.WriteAllTextAsync(path, original);
        var session = await History.LoadAsync(id);
        Assert.Equal("legacy", session.Messages[0].Parts[0].Text);
        using var client = CreateClient(new TestHandler(Stream));
        var result = await RunAsync(client, new(Url, "demo", false), session);
        Assert.Equal(ChatError.None, result.Last().Error);
        Assert.StartsWith(original, await File.ReadAllTextAsync(path));
        var display = AiChatViewModel.Arrange((await History.LoadAsync(id)).Messages).ToArray();
        Assert.Equal("legacy", Assert.IsType<UserChatMessageViewModel>(display[0]).Text);
        Assert.Equal("old", Assert.Single(Assert.IsType<ChatMessageViewModel>(display[1]).Parts).Text);
        Assert.Equal("hello 世界", Assert.IsType<ChatTurnViewModel>(display[3]).Conclusion);
    }

    [Fact]
    public async Task UnslothUsesOpenAiCompatibleChatAndDisablesServerHostTools()
    {
        var handler = new TestHandler("""
            data: {"choices":[{"delta":{"reasoning_content":"分析"}}]}

            data: {"choices":[{"delta":{"content":"正在查询"}}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"list_instances","arguments":"{}"}}]}}]}

            data: {"choices":[{"delta":{},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}

            data: [DONE]

            """);
        using var client = CreateClient(handler);
        var config = await SaveAsync("http://localhost:8888/v1", "unsloth/Qwen4-35B-A3B-GGUF",
            "sk-unsloth-test", ChatProvider.Unsloth);
        var request = new LlmRequest("system", [],
            [new AgentToolDefinition("list_instances", "List", JsonSerializer.SerializeToElement(new { type = "object" }))]);
        var deltas = new List<LlmDelta>();
        await foreach (var delta in client.StreamAsync(config, request, default))
            deltas.Add(delta);

        Assert.Equal("http://localhost:8888/v1/chat/completions", handler.Url);
        Assert.Equal("Bearer sk-unsloth-test", handler.Authorization);
        using var body = JsonDocument.Parse(handler.Body);
        Assert.Equal("unsloth/Qwen4-35B-A3B-GGUF", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("list_instances", body.RootElement.GetProperty("tools")[0]
            .GetProperty("function").GetProperty("name").GetString());
        Assert.False(body.RootElement.GetProperty("enable_tools").GetBoolean());
        Assert.False(body.RootElement.TryGetProperty("options", out _));
        Assert.Contains(deltas, delta => delta.Reasoning);
        Assert.Contains(deltas, delta => delta.Text == "正在查询");
        Assert.Equal(15, deltas.Single(delta => delta.Usage is not null).Usage!.Total);
        var call = Assert.Single(deltas, delta => delta.Call is not null).Call!;
        Assert.Equal("call_1", call.CallId);
        Assert.Equal("list_instances", call.Name);
        Assert.Equal("{}", call.Arguments);
    }

    [Fact]
    public async Task UnslothHistoryUsesOpenAiToolCallsAndToolResults()
    {
        var handler = new TestHandler("""{"choices":[{"message":{"content":"好的"},"finish_reason":"stop"}]}""");
        using var client = CreateClient(handler);
        var call = new ToolExecution("call_1", "list_instances", false, """{"instanceName":"Fresh"}""");
        var messages = new List<ChatMessage>
        {
            new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, ChatRole.User,
                [new(ChatPartKind.Text, ChatPartState.Done, "查实例")]),
            new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, ChatRole.Assistant,
                [new(ChatPartKind.ToolCall, ChatPartState.Done, "", Tool: call)]),
            new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, ChatRole.Tool,
                [new(ChatPartKind.ToolExecution, ChatPartState.Done, "", Tool: call with { Result = "{\"instances\":[]}" })])
        };
        var config = new ChatConfiguration("http://localhost:8888/v1", "unsloth/Qwen4-35B-A3B-GGUF", false,
            ChatProvider.Unsloth, Stream: false);
        var deltas = new List<LlmDelta>();
        await foreach (var delta in client.StreamAsync(config, new("system", messages, []), default))
            deltas.Add(delta);

        Assert.Contains(deltas, delta => delta.Text == "好的");
        using var body = JsonDocument.Parse(handler.Body);
        Assert.False(body.RootElement.GetProperty("enable_tools").GetBoolean());
        var wire = body.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal("system", wire[0].GetProperty("role").GetString());
        var toolCall = wire[2].GetProperty("tool_calls")[0];
        Assert.Equal("call_1", toolCall.GetProperty("id").GetString());
        Assert.Equal("function", toolCall.GetProperty("type").GetString());
        Assert.Equal("""{"instanceName":"Fresh"}""", toolCall.GetProperty("function").GetProperty("arguments").GetString());
        Assert.Equal("tool", wire[3].GetProperty("role").GetString());
        Assert.Equal("call_1", wire[3].GetProperty("tool_call_id").GetString());
        Assert.Equal("{\"instances\":[]}", wire[3].GetProperty("content").GetString());
    }

    [Fact]
    public async Task UnslothTruncatedStreamFailsInsteadOfReturningPartialReply()
    {
        var handler = new TestHandler("""
            data: {"choices":[{"delta":{"content":"半截"}}]}

            data: {"choices":[{"delta":{},"finish_reason":"length"}]}

            data: [DONE]

            """);
        using var client = CreateClient(handler);
        var config = new ChatConfiguration("http://localhost:8888/v1", "unsloth/Qwen4-35B-A3B-GGUF", false,
            ChatProvider.Unsloth);
        var failure = await Assert.ThrowsAsync<ChatException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(config, new("system", [], []), default))
            {
            }
        });
        Assert.Equal(ChatError.OutputLimit, failure.Error);
    }

    [Fact]
    public async Task ProviderChoicePersistsAndLegacyUnslothConfigIsInferred()
    {
        await SaveAsync("http://localhost:8888/v1", "unsloth/Qwen4-35B-A3B-GGUF", null, provider: ChatProvider.Unsloth);
        var saved = await LoadAsync();
        Assert.Equal(ChatProvider.Unsloth, saved!.Provider);

        var path = Path.Combine(Paths.AiDataDirectory, "config.json");
        await File.WriteAllTextAsync(path,
            """{"baseUrl":"http://localhost:8888/v1","model":"unsloth/Qwen4-35B-A3B-GGUF","protectedKey":null}""");
        var legacy = await LoadAsync();
        Assert.Equal(ChatProvider.Unsloth, legacy!.Provider);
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
    public async Task BadRequestContextLimitMapsToContextLimitWithoutPersistingResponseBody()
    {
        using var client = CreateClient(new TestHandler(
            """{"error":{"message":"This model's maximum context length is 8192 tokens.","type":"invalid_request_error","code":"context_length_exceeded"}}""",
            HttpStatusCode.BadRequest));
        var events = await RunAsync(client, new(Url, "model", false));
        Assert.Equal(ChatError.ContextLimit, events.Last().Error);
        Assert.DoesNotContain("maximum context length", await File.ReadAllTextAsync(HistoryPath()));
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

    private AiChatViewModel CreateChat(ILlmClient client, IChatSessionStore store) =>
        new(NewLoop(client, store), store, new AiConfigurationViewModel(Configuration, NullLogger<AiConfigurationViewModel>.Instance),
            ImmediateUiDispatcher.Instance, new ClipboardService(ImmediateUiDispatcher.Instance,
                NullLogger<ClipboardService>.Instance), new FloatingMessageService(), NullLogger<AiChatViewModel>.Instance);

    private async Task<ChatConfiguration?> LoadAsync() => ChatConfiguration.Resolve(await Configuration.LoadSettingsAsync());

    private async Task<ChatConfiguration> SaveAsync(string url, string model, string? key,
        ChatProvider provider = ChatProvider.OpenAiCompatible, ChatGeneration? generation = null)
    {
        var settings = ChatSettings.Empty.WithProvider(new(Guid.Empty, "", url, provider, [new(model)], model));
        return ChatConfiguration.Resolve(await Configuration.SaveSettingsAsync(
            settings with { Generation = generation ?? new() }, Guid.Empty, key))!;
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

    private AgentLoop NewLoop(ILlmClient client, IChatSessionStore store)
    {
        var registry = new AgentToolRegistry([]);
        var executor = new AgentToolExecutor(registry, new JsonlAgentAuditLogger(Paths, "test"),
            NullLogger<AgentToolExecutor>.Instance);
        return new(client, store, registry, executor,
            new BuildInstanceWorkflow(executor, registry, NullLogger<BuildInstanceWorkflow>.Instance),
            NullLogger<AgentLoop>.Instance);
    }

    private sealed class TestHandler(string response, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public string? Url { get; private set; }
        public string? Authorization { get; private set; }
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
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

        public Task RenameAsync(Guid id, string title, CancellationToken token) => inner.RenameAsync(id, title, token);
        public Task DeleteAsync(Guid id, CancellationToken token) => inner.DeleteAsync(id, token);
        public Task ClearAsync(CancellationToken token) => inner.ClearAsync(token);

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
