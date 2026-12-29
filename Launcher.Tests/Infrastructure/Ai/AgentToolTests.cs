/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Net;
using System.Text.Json;
using Launcher.Application.Services;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;
using Launcher.Infrastructure;
using Launcher.Infrastructure.Ai;
using Launcher.Infrastructure.Modrinth;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed class AgentToolTests : TestTempDirectory
{
    private const string Plan = "Fresh: Minecraft official, Fabric stable, API basic. Alpha for speed, Beta for display.";
    private readonly FakeGameInstanceService instances = new();
    private readonly Catalog catalog = new();
    private readonly Script script = new();
    private readonly List<AgentEvent> events = [];
    private LauncherPathProvider Paths => new(TempRoot, TempRoot);
    private JsonlChatSessionStore History => new(Paths, NullLogger<JsonlChatSessionStore>.Instance);
    private IEnumerable<AgentEvent> Approvals => events.Where(e => e.Kind == AgentEventKind.ApprovalRequested);
    private IEnumerable<ToolExecution> Results => events.Where(e => e.Kind == AgentEventKind.ToolExecutionEnd).Select(e => e.Tool!);
    private string Audit => string.Concat(Directory.GetFiles(Path.Combine(Paths.AiDataDirectory, "audit"),
        "audit-??????.jsonl").Select(File.ReadAllText));

    [Fact]
    public async Task CompleteWorkflowUsesResolvedVersionsSerialCallsAndDurableDecisions()
    {
        Prepare();
        script.Call("install_mod", new { instanceName = "Fresh", versionId = "a" });
        script.Call("install_mod", new { instanceName = "Fresh", versionId = "b" });
        script.Call("get_instance_mods", new { instanceName = "Fresh" });
        var saved = await RunAsync(e => e.Tool!.Name == "install_mod" ? ApprovalDecision.Session : ApprovalDecision.Once);

        Assert.All(Results, result => Assert.Equal(ToolStage.Completed, result.Stage));
        Assert.Equal(ChatError.None, events.Last().Error);
        Assert.Contains(events, e => e.Kind == AgentEventKind.Reasoning);
        Assert.Equal("official", instances.LastMinecraftVersion);
        Assert.Equal(LoaderKind.Fabric, instances.LastLoader);
        Assert.Equal("stable", instances.LastLoaderVersion);
        Assert.True(instances.LastInstallFabricApi);
        Assert.Equal("lib", instances.LastFabricApiVersionId);
        Assert.Equal(new[] { "a", "b" }, catalog.Installed);
        Assert.Equal(0, instances.DeleteCallCount);
        Assert.Collection(Approvals,
            e => Assert.Equal(2, e.Tool!.Preview!.PlannedMods!.Length),
            e => Assert.Equal(2048, e.Tool!.Preview!.Size));

        var tools = saved.Messages.Where(m => m.Role == ChatRole.Tool).ToArray();
        Assert.Equal(10, tools.Length);
        Assert.Equal(new ApprovalDecision?[] { ApprovalDecision.Once, ApprovalDecision.Session, ApprovalDecision.Session },
            tools.SelectMany(m => m.Parts).Where(p => p.Kind == ChatPartKind.Approval).Select(p => p.Approval));
        Assert.Contains("automatic.jar", tools[^1].Parts[0].Tool!.Result);
        Assert.Contains("\"verified\":true", tools[^1].Parts[0].Tool!.Result);
        var last = script.Requests.Last();
        Assert.Equal("auto", script.Requests[0].GetProperty("tool_choice").GetString());
        Assert.Equal(7, script.Requests[0].GetProperty("tools").GetArrayLength());
        Assert.False(last.TryGetProperty("tools", out _));
        var wire = last.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal("system", wire[0].GetProperty("role").GetString());
        var approved = tools.SkipWhile(m => m.Parts[0].Tool!.Name != "create_instance").ToArray();
        Assert.DoesNotContain("sk-sensitive", last.GetRawText());
        for (var i = 0; i < approved.Length; i++)
        {
            var call = wire[2 * i + 2].GetProperty("tool_calls")[0];
            var answer = wire[2 * i + 3];
            Assert.Equal("tool", answer.GetProperty("role").GetString());
            Assert.Equal(call.GetProperty("id").GetString(), answer.GetProperty("tool_call_id").GetString());
            Assert.Equal(approved[i].Parts[0].Tool!.Arguments, call.GetProperty("function").GetProperty("arguments").GetString());
        }
        Assert.DoesNotContain("private-reasoning", last.GetRawText());
        Assert.DoesNotContain("private-reasoning", JsonSerializer.Serialize(saved));
        var audit = Audit;
        Assert.Contains("automatic.jar", audit);
        Assert.Contains("Alpha release-a", audit);
        Assert.Contains("\"decision\":\"session\"", audit);
        Assert.DoesNotContain("sk-sensitive", audit);
    }

    [Fact]
    public async Task ReasoningOnlyAfterVerificationKeepsInstanceAndProvidesFileSummary()
    {
        Prepare();
        foreach (var version in new[] { "a", "b" })
            script.Call("install_mod", new { instanceName = "Fresh", versionId = version });
        script.Call("get_instance_mods", new { instanceName = "Fresh" });
        script.ReasoningOnly();
        var saved = await RunAsync(_ => ApprovalDecision.Once);
        Assert.Single(instances.CreatedInstances);
        Assert.Equal(0, instances.DeleteCallCount);
        var summary = Assert.Single(saved.Messages.Last().Parts);
        Assert.Equal(ChatPartKind.Verification, summary.Kind);
        Assert.Contains("automatic.jar", summary.Text);
        Assert.Contains("b.jar", summary.Text);
        Assert.Equal(ChatError.None, events.Last().Error);
    }

    [Fact]
    public async Task BetaOnlyProjectAndRevisedPlanRecoverFromStaleVersionWithoutWritingIt()
    {
        catalog.BetaOnly = true;
        Prepare(version: "obsolete");
        script.Call("create_instance", new { instanceName = "Fresh", versionIds = new[] { "beta-a" } },
            "Fresh: Minecraft official, Fabric stable, API basic. Alpha only (beta).");
        script.Call("install_mod", new { instanceName = "Fresh", versionId = "b" });
        script.Text("I am done before verification.");
        script.Call("install_mod", new { instanceName = "Fresh", versionId = "beta-a" });
        script.Call("get_instance_mods", new { instanceName = "Fresh" });
        await RunAsync(_ => ApprovalDecision.Once);

        var install = script.Requests.First(r => r.TryGetProperty("tools", out var tools)
            && tools.GetArrayLength() == 1 && tools[0].GetProperty("function").GetProperty("name").GetString() == "install_mod");
        Assert.DoesNotContain("obsolete", install.GetRawText());
        var fields = install.GetProperty("tools")[0].GetProperty("function").GetProperty("parameters").GetProperty("properties");
        Assert.Equal("Fresh", Assert.Single(fields.GetProperty("instanceName").GetProperty("enum").EnumerateArray()).GetString());
        Assert.Equal("beta-a", Assert.Single(fields.GetProperty("versionId").GetProperty("enum").EnumerateArray()).GetString());
        var stale = Results.Single(r => r.ErrorCode == "version_not_in_approved_plan");
        Assert.Contains("\"pending\":[\"beta-a\"]", stale.Result);
        Assert.Equal(2, Approvals.Count());
        Assert.Equal("beta-a", Assert.Single(catalog.Installed));
        Assert.Contains("\"verified\":true", Results.Last().Result);
        Assert.Equal(0, instances.DeleteCallCount);
    }

    [Fact]
    public async Task DisabledToolReturnsResultAndNextTurnRetainsFailedPlanWithoutOrphanCalls()
    {
        Prepare();
        catalog.Fail = true;
        instances.DeleteHandler = (_, _) => Task.FromResult(false);
        script.Call("install_mod", new { instanceName = "Fresh", versionId = "a" });
        script.Call("list_instances", new { }, "Installation stopped.");
        script.Text("Fresh needs manual review.");
        var failed = await RunAsync(_ => ApprovalDecision.Once);
        Assert.Equal("tools_disabled", Results.Last().ErrorCode);
        Assert.Contains("tools_disabled", script.Requests.Last().GetRawText());
        Assert.Equal("Fresh needs manual review.", failed.Messages.Last().Parts[0].Text);
        Assert.Contains("delete_returned_false", Audit);
        Assert.Equal(1, instances.DeleteCallCount);

        script.ReasoningOnly();
        var retry = await RunAsync(_ => throw new InvalidOperationException(), history: failed);
        Assert.Equal(ChatError.ReasoningOnly, events.Last().Error);
        await RunAsync(_ => throw new InvalidOperationException(), history: retry);
        var messages = script.Requests.Last().GetProperty("messages").GetRawText();
        Assert.Contains("make a client", messages);
        Assert.Contains("Alpha release-a", messages);
        Assert.Contains("RollbackFailed", messages);
        Assert.Contains("manualActionRequired", messages);
        Assert.Contains("ReasoningOnly", messages);
        Assert.DoesNotContain("tool_calls", messages);
        Assert.DoesNotContain("private-reasoning", messages);
    }

    [Theory]
    [InlineData(ApprovalDecision.Rejected)]
    [InlineData(ApprovalDecision.Cancelled)]
    public async Task RejectOrStopAtApprovalNeverCreatesAnInstance(ApprovalDecision decision)
    {
        Prepare();
        var saved = await RunAsync(_ => decision);
        Assert.Single(Approvals);
        Assert.Equal(0, instances.CreateCallCount);
        Assert.Equal(decision, saved.Messages.Single(m => m.Parts.Any(p => p.Kind == ChatPartKind.Approval))
            .Parts.Last().Approval);
        if (decision == ApprovalDecision.Rejected)
        {
            Assert.False(script.Requests.Last().TryGetProperty("tools", out _));
            Assert.Contains("user_rejected_stop_or_ask", script.Requests.Last().GetRawText());
        }
        else
        {
            Assert.Equal(ChatError.Stopped, events.Last().Error);
            Assert.Equal(ToolStage.Cancelled, Results.Last().Stage);
        }
    }

    [Theory]
    [InlineData("interrupted")]
    [InlineData("download-failed")]
    [InlineData("unverified")]
    [InlineData("changed")]
    [InlineData("delete-throws")]
    [InlineData("reject-install")]
    [InlineData("outside-plan")]
    public async Task RollbackIsLimitedToTheUnchangedInstanceFromThisRun(string scenario)
    {
        var original = new GameInstance { Name = "Keep", InstanceDirectory = "Existing" };
        instances.CreatedInstances.Add(original);
        Prepare();
        if (scenario != "unverified")
            script.Call("install_mod", new { instanceName = "Fresh", versionId = scenario == "outside-plan" ? "x" : "a" });
        catalog.Fail = scenario == "download-failed";
        if (scenario == "delete-throws")
        {
            catalog.Fail = true;
            instances.DeleteHandler = (_, _) => throw new IOException("secret-failure");
        }
        var saved = await RunAsync(e =>
        {
            if (e.Tool!.Name == "install_mod")
            {
                if (scenario == "changed")
                    instances.CreatedInstances[1] = new GameInstance
                    {
                        Name = "Fresh", InstanceDirectory = instances.CreatedInstances[1].InstanceDirectory
                    };
                if (scenario == "reject-install")
                    return ApprovalDecision.Rejected;
                if (scenario == "interrupted")
                    return ApprovalDecision.Cancelled;
            }
            return ApprovalDecision.Once;
        });
        Assert.Equal(1, instances.CreateCallCount);
        Assert.Same(original, instances.CreatedInstances[0]);
        Assert.Empty(catalog.Installed);
        var rollback = Assert.Single(saved.Messages.SelectMany(m => m.Parts).Where(p => p.Kind == ChatPartKind.Rollback));
        var failed = scenario is "changed" or "delete-throws";
        Assert.Equal(failed ? ChatError.RollbackFailed : ChatError.RolledBack, rollback.Error);
        Assert.Equal(scenario == "changed" ? 0 : 1, instances.DeleteCallCount);
        var rollbackLine = Audit.Split('\n').Single(line => line.Contains("\"toolName\":\"rollback\""));
        Assert.Contains(failed ? "\"status\":\"failed\"" : "\"status\":\"completed\"", rollbackLine);
        Assert.Contains(failed ? "\"errorCode\":\"rollback_failed\"" : "\"errorCode\":null", rollbackLine);
        Assert.Contains(failed ? "\"removed\":false" : "\"removed\":true", rollbackLine);
        Assert.Contains("\"decision\":\"automatic\"", rollbackLine);
        Assert.DoesNotContain("secret-failure", Audit);
        if (scenario == "download-failed")
            Assert.Contains("automatic.jar", Audit);
        if (scenario == "reject-install")
        {
            Assert.Equal(ToolStage.Rejected, Results.Last().Stage);
            Assert.Contains("\"instanceRemoved\":true", Results.Last().Result);
            Assert.False(script.Requests.Last().TryGetProperty("tools", out _));
            Assert.Contains("\"decision\":\"rejected\"", Audit);
        }
        if (scenario == "outside-plan")
            Assert.Single(Approvals);
    }

    [Theory]
    [InlineData("I will look for mods", "a", "present_visible_plan_first")]
    [InlineData("Fresh: Minecraft official, Fabric stable, API basic. Alpha only.", "a", "present_visible_plan_first")]
    [InlineData(Plan, "alpha-a", "unknown_version")]
    [InlineData(Plan, "invented", "unknown_version")]
    public async Task NoApprovalForUntrustedPreflight(string plan, string version, string reason)
    {
        Prepare(plan, version);
        await RunAsync(_ => ApprovalDecision.Once);
        Assert.Equal(reason, Results.Last().ErrorCode);
        Assert.Empty(Approvals);
        Assert.Equal(0, instances.CreateCallCount);
    }

    [Fact]
    public async Task StandalonePlanRequestsApprovalThroughASeparateToolCall()
    {
        Prepare(separatePlan: true);
        await RunAsync(_ => ApprovalDecision.Rejected);
        Assert.Single(Approvals);
        var request = script.Requests[^2];
        Assert.Equal("create_instance", Assert.Single(request.GetProperty("tools").EnumerateArray())
            .GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("tool", request.GetProperty("messages").EnumerateArray().Last().GetProperty("role").GetString());
        Assert.DoesNotContain("present_visible_plan_first", request.GetRawText());
        Assert.Equal(0, instances.CreateCallCount);
    }

    [Fact]
    public async Task UnavailableAuditStopsWriteBeforeDispatch()
    {
        Prepare();
        await RunAsync(_ => ApprovalDecision.Once, new FailedWriteAudit());
        Assert.Single(Approvals);
        Assert.Equal(0, instances.CreateCallCount);
        Assert.Equal(ChatError.Audit, events.Last().Error);
    }

    [Fact]
    public async Task AuditFailureAfterCreationRollsBackAndStopsBeforeNextTool()
    {
        Prepare();
        script.Call("install_mod", new { instanceName = "Fresh", versionId = "a" });
        var saved = await RunAsync(_ => ApprovalDecision.Once, new FailedWriteAudit(afterExecution: true));
        Assert.Equal(ChatError.Audit, events.Last().Error);
        Assert.Empty(instances.CreatedInstances);
        Assert.Equal(1, instances.DeleteCallCount);
        Assert.Empty(catalog.Installed);
        Assert.Equal("create_instance", Results.Last().Name);
        Assert.Contains(saved.Messages.Last().Parts, part => part.Error == ChatError.RolledBack);
    }

    [Fact]
    public async Task RepeatedReadOnlyCallsStopAtTheStepLimit()
    {
        for (var i = 0; i <= AgentLoop.MaximumSteps; i++)
            script.Call("list_instances", new { });
        var saved = await RunAsync(_ => throw new InvalidOperationException());
        Assert.Equal(ChatError.StepLimit, events.Last().Error);
        Assert.Equal(AgentLoop.MaximumSteps, saved.Messages.Count(m => m.Role == ChatRole.Tool));
        Assert.Equal(ChatRole.Tool, saved.Messages.Last().Role);
        Assert.Empty(Approvals);
    }

    private void Prepare(string plan = Plan, string version = "a", bool separatePlan = false)
    {
        script.Call("get_latest_versions", new { });
        script.Call("list_instances", new { });
        foreach (var project in new[] { "a", "b" })
        {
            script.Call("search_mods", new { query = "sk-sensitive-" + project });
            script.Call("get_mod_versions", new { projectId = project });
        }
        if (separatePlan)
        {
            script.Call("create_instance", new { instanceName = "Fresh", versionIds = new[] { version, "b" } });
            script.Text(plan);
        }
        script.Call("create_instance", new { instanceName = "Fresh", versionIds = new[] { version, "b" } },
            separatePlan ? "" : plan);
    }

    private async Task<ChatSession> RunAsync(Func<AgentEvent, ApprovalDecision> decide, IAgentAuditLogger? audit = null,
        ChatSession? history = null)
    {
        var settings = new TestSettingsService(new());
        var loader = new FakeLoaderProvider { Kind = LoaderKind.Fabric, LoaderVersions = [new("preview", false), new("stable")] };
        using var http = new HttpClient(script);
        var registry = new AgentToolRegistry([
            new LatestVersionsTool(catalog, [loader], new ModrinthService(http), settings),
            new ListInstancesTool(instances, settings, catalog), new SearchModsTool(catalog), new ModVersionsTool(catalog),
            new InstanceModsTool(instances, settings, catalog), new CreateInstanceTool(instances, settings, catalog),
            new InstallModTool(instances, settings, catalog, catalog, catalog)
        ]);
        using var client = new OpenAiStreamingClient(http, new DpapiChatConfigurationStore(Paths, NullLogger<DpapiChatConfigurationStore>.Instance),
            NullLogger<OpenAiStreamingClient>.Instance);
        var loop = new AgentLoop(client, History, registry, audit ?? new JsonlAgentAuditLogger(Paths, "test"),
            NullLogger<AgentLoop>.Instance);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var session = history ?? ChatSession.Create();
        await loop.RunAsync(session, new("http://localhost:11434/v1", "model", false), history is null ? "make a client" : "继续", e =>
        {
            events.Add(e);
            if (e.Kind != AgentEventKind.ApprovalRequested)
                return;
            var decision = decide(e);
            if (decision == ApprovalDecision.Cancelled)
                cancel.Cancel();
            else
                loop.Decide(e.Message!.Id, decision);
        }, cancel.Token);
        Assert.Equal(AgentEventKind.AgentSettled, events.Last().Kind);
        return await History.LoadAsync(session.Id);
    }

    private sealed class FailedWriteAudit(bool afterExecution = false) : IAgentAuditLogger
    {
        public Task AppendAsync(AgentAuditEntry entry) =>
            entry.ToolName == "create_instance" && (entry.Status == ToolStage.Completed) == afterExecution
                ? throw new IOException() : Task.CompletedTask;
    }

    private sealed class Script : HttpMessageHandler
    {
        private readonly Queue<string> responses = [];
        public List<JsonElement> Requests { get; } = [];

        private static string Chunk(object delta, string? finish_reason = null) =>
            "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta, finish_reason } } }) + "\n\n";

        public void Text(string content) => responses.Enqueue(Chunk(new { content }, "stop"));
        public void ReasoningOnly() => responses.Enqueue(Chunk(new { reasoning_content = "private-reasoning" }, "stop"));

        public void Call(string name, object args, string text = "")
        {
            var data = JsonSerializer.Serialize(args);
            var id = $"call_{responses.Count}";
            responses.Enqueue(Chunk(new { reasoning_content = "private-reasoning" }) + Chunk(new { content = text }) +
                Chunk(new { tool_calls = new[] { new { index = 0, id, function = new { name, arguments = data[..1] } } } }) +
                Chunk(new { tool_calls = new[] { new { index = 0, function = new { arguments = data[1..] } } } }, "tool_calls"));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = new StringContent(
                    """[{"id":"lib","version_number":"basic","version_type":"release","files":[{}]}]""") };
            Requests.Add(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct)));
            var answer = responses.TryDequeue(out var next) ? next : Chunk(new { content = "summary" }, "stop");
            return new(HttpStatusCode.OK) { Content = new StringContent(answer + "data: [DONE]\n\n") };
        }
    }

    private sealed class Catalog : IResourceCatalogService, IResourceDependencyPlanningService, IModService, IGameVersionService
    {
        public bool Fail { get; set; }
        public bool BetaOnly { get; set; }
        public List<string> Installed { get; } = [];
        private readonly List<LocalMod> mods = [new() { FileName = "library.jar", IsEnabled = true }];

        public Task<IReadOnlyList<MinecraftVersionInfo>> GetVersionsAsync(DownloadSourcePreference preference,
            CancellationToken ct, int limit) => Task.FromResult<IReadOnlyList<MinecraftVersionInfo>>([
                new("snapshot", "snapshot", false), new("official", "release", false)
            ]);

        public Task<ResourceCatalogSearchResult> SearchModsAsync(ResourceCatalogSearchRequest request, CancellationToken ct)
        {
            var id = request.Query[^1..];
            return Task.FromResult(new ResourceCatalogSearchResult
            {
                Projects = [new() { ProjectId = id, Title = id == "a" ? "Alpha" : "Beta", Source = ResourceProjectSource.Modrinth }]
            });
        }

        public Task<ResourceProjectVersionsResult> GetProjectVersionsAsync(ResourceProjectVersionsRequest request,
            CancellationToken ct)
        {
            ResourceProjectVersion Version(string id, string type) => new()
            {
                VersionId = id, VersionNumber = type + "-" + id, VersionType = type, FileName = id + ".jar",
                ExpectedFileSize = 2048, Loaders = ["fabric"], GameVersions = ["official"]
            };
            return Task.FromResult(new ResourceProjectVersionsResult
            {
                Versions = BetaOnly && request.ProjectId == "a"
                    ? [Version("beta-a", "beta")]
                    : [Version(request.ProjectId, "release"), Version("beta-" + request.ProjectId, "beta"),
                        Version("alpha-" + request.ProjectId, "alpha")]
            });
        }

        public Task<ResourceDependencyInstallPlan> CreatePlanAsync(ResourceProjectVersion version, GameInstance instance,
            CancellationToken ct) => Task.FromResult(new ResourceDependencyInstallPlan([], mods.Count > 1 ? [] :
                [new(new(), null, null, ResourceDependencyRequirementState.Missing)]));

        public Task InstallRequiredDependenciesAsync(IReadOnlyList<ResourceDependencyInstallCandidate> dependencies,
            GameInstance instance, IProgress<ResourceDependencyInstallProgress>? progress, CancellationToken cancellationToken)
        {
            mods.Add(new() { FileName = "automatic.jar", IsEnabled = true });
            return Task.CompletedTask;
        }

        public Task<string> InstallProjectVersionAsync(ResourceProjectVersion version, GameInstance instance, CancellationToken ct)
        {
            if (Fail)
                throw new IOException("secret-failure");
            Installed.Add(version.VersionId);
            mods.Add(new() { FileName = version.FileName, IsEnabled = true });
            return Task.FromResult(version.FileName);
        }

        public Task<IReadOnlyList<LocalMod>> GetModsAsync(GameInstance instance, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LocalMod>>(mods.ToArray());

        public Task<string> DownloadProjectVersionAsync(ResourceProjectVersion version, string path, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> ProjectVersionDownloadExistsAsync(ResourceProjectVersion version, string path, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> ProjectVersionInstallExistsAsync(ResourceProjectVersion version, GameInstance instance, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<LocalMod> ImportAsync(GameInstance instance, string path, bool overwrite, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task SetEnabledAsync(LocalMod mod, bool enabled, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteAsync(LocalMod mod, CancellationToken ct) => throw new NotSupportedException();
    }
}
