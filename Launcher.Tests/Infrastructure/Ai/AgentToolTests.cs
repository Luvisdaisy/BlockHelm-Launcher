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

public sealed partial class AgentToolTests : TestTempDirectory
{
    private const string DefaultTarget = "Minecraft official · Fabric 0.17.0 · Fabric API basic";
    private const string Plan = "Fresh\n" + DefaultTarget + "\nAlpha release-a for speed, Beta release-b for display.";
    private readonly FakeGameInstanceService instances = new();
    private readonly Catalog catalog = new();
    private readonly LauncherSettings settings = new();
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
        var requestsAtApproval = 0;
        var saved = await RunAsync(_ =>
        {
            requestsAtApproval = script.Requests.Count;
            script.Offline = true;
            return ApprovalDecision.Once;
        });
        Assert.Equal(requestsAtApproval, script.Requests.Count);

        Assert.All(Results, result => Assert.Equal(ToolStage.Completed, result.Stage));
        Assert.Equal(ChatError.None, events.Last().Error);
        Assert.Contains(events, e => e.Kind == AgentEventKind.Reasoning);
        Assert.Equal("official", instances.LastMinecraftVersion);
        Assert.Equal(LoaderKind.Fabric, instances.LastLoader);
        Assert.Equal("0.17.0", instances.LastLoaderVersion);
        Assert.True(instances.LastInstallFabricApi);
        Assert.Equal("lib", instances.LastFabricApiVersionId);
        Assert.Equal(new[] { "a", "b" }, catalog.Installed);
        Assert.Equal(0, instances.DeleteCallCount);
        var build = Assert.Single(Approvals).Tool!;
        Assert.Equal("create_instance", build.Name);
        Assert.Equal(new[] { "Alpha release-a", "Beta release-b" }, build.Preview!.PlannedMods);

        var tools = saved.Messages.Where(m => m.Role == ChatRole.Tool).ToArray();
        Assert.Equal(10, tools.Length);
        Assert.Equal(new ApprovalDecision?[] { ApprovalDecision.Once },
            tools.SelectMany(m => m.Parts).Where(p => p.Kind == ChatPartKind.Approval).Select(p => p.Approval));
        Assert.Contains("automatic.jar", tools[^1].Parts[0].Tool!.Result);
        Assert.Contains("\"verified\":true", tools[^1].Parts[0].Tool!.Result);
        Assert.Equal("auto", script.Requests[0].GetProperty("tool_choice").GetString());
        var initialTools = script.Requests[0].GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToArray();
        Assert.Contains("resolve_target_versions", initialTools);
        Assert.Contains("list_minecraft_versions", initialTools);
        Assert.Contains("get_loader_versions", initialTools);
        Assert.DoesNotContain("install_mod", initialTools);
        Assert.DoesNotContain("create_instance", initialTools);
        Assert.Equal(new[] { "create_instance", "install_mod", "install_mod", "get_instance_mods" },
            tools.SkipWhile(m => m.Parts[0].Tool!.Name != "create_instance").Select(m => m.Parts[0].Tool!.Name));
        foreach (var toolMessage in tools)
        {
            var index = saved.Messages.ToList().FindIndex(m => m.Id == toolMessage.Id);
            Assert.True(index > 0);
            var call = Assert.Single(saved.Messages[index - 1].Parts.Where(p => p.Kind == ChatPartKind.ToolCall)).Tool!;
            Assert.Equal(toolMessage.Parts[0].Tool!.CallId, call.CallId);
            Assert.Equal(toolMessage.Parts[0].Tool!.Arguments, call.Arguments);
        }
        Assert.Equal(ChatPartKind.Verification, saved.Messages.Last().Parts[0].Kind);
        Assert.Contains("automatic.jar", saved.Messages.Last().Parts[0].Text);
        script.Offline = false;
        await RunAsync(_ => throw new InvalidOperationException(), history: saved);
        Assert.DoesNotContain("sk-sensitive", script.Requests.Last().GetRawText());
        Assert.DoesNotContain("host_", script.Requests.Last().GetRawText());
        Assert.DoesNotContain("private-reasoning", JsonSerializer.Serialize(saved));
        var audit = Audit;
        Assert.Contains("automatic.jar", audit);
        Assert.Contains("Alpha release-a", audit);
        var installs = audit.Split('\n').Where(line => line.Contains("\"toolName\":\"install_mod\"")).ToArray();
        Assert.Equal(4, installs.Length);
        Assert.All(installs, line =>
        {
            Assert.Contains("\"risk\":\"write\"", line);
            Assert.Contains("\"decision\":\"approved_plan\"", line);
        });
        Assert.DoesNotContain("sk-sensitive", audit);
    }

    // 5b889569: the assistant presented the plan alongside another resolve, before listing instances.
    [Fact]
    public async Task Replay5b889569KeepsFiveChoicesThroughRepeatedResolveAndLateList()
    {
        const string name = "LowSpec-1201";
        const string target = "Minecraft 1.20.1 · Fabric 0.20.1 · Fabric API 0.92.13+1.20.1";
        catalog.ReplayMods = new()
        {
            ["AANobbMI"] = ("Sodium", "OihdIimA", "mc1.20.1-0.5.13-fabric"),
            ["gvQqBUqZ"] = ("Lithium", "iEcXOkz4", "mc1.20.1-0.11.4-fabric"),
            ["uXXizFIs"] = ("FerriteCore", "unerR5MN", "6.0.1"),
            ["NNAgCjsB"] = ("Entity Culling", "UwqQdksx", "1.12.3"),
            ["mOgUt4GM"] = ("Mod Menu", "lEkperf6", "7.2.2")
        };
        var resolve = new { minecraftVersion = "1.20.1", loader = "fabric", fabricApiVersion = "yrEIcolH" };
        var ids = catalog.ReplayMods.Values.Select(m => m.Id).ToArray();
        script.Call("resolve_target_versions", resolve);
        foreach (var projectId in catalog.ReplayMods.Keys)
        {
            script.Call("search_mods", new { query = projectId });
            script.Call("get_mod_versions", new { projectId });
        }
        script.Call("resolve_target_versions", resolve, $"**实例名称**: `{name}`\n```text\n{target}\n```\n" +
            string.Join("\n", catalog.ReplayMods.Values.Select(m => $"**{m.Title}**: `{m.Id}` ({m.Number}) - 优化")));
        script.Call("list_instances", new { });
        script.Call("create_instance", new { instanceName = name, versionIds = ids });
        await RunAsync(_ => ApprovalDecision.Once);

        Assert.All(Results, r => Assert.Null(r.ErrorCode));
        Assert.Single(Results.Where(t => t.Name == "resolve_target_versions").Select(t => t.Result).Distinct());
        var snapshot = Assert.Single(Approvals).Tool!.Preview!.Plan!;
        Assert.Equal("1.20.1", snapshot.Minecraft);
        Assert.Equal(ids, snapshot.Mods.Select(m => m.VersionId));
        Assert.Equal(ids, catalog.Installed);
        Assert.Contains("\"verified\":true", Results.Last().Result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replay5b889569ResumesDraftOrLegacyResultsFromJsonlWithFreshApproval(bool structured)
    {
        script.Call("resolve_target_versions", new { minecraftVersion = "1.21.8", loaderVersion = "0.16.0" });
        script.Call("search_mods", new { query = "a" });
        script.Call("get_mod_versions", new { projectId = "a" });
        // Repeated queries can reuse dictionary slots in reverse order. The tool's chosen ID wins.
        script.Call("get_mod_versions", new { projectId = "a" });
        var selection = new { instanceName = "Fresh", versionIds = new[] { "a" }, targetId = "t1" };
        if (structured)
            script.Call("prepare_instance", selection);
        script.Text("Alpha release-a");
        var saved = await RunAsync(_ => throw new InvalidOperationException(), prompt: "低配电脑，先不安装");
        Assert.Empty(Approvals);
        Assert.Contains("\"gameVersions\":[\"1.21.8\"]", Results.Last(t => t.Name == "get_mod_versions").Result);
        var restored = new AgentToolContext();
        restored.Build.Discovery.Restore(saved);
        Assert.Equal("a", Assert.Single(restored.Build.Discovery.Candidates()).VersionId);
        Assert.Null(restored.Build.Approved);
        Assert.Null(restored.Instances);
        var draft = Results.Last().Preview?.Plan;
        var start = Results.Count();
        if (!structured)
            script.Call("resolve_target_versions", new { });
        script.Call("list_instances", new { });
        script.Call("create_instance", structured ? (object)new { planId = draft!.PlanId } : selection);
        await RunAsync(_ => ApprovalDecision.Once, history: saved, prompt: "执行");

        var plan = Assert.Single(Approvals).Tool!.Preview!.Plan!;
        Assert.Equal("1.21.8", plan.Minecraft);
        Assert.Equal("0.16.0", plan.LoaderVersion);
        if (structured)
        {
            Assert.Equal(draft!.PlanId, plan.PlanId);
            Assert.Equal(draft.Hash, plan.Hash);
        }
        Assert.Equal(structured ? 4 : 5, Results.Skip(start).Count());
        Assert.All(Results, t => Assert.Null(t.ErrorCode));
        Assert.Contains("\"verified\":true", Results.Last().Result);
        Assert.Equal("a", Assert.Single(catalog.Installed));
        Assert.Contains(plan.Hash, Audit);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("directory")]
    [InlineData("selection")]
    [InlineData("artifact")]
    public async Task DraftChangesAreRejectedBeforeAnyWrite(string change)
    {
        script.Call("resolve_target_versions", new { });
        script.Call("search_mods", new { query = "a" });
        script.Call("get_mod_versions", new { projectId = "a" });
        script.Call("prepare_instance", new { targetId = "t1", instanceName = "Fresh", versionIds = new[] { "a" } });
        var saved = await RunAsync(_ => throw new InvalidOperationException());
        var id = Results.Last().Preview!.Plan!.PlanId;
        catalog.BetaOnly = change == "version";
        if (change == "artifact")
            catalog.Size++;
        script.Call("list_instances", new { });
        script.Call("create_instance", new { planId = id, instanceName = change == "selection" ? "Other" : "Fresh" });
        await RunAsync(_ =>
        {
            settings.MinecraftDirectory = "changed";
            return ApprovalDecision.Once;
        }, history: saved);
        Assert.Equal(change == "directory" ? 1 : 0, Approvals.Count());
        Assert.Equal(change == "version" ? "version_changed" : "plan_changed", Results.Last().ErrorCode);
        Assert.Contains("details", Results.Last().Result);
        Assert.Equal(0, instances.CreateCallCount);
    }

    [Fact]
    public async Task FailedResolutionKeepsDiscoveryButRequiresExplicitRecoveryBeforeWrite()
    {
        script.Call("resolve_target_versions", new { });
        script.Call("search_mods", new { query = "a" });
        script.Call("get_mod_versions", new { projectId = "a" });
        script.Call("resolve_target_versions", new { loader = "unknown" });
        script.Call("resolve_target_versions", new { minecraftVersion = "official" });
        var selection = new { targetId = "t1", instanceName = "Fresh", versionIds = new[] { "a" } };
        script.Call("create_instance", selection);
        script.Call("list_instances", new { });
        script.Call("create_instance", selection);
        await RunAsync(_ => ApprovalDecision.Rejected);
        Assert.Equal("list_instances_first", Results.ElementAt(5).ErrorCode);
        Assert.Equal("a", Assert.Single(Assert.Single(Approvals).Tool!.Preview!.Plan!.Mods).VersionId);
        Assert.Empty(instances.CreatedInstances);
    }

    [Fact]
    public async Task DiscoveryValidatesOptionsAndAllowsPagingWithoutChangingTarget()
    {
        script.Call("resolve_target_versions", new { });
        script.Call("list_minecraft_versions", new { type = "invalid" });
        script.Call("list_minecraft_versions", new { limit = 0 });
        script.Call("get_loader_versions", new { });
        script.Call("get_loader_versions", new { minecraftVersion = "1.21.8", limit = 2 });
        script.Call("get_loader_versions", new { minecraftVersion = "1.21.8", limit = 2, offset = 2 });
        script.Call("list_instances", new { });
        script.Call("create_instance", new { instanceName = "Fresh", versionIds = Array.Empty<string>() }, "Fresh\n" + DefaultTarget);
        await RunAsync(_ => ApprovalDecision.Rejected);
        Assert.Equal(new[] { "invalid_arguments", "invalid_arguments", "missing_arguments" },
            Results.Skip(1).Take(3).Select(r => r.ErrorCode));
        Assert.Contains("\"nextOffset\":2", Results.ElementAt(4).Result);
        Assert.Contains("0.16.0", Results.ElementAt(5).Result);
        Assert.Equal("official", Assert.Single(Approvals).Tool!.Preview!.Minecraft);
    }

    [Fact]
    public async Task HistoricalTargetUsesDiscoveredLowerBoundAndPinnedApiThroughApprovalAndCreation()
    {
        script.Call("list_minecraft_versions", new { query = "1.21", type = "release", limit = 1 });
        script.Call("get_loader_versions", request => new
        {
            minecraftVersion = LastResult(request).GetProperty("versions")[0].GetProperty("id").GetString()
        });
        // The scripted model chooses the lowest available stable version satisfying 0.16.0+.
        script.Call("resolve_target_versions", request =>
        {
            var result = LastResult(request);
            var loader = result.GetProperty("loaderVersions").EnumerateArray()
                .Where(v => v.GetProperty("isStable").GetBoolean())
                .Select(v => Version.Parse(v.GetProperty("version").GetString()!))
                .Where(v => v >= new Version(0, 16, 0)).Min();
            var api = result.GetProperty("fabricApiVersions").EnumerateArray()
                .Single(v => v.GetProperty("versionNumber").GetString() == "0.129+1.21.8");
            return new
            {
                minecraftVersion = result.GetProperty("minecraftVersion").GetString(), loader = "fabric",
                loaderVersion = loader!.ToString(), fabricApiVersion = api.GetProperty("versionId").GetString()
            };
        });
        script.Call("list_instances", new { });
        script.Call("create_instance", new { instanceName = "Fresh", versionIds = Array.Empty<string>() },
            "Fresh\nMinecraft 1.21.8 · Fabric 0.16.0 · Fabric API 0.129+1.21.8");
        await RunAsync(_ => ApprovalDecision.Once);

        Assert.All(Results, r => Assert.Equal(ToolStage.Completed, r.Stage));
        Assert.Contains("1.21.8", Assert.Single(script.ApiRequests).Query);
        Assert.Equal("1.21.8", instances.LastMinecraftVersion);
        Assert.Equal("0.16.0", instances.LastLoaderVersion);
        Assert.Equal("pinned", instances.LastFabricApiVersionId);
        var preview = Assert.Single(Approvals).Tool!.Preview!;
        Assert.Equal(LoaderKind.Fabric, preview.LoaderKind);
        Assert.Equal("0.129+1.21.8", preview.FabricApi);
        Assert.Contains("0.129+1.21.8", script.Requests.Last().GetProperty("messages")[0].GetProperty("content").GetString());

        static JsonElement LastResult(JsonElement request) => JsonSerializer.Deserialize<JsonElement>(
            request.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!);
    }

    [Theory]
    [InlineData("minecraftVersion", "1.21.80", "minecraft_version_not_found")]
    [InlineData("loaderVersion", "0.16", "loader_version_not_found")]
    [InlineData("fabricApiVersion", "LIB", "fabric_api_version_not_found")]
    [InlineData("loader", "quilt", "unsupported_loader")]
    [InlineData("loader", "unknown", "unsupported_loader")]
    public async Task FailedResolutionNeverFallsBackToAPreviousTarget(string field, string value, string error)
    {
        script.Call("list_instances", new { });
        script.Call("resolve_target_versions", new { });
        script.Call("resolve_target_versions", new Dictionary<string, string> { [field] = value });
        script.Call("create_instance", new { instanceName = "Fresh", versionIds = Array.Empty<string>() }, Plan);
        await RunAsync(_ => ApprovalDecision.Once);

        var failure = Results.ElementAt(2);
        Assert.Equal(error, failure.ErrorCode);
        if (field != "loader")
            Assert.NotEmpty(JsonSerializer.Deserialize<JsonElement>(failure.Result!).GetProperty("candidates").EnumerateArray());
        Assert.Equal("resolve_target_versions_first", Results.Last().ErrorCode);
        Assert.Empty(Approvals);
        Assert.Empty(instances.CreatedInstances);
    }

    [Theory]
    [InlineData("fabric", "Fabric 0.17.0")]
    [InlineData("vanilla", "Vanilla")]
    public async Task NoApiCanCreateAndVerifyAnEmptyInstance(string loader, string label)
    {
        catalog.EmptyInstance = true;
        script.Call("resolve_target_versions", new { minecraftVersion = "1.21.8", loader, fabricApiVersion = "none" });
        script.Call("list_instances", new { });
        script.Call("create_instance", new { instanceName = "Fresh", versionIds = Array.Empty<string>() },
            $"Fresh\nMinecraft 1.21.8 · {label}");
        await RunAsync(_ => ApprovalDecision.Once);
        Assert.Single(instances.CreatedInstances);
        Assert.False(instances.LastInstallFabricApi);
        Assert.Null(instances.LastFabricApiVersionId);
        Assert.Null(Assert.Single(Approvals).Tool!.Preview!.FabricApi);
        Assert.Empty(script.ApiRequests);
        Assert.Contains("\"verified\":true", Results.Last().Result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisabledApiRejectsDirectRequirementAndRollsBackUnexpectedTransitiveInstall(bool direct)
    {
        catalog.EmptyInstance = true;
        catalog.RequiresApi = direct;
        catalog.InstallsApiTransitively = !direct;
        script.Call("resolve_target_versions", new { fabricApiVersion = "none" });
        script.Call("list_instances", new { });
        script.Call("search_mods", new { query = "a" });
        script.Call("get_mod_versions", new { projectId = "a" });
        script.Call("create_instance", new { instanceName = "Fresh", versionIds = new[] { "a" } },
            "Fresh\nMinecraft official · Fabric 0.17.0\nAlpha release-a");
        await RunAsync(_ => ApprovalDecision.Once);

        Assert.Equal("fabric_api_disabled", Results.Last().ErrorCode);
        Assert.Empty(instances.CreatedInstances);
        Assert.Equal(direct ? 0 : 1, instances.DeleteCallCount);
        if (direct)
            Assert.Empty(Approvals);
    }

    [Theory]
    [InlineData("versionId", "a-7")]
    [InlineData("versionNumber", "release-a-7")]
    public async Task ExactModOutsideRecentResultsIsScopedToHistoricalGameAndLoader(string field, string value)
    {
        catalog.EmptyInstance = true;
        script.Call("resolve_target_versions", new { minecraftVersion = "1.21.8", loader = "neoforge" });
        script.Call("search_mods", new { query = "a" });
        script.Call("get_mod_versions", new Dictionary<string, string> { ["projectId"] = "a", [field] = value });
        script.Call("list_instances", new { });
        script.Call("create_instance", new { instanceName = "Fresh", versionIds = new[] { "a-7" } },
            "Fresh\nMinecraft 1.21.8 · NeoForge 21.8.1\nAlpha release-a-7");
        await RunAsync(_ => ApprovalDecision.Once);

        Assert.All(Results, r => Assert.Equal(ToolStage.Completed, r.Stage));
        Assert.Equal("1.21.8", catalog.Search!.MinecraftVersion);
        Assert.Equal("1.21.8", catalog.Lookup!.MinecraftVersion);
        Assert.Equal(LoaderKind.NeoForge, catalog.Search.Loader);
        Assert.Equal(LoaderKind.NeoForge, catalog.Lookup.Loader);
        Assert.Equal(LoaderKind.NeoForge, instances.LastLoader);
        Assert.Empty(script.ApiRequests);
        Assert.Contains("\"selectedVersionId\":\"a-7\"", Results.ElementAt(2).Result);
        Assert.Equal("Alpha release-a-7", Assert.Single(Approvals.First().Tool!.Preview!.PlannedMods!));
        Assert.Equal("a-7", Assert.Single(catalog.Installed));
    }

    [Fact]
    public async Task DependencyRecommendationCannotUpgradePinnedApi()
    {
        catalog.RequiresApi = true;
        script.Call("resolve_target_versions", new { minecraftVersion = "1.21.8", fabricApiVersion = "pinned" });
        script.Call("list_instances", new { });
        script.Call("search_mods", new { query = "a" });
        script.Call("get_mod_versions", new { projectId = "a" });
        script.Call("create_instance", new { instanceName = "Fresh", versionIds = new[] { "a" } },
            "Fresh\nMinecraft 1.21.8 · Fabric 0.17.0 · Fabric API 0.129+1.21.8\nAlpha release-a");
        await RunAsync(_ => ApprovalDecision.Once);

        Assert.Equal("pinned", instances.LastFabricApiVersionId);
        Assert.Contains("\"verified\":true", Results.Last().Result);
        Assert.DoesNotContain("automatic.jar", Results.Last().Result);
    }

    [Fact]
    public async Task NewTargetRejectsOldChoicesAndMinecraftIdEmbeddedOnlyInApiVersion()
    {
        script.Call("resolve_target_versions", new { });
        script.Call("list_instances", new { });
        script.Call("search_mods", new { query = "a" });
        script.Call("get_mod_versions", new { projectId = "a" });
        script.Call("resolve_target_versions", new { minecraftVersion = "1.21.8", fabricApiVersion = "pinned" });
        var create = new { instanceName = "Fresh", versionIds = new[] { "a" } };
        script.Call("create_instance", create, "Fresh\nMinecraft 1.21.80 · Fabric 0.17.0 · Fabric API 0.129+1.21.8\nAlpha release-a");
        script.Call("create_instance", create, "Fresh\nMinecraft 1.21.8 · Fabric 0.17.0 · Fabric API 0.129+1.21.8\nAlpha release-a");
        await RunAsync(_ => ApprovalDecision.Once);

        Assert.Equal("present_visible_plan_first", Results.ElementAt(5).ErrorCode);
        Assert.Equal("unknown_version", Results.Last().ErrorCode);
        Assert.Contains("target_changed_choices_cleared", Results.Last().Result);
        Assert.Contains("search_mods", Results.Last().Result);
        Assert.Empty(Approvals);
        Assert.Empty(instances.CreatedInstances);
    }

    [Fact]
    public async Task UnavailableExactModDoesNotKeepOldChoicesOrAcceptIncompatibleFiles()
    {
        script.Call("resolve_target_versions", new { });
        script.Call("list_instances", new { });
        script.Call("search_mods", new { query = "a" });
        script.Call("get_mod_versions", new { projectId = "a" });
        script.Call("get_mod_versions", new { projectId = "a", versionId = "wrong-game" });
        script.Call("get_mod_versions", new { projectId = "a", versionId = "wrong-loader" });
        script.Call("create_instance", new { instanceName = "Fresh", versionIds = new[] { "a" } }, Plan);
        await RunAsync(_ => ApprovalDecision.Once);

        Assert.All(Results.Skip(4).Take(2), r => Assert.Equal("mod_version_not_found", r.ErrorCode));
        Assert.Equal("unknown_version", Results.Last().ErrorCode);
        Assert.Empty(Approvals);
    }

    [Fact]
    public async Task HostVerificationKeepsInstanceAndProvidesFileSummary()
    {
        Prepare();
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
            "Fresh\n" + DefaultTarget + "\nAlpha beta-beta-a (beta).");
        await RunAsync(_ => ApprovalDecision.Once);

        Assert.Contains(Results, t => t.Name == "create_instance" && t.ErrorCode == "unknown_version");
        var install = Assert.Single(Results.Where(t => t.Name == "install_mod"));
        Assert.Equal("beta-a", JsonSerializer.Deserialize<JsonElement>(install.Arguments).GetProperty("versionId").GetString());
        Assert.DoesNotContain("obsolete", install.Arguments);
        Assert.Single(Approvals);
        Assert.Equal("beta-a", Assert.Single(catalog.Installed));
        Assert.Contains("\"verified\":true", Results.Last().Result);
        Assert.Equal(0, instances.DeleteCallCount);
    }

    [Fact]
    public async Task HostFailureAndNextTurnRetainFailedPlanWithoutOrphanCalls()
    {
        Prepare();
        catalog.Fail = true;
        instances.DeleteHandler = (_, _) => Task.FromResult(false);
        var failed = await RunAsync(_ => ApprovalDecision.Once);
        Assert.Equal("tool_failed", Results.Last().ErrorCode);
        Assert.Equal(ChatError.Unverified, events.Last().Error);
        Assert.Contains(failed.Messages.Last().Parts, p => p.Error == ChatError.RollbackFailed);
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
    [InlineData("changed")]
    [InlineData("delete-throws")]
    [InlineData("verification-failed")]
    public async Task RollbackIsLimitedToTheUnchangedInstanceFromThisRun(string scenario)
    {
        var original = new GameInstance { Name = "Keep", InstanceDirectory = "Existing" };
        instances.CreatedInstances.Add(original);
        Prepare();
        catalog.Fail = scenario == "download-failed";
        if (scenario == "delete-throws")
        {
            catalog.Fail = true;
            instances.DeleteHandler = (_, _) => throw new IOException("secret-failure");
        }
        var saved = await RunAsync(_ => ApprovalDecision.Once, onVerify: () =>
        {
            if (scenario == "verification-failed")
                catalog.EmptyInstance = true; // Simulate the initial API file disappearing.
        }, onInstall: cancel =>
        {
            if (scenario == "changed")
                instances.CreatedInstances[1] = new GameInstance
                {
                    Name = "Fresh", InstanceDirectory = instances.CreatedInstances[1].InstanceDirectory
                };
            if (scenario == "interrupted")
                cancel.Cancel();
        });
        Assert.Equal(1, instances.CreateCallCount);
        Assert.Same(original, instances.CreatedInstances[0]);
        if (scenario == "verification-failed")
            Assert.Equal(new[] { "a", "b" }, catalog.Installed);
        else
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
        if (scenario == "verification-failed")
        {
            Assert.Equal("verification_failed", Results.Last().ErrorCode);
            Assert.Contains("\"instanceRemoved\":true", Results.Last().Result);
            Assert.Equal(ChatError.Unverified, events.Last().Error);
        }
        Assert.Single(Approvals);
    }

    [Fact]
    public async Task BuildGrantCannotTargetAnotherInstanceOrSurviveVerificationOrHistoryReplay()
    {
        Prepare(queueUntrustedCalls: true);
        var saved = await RunAsync(_ => ApprovalDecision.Once);
        Assert.Equal(ChatPartKind.Verification, saved.Messages.Last().Parts[0].Kind);
        script.Call("install_mod", new { instanceName = "Fresh", versionId = "a" });
        await RunAsync(_ => ApprovalDecision.Rejected, history: saved);

        Assert.Single(Approvals);
        Assert.Equal(new[] { "a", "b" }, catalog.Installed);
        Assert.Equal(new string?[] { "approved_plan_only", null },
            Results.Where(t => t.Name == "get_instance_mods").Select(t => t.ErrorCode));
        var installs = Results.Where(t => t.Name == "install_mod").ToArray();
        Assert.Equal(new string?[] { "version_not_in_approved_plan", "version_not_in_approved_plan",
            "version_not_in_approved_plan", null, null, "version_not_in_approved_plan" },
            installs.Select(t => t.ErrorCode));
        Assert.All(installs.Where(t => t.Stage == ToolStage.Completed), t => Assert.StartsWith("host_", t.CallId));
        Assert.Equal(0, instances.DeleteCallCount);
    }

    [Theory]
    [InlineData("I will look for mods", "a", "present_visible_plan_first")]
    [InlineData("Fresh\n" + DefaultTarget + "\nAlpha release-a only.", "a", "present_visible_plan_first")]
    [InlineData("Fresh\n" + DefaultTarget + "\nAlpha release-a2, Beta release-b", "a", "present_visible_plan_first")]
    [InlineData("Fresh\nMinecraft official · Forge 0.17.0 · Fabric API basic\nAlpha release-a, Beta release-b", "a", "present_visible_plan_first")]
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
    public async Task VisiblePlanIgnoresTitleEmojiMarkdownEmphasisAndDashFormatting()
    {
        catalog.ModATitle = "Jade 🔍";
        script.Call("resolve_target_versions", new { });
        script.Call("list_instances", new { });
        script.Call("search_mods", new { query = "a" });
        script.Call("search_mods", new { query = "b" });
        script.Call("get_mod_versions", new { projectId = "a" });
        script.Call("get_mod_versions", new { projectId = "b" });
        script.Call("create_instance", new { instanceName = "Fresh", versionIds = new[] { "a", "b" } },
            "Fresh\n**" + DefaultTarget + "**\n- **Jade** — release-a（beta）\n- Beta release-b。");
        await RunAsync(_ => ApprovalDecision.Rejected);

        var preview = Assert.Single(Approvals).Tool!.Preview!;
        Assert.Equal(new[] { "Jade 🔍 release-a", "Beta release-b" }, preview.PlannedMods);
    }

    [Fact]
    public async Task ToolOnlyReplyKeepsPreviouslyVisiblePlan()
    {
        script.Call("resolve_target_versions", new { });
        script.Call("list_instances", new { });
        script.Call("search_mods", new { query = "a" });
        script.Call("search_mods", new { query = "b" });
        script.Call("get_mod_versions", new { projectId = "a" }, Plan);
        script.Call("get_mod_versions", new { projectId = "b" });
        script.Call("create_instance", new { instanceName = "Fresh", versionIds = new[] { "a", "b" } });
        await RunAsync(_ => ApprovalDecision.Rejected);

        Assert.Single(Approvals);
        Assert.Empty(instances.CreatedInstances);
    }

    [Fact]
    public async Task RepeatedPlanRejectionsReturnDetailsAndStopAfterRetryLimit()
    {
        script.Call("resolve_target_versions", new { });
        script.Call("list_instances", new { });
        script.Call("search_mods", new { query = "a" });
        script.Call("search_mods", new { query = "b" });
        script.Call("get_mod_versions", new { projectId = "a" });
        script.Call("get_mod_versions", new { projectId = "b" });
        var incomplete = "Fresh\n" + DefaultTarget + "\nAlpha release-a only.";
        for (var i = 0; i < AgentLoop.MaximumPlanRejections + 2; i++)
            script.Call("create_instance", new { instanceName = "Fresh", versionIds = new[] { "a", "b" } }, incomplete);
        await RunAsync(_ => ApprovalDecision.Once);

        var failures = Results.Where(result => result.ErrorCode == "present_visible_plan_first").ToArray();
        Assert.Equal(AgentLoop.MaximumPlanRejections, failures.Length);
        Assert.Contains("\"reason\":\"plan_missing_mod_label\"", failures[0].Result);
        Assert.Contains("\"missing\":[\"Beta release-b\"]", failures[0].Result);
        Assert.Empty(Approvals);
        Assert.Empty(instances.CreatedInstances);
        Assert.Contains("本轮工具已关闭", script.Requests.Last().GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task BatchReadOnlyCallsInOneReplyRunAndPromptExplicitlyAllowsBatching()
    {
        script.Calls("",
            ("resolve_target_versions", new { }),
            ("list_instances", new { }));
        await RunAsync(_ => throw new InvalidOperationException());

        Assert.Equal(2, Results.Count());
        Assert.All(Results, result => Assert.Equal(ToolStage.Completed, result.Stage));
        Assert.Contains("批量", script.Requests[0].GetProperty("messages")[0].GetProperty("content").GetString());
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

    [Theory]
    [InlineData("create_instance", 0)]
    [InlineData("install_mod", 1)]
    [InlineData("get_instance_mods", 2)]
    public async Task AuditFailureRollsBackAndStopsBeforeNextStep(string tool, int installed)
    {
        Prepare();
        var saved = await RunAsync(_ => ApprovalDecision.Once, new FailedWriteAudit(afterExecution: true, tool: tool));
        Assert.Equal(ChatError.Audit, events.Last().Error);
        Assert.Empty(instances.CreatedInstances);
        Assert.Equal(1, instances.DeleteCallCount);
        Assert.Equal(installed, catalog.Installed.Count);
        Assert.Equal(tool, Results.Last().Name);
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

    [Fact]
    public async Task RepeatedReadOnlyCheckAfterBuildProvidesInventoryWithoutApproval()
    {
        Prepare();
        var saved = await RunAsync(_ => ApprovalDecision.Once);
        for (var i = 0; i < 2; i++)
        {
            var before = Results.Count();
            saved = await RunAsync(_ => throw new InvalidOperationException(), history: saved,
                prompt: "帮我检查一下刚刚创建的实例，列出实际安装的模组，看看和最终确认的方案有没有差异。只检查，不要修改。");
            Assert.Equal(["list_instances", "get_instance_mods"], Results.Skip(before).Select(r => r.Name));
            var final = Assert.Single(saved.Messages[^1].Parts);
            Assert.Equal(ChatPartKind.Text, final.Kind);
            Assert.Contains("Fresh", final.Text);
            Assert.Contains("library", final.Text);
            Assert.Contains("automatic", final.Text);
            Assert.Contains(Launcher.App.Resources.Strings.Ai_InspectExtra, final.Text);
        }
    }

    private void Prepare(string plan = Plan, string version = "a", bool separatePlan = false, bool queueUntrustedCalls = false)
    {
        script.Call("resolve_target_versions", new { });
        script.Call("list_instances", new { });
        foreach (var project in new[] { "a", "b" })
        {
            script.Call("search_mods", new { query = "sk-sensitive-" + project });
            script.Call("get_mod_versions", new { projectId = project });
        }
        if (queueUntrustedCalls)
        {
            script.Calls(plan,
                ("create_instance", new { instanceName = "Fresh", versionIds = new[] { version, "b" } }),
                ("get_instance_mods", new { instanceName = "Fresh" }),
                ("install_mod", new { instanceName = "Other", versionId = "a" }),
                ("install_mod", new { instanceName = "Fresh", versionId = "outside" }),
                ("install_mod", new { instanceName = "Fresh", versionId = "a" }));
            return;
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
        ChatSession? history = null, Action<CancellationTokenSource>? onInstall = null, string? prompt = null,
        RepairOptions? repair = null, Action<CancellationTokenSource>? onLaunch = null, Action? onVerify = null,
        IFabricLoaderRequirements? requirements = null, RepairOptions? verification = null)
    {
        if (verification is not null)
        {
            this.settings.MinecraftDirectory = TempRoot;
            foreach (var instance in instances.CreatedInstances.Where(i =>
                         i.InstanceDirectory == Path.Combine(TempRoot, "versions", i.VersionName)))
                Directory.CreateDirectory(instance.InstanceDirectory);
        }
        var settings = new TestSettingsService(this.settings);
        var loader = new FakeLoaderProvider
        {
            Kind = LoaderKind.Fabric,
            LoaderVersions = catalog.ReplayMods is not null ? [new("0.20.1")] :
                requirements is not null ? [new("0.16.10"), new("0.16.0")] :
                [new("0.18.0", false), new("0.17.0"), new("0.16.0"), new("0.15.9")]
        };
        using var http = new HttpClient(script);
        var versions = new TargetVersionCatalog(catalog, [loader,
            new FakeLoaderProvider { Kind = LoaderKind.NeoForge, LoaderVersions = [new("21.8.1")] },
            new FakeLoaderProvider { Kind = LoaderKind.Quilt, IsImplemented = false },
            new FakeLoaderProvider { Kind = LoaderKind.Vanilla }], new ModrinthService(http), settings, requirements);
        var plans = new InstancePlanService(versions, catalog, settings, requirements);
        var registry = new AgentToolRegistry([
            .. AdditionalTools(settings),
            new ListMinecraftVersionsTool(versions), new GetLoaderVersionsTool(versions),
            new ResolveTargetVersionsTool(versions),
            new ListInstancesTool(instances, settings, catalog), new SearchModsTool(catalog), new ModVersionsTool(catalog, requirements),
            new InstanceModsTool(instances, settings, catalog, requirements), new PrepareInstanceTool(plans),
            new CreateInstanceTool(instances, settings, catalog, plans),
            new InstallModTool(instances, settings, catalog, catalog, catalog)
        ]);
        using var client = new OpenAiStreamingClient(http, new DpapiChatConfigurationStore(Paths, NullLogger<DpapiChatConfigurationStore>.Instance),
            NullLogger<OpenAiStreamingClient>.Instance);
        var repairs = new RepairCoordinator(new(instances, settings, host), launches,
            host, new RepairBoundary(), new Launcher.App.ViewModels.Ai.RepairReportFormatter(),
            NullLogger<RepairCoordinator>.Instance);
        var executor = new AgentToolExecutor(registry, audit ?? new JsonlAgentAuditLogger(Paths, "test"),
            NullLogger<AgentToolExecutor>.Instance, repairs);
        var loop = new AgentLoop(client, History, registry, executor,
            new BuildInstanceWorkflow(executor, registry, NullLogger<BuildInstanceWorkflow>.Instance),
            NullLogger<AgentLoop>.Instance, repairs, new Launcher.App.ViewModels.Ai.InstanceInspectionFormatter());
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        host.Launched = onLaunch is null ? null : () => onLaunch(cancel);
        var session = history ?? ChatSession.Create();
        await loop.RunAsync(session, new("http://localhost:8888/v1", "model", false, Repair: repair ?? verification)
            { AnalyzeFailure = repair is not null }, prompt ?? (history is null ? "make a client" : "继续"), e =>
        {
            events.Add(e);
            if (verification is not null && e.Kind == AgentEventKind.ToolExecutionEnd && e.Tool?.Name == "create_instance" &&
                e.Tool.Stage == ToolStage.Completed)
            {
                var instance = instances.CreatedInstances.Single(i => i.Name == e.Tool.Preview!.InstanceName);
                instance.VersionName = instance.Name;
                instance.InstanceDirectory = Path.Combine(TempRoot, "versions", instance.VersionName);
                Directory.CreateDirectory(instance.InstanceDirectory);
            }
            if (e.Kind == AgentEventKind.ToolExecutionStart && e.Tool?.Name == "install_mod")
                onInstall?.Invoke(cancel);
            if (e.Kind == AgentEventKind.ToolExecutionStart && e.Tool?.Name == "get_instance_mods")
                onVerify?.Invoke();
            if (e.Kind != AgentEventKind.ApprovalRequested)
                return;
            var decision = decide(e);
            if (decision == ApprovalDecision.Cancelled)
                cancel.Cancel();
            else
                loop.Decide(e.Message!.Id, decision);
        }, cancel.Token, linkedInstance);
        Assert.Equal(AgentEventKind.AgentSettled, events.Last().Kind);
        return await History.LoadAsync(session.Id);
    }

    private sealed class FailedWriteAudit(bool afterExecution = false, string tool = "create_instance") : IAgentAuditLogger
    {
        public Task AppendAsync(AgentAuditEntry entry) =>
            entry.ToolName == tool && (entry.Status == ToolStage.Completed) == afterExecution
                ? throw new IOException() : Task.CompletedTask;
    }

    private sealed class Script : HttpMessageHandler
    {
        private readonly Queue<Func<JsonElement, string>> responses = [];
        public bool Offline { get; set; }
        public string? FabricApiCatalog { get; set; }
        public List<JsonElement> Requests { get; } = [];
        public List<Uri> ApiRequests { get; } = [];

        private static string Chunk(object delta, string? finish_reason = null) =>
            "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta, finish_reason } } }) + "\n\n";

        public void Text(string content) => responses.Enqueue(_ => Chunk(new { content }, "stop"));
        public void ReasoningOnly() => responses.Enqueue(_ => Chunk(new { reasoning_content = "private-reasoning" }, "stop"));

        public void Call(string name, object args, string text = "") => Call(name, _ => args, text);

        public void Call(string name, Func<JsonElement, object> args, string text = "")
        {
            var id = $"call_{responses.Count}";
            responses.Enqueue(request =>
            {
                var data = JsonSerializer.Serialize(args(request));
                return Chunk(new { reasoning_content = "private-reasoning" }) + Chunk(new { content = text }) +
                    Chunk(new { tool_calls = new[] { new { index = 0, id, function = new { name, arguments = data[..1] } } } }) +
                    Chunk(new { tool_calls = new[] { new { index = 0, function = new { arguments = data[1..] } } } }, "tool_calls");
            });
        }

        public void Calls(string text, params (string Name, object Args)[] calls)
        {
            var id = $"batch_{responses.Count}";
            var chunks = calls.Select((call, index) => new
            {
                index, id = $"{id}_{index}",
                function = new { name = call.Name, arguments = JsonSerializer.Serialize(call.Args) }
            }).ToArray();
            responses.Enqueue(_ => Chunk(new { content = text }) + Chunk(new { tool_calls = chunks }, "tool_calls"));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                ApiRequests.Add(request.RequestUri!);
                return new(HttpStatusCode.OK) { Content = new StringContent(FabricApiCatalog ??
                    """
                    [{"id":"pinned","version_number":"0.129+1.21.8","version_type":"beta","files":[{}]},
                     {"id":"lib","version_number":"basic","version_type":"release","files":[{}]},
                     {"id":"yrEIcolH","version_number":"0.92.13+1.20.1","version_type":"release","files":[{}]}]
                    """) };
            }
            Requests.Add(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct)));
            if (Offline)
                throw new HttpRequestException("Model endpoint is offline.");
            var answer = responses.TryDequeue(out var next) ? next(Requests[^1]) : Chunk(new { content = "summary" }, "stop");
            return new(HttpStatusCode.OK) { Content = new StringContent(answer + "data: [DONE]\n\n") };
        }
    }

    private sealed class Catalog : IResourceCatalogService, IResourceDependencyPlanningService, IModService, IGameVersionService
    {
        public Dictionary<string, (string Title, string Id, string Number)>? ReplayMods { get; set; }
        public int Size { get; set; } = 2048;
        public bool Fail { get; set; }
        public bool BetaOnly { get; set; }
        public string? ModATitle { get; set; }
        public ResourceCatalogSearchRequest? Search { get; private set; }
        public ResourceProjectVersionsRequest? Lookup { get; private set; }
        public bool EmptyInstance { get; set; }
        public bool RequiresApi { get; set; }
        public bool InstallsApiTransitively { get; set; }
        public List<string> Installed { get; } = [];
        private readonly List<LocalMod> mods = [new() { FileName = "library.jar", Name = "Library", IsEnabled = true }];
        public List<LocalMod> Mods => mods;

        public Task<IReadOnlyList<MinecraftVersionInfo>> GetVersionsAsync(DownloadSourcePreference preference,
            CancellationToken ct, int limit) => Task.FromResult<IReadOnlyList<MinecraftVersionInfo>>([
                new("1.20.1", "release", false, DateTimeOffset.UnixEpoch.AddDays(-1)),
                new("snapshot", "snapshot", false, DateTimeOffset.UnixEpoch.AddDays(2)),
                new("1.21.8", "release", false, DateTimeOffset.UnixEpoch),
                new("official", "release", false, DateTimeOffset.UnixEpoch.AddDays(1))
            ]);

        private ResourceProject Project(string id) => new()
        {
            ProjectId = id, Slug = id, Source = ResourceProjectSource.Modrinth,
            Title = ReplayMods?[id].Title ?? (id == "a" ? ModATitle ?? "Alpha" : "Beta")
        };

        public Task<ResourceProject?> GetProjectAsync(ResourceProjectReference reference, CancellationToken ct) =>
            Task.FromResult<ResourceProject?>(Project(reference.ProjectId));

        public Task<ResourceCatalogSearchResult> SearchModsAsync(ResourceCatalogSearchRequest request, CancellationToken ct)
        {
            Search = request;
            var id = ReplayMods is null ? request.Query[^1..] : request.Query;
            return Task.FromResult(new ResourceCatalogSearchResult
            {
                Projects = [Project(id)]
            });
        }

        public Task<ResourceProjectVersionsResult> GetProjectVersionsAsync(ResourceProjectVersionsRequest request,
            CancellationToken ct)
        {
            Lookup = request;
            ResourceProjectVersion Version(string id, string type, string? game = null, string? loader = null) => new()
            {
                VersionId = id, VersionNumber = ReplayMods?[request.ProjectId].Number ?? type + "-" + id, VersionType = type, FileName = id + ".jar",
                FileHashes = [new(ResourceFileHashAlgorithm.Sha512, new string('a', 128))],
                ExpectedFileSize = Size, Loaders = [loader ?? request.Loader.ToString().ToLowerInvariant()],
                GameVersions = [game ?? request.MinecraftVersion],
                RequiredDependencies = RequiresApi ? [new() { Project = new() { Slug = "fabric-api" } }] : []
            };
            return Task.FromResult(new ResourceProjectVersionsResult
            {
                Versions = ReplayMods is not null ? [Version(ReplayMods[request.ProjectId].Id, "release")] : BetaOnly && request.ProjectId == "a"
                    ? [Version("beta-a", "beta")]
                    : [Version("wrong-game", "release", game: "other"), Version("wrong-loader", "release", loader: "other"),
                        Version(request.ProjectId, "release"), Version("beta-" + request.ProjectId, "beta"),
                        Version("alpha-" + request.ProjectId, "alpha"),
                        .. Enumerable.Range(1, 7).Select(i => Version($"{request.ProjectId}-{i}", "release"))]
            });
        }

        public Task<ResourceDependencyInstallPlan> CreatePlanAsync(ResourceProjectVersion version, GameInstance instance,
            CancellationToken ct) => Task.FromResult(new ResourceDependencyInstallPlan([], mods.Count > 1 ? [] :
                [new(version.RequiredDependencies.FirstOrDefault() ?? new(), null, null, ResourceDependencyRequirementState.Missing)]));

        public Task InstallRequiredDependenciesAsync(IReadOnlyList<ResourceDependencyInstallCandidate> dependencies,
            GameInstance instance, IProgress<ResourceDependencyInstallProgress>? progress, CancellationToken cancellationToken)
        {
            mods.Add(new() { FileName = "automatic.jar", IsEnabled = true, ModId = InstallsApiTransitively ? "fabric-api" : null });
            return Task.CompletedTask;
        }

        public Task<string> InstallProjectVersionAsync(ResourceProjectVersion version, GameInstance instance, CancellationToken ct)
        {
            if (Fail)
                throw new IOException("secret-failure");
            Installed.Add(version.VersionId);
            mods.Add(new() { FileName = version.FileName, IsEnabled = true, ModId = version.VersionId });
            return Task.FromResult(version.FileName);
        }

        public Task<IReadOnlyList<LocalMod>> GetModsAsync(GameInstance instance, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LocalMod>>(EmptyInstance ? mods.Skip(1).ToArray() : mods.ToArray());

        public Task<string> DownloadProjectVersionAsync(ResourceProjectVersion version, string path, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> ProjectVersionDownloadExistsAsync(ResourceProjectVersion version, string path, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> ProjectVersionInstallExistsAsync(ResourceProjectVersion version, GameInstance instance, CancellationToken ct) =>
            Task.FromResult(mods.Any(m => m.FileName == version.FileName));
        public Task<LocalMod> ImportAsync(GameInstance instance, string path, bool overwrite, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task SetEnabledAsync(LocalMod mod, bool enabled, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var destination = enabled ? mod.FullPath[..^".disabled".Length] : mod.FullPath + ".disabled";
            File.Move(mod.FullPath, destination, overwrite: false);
            mod.FullPath = destination;
            mod.FileName = Path.GetFileName(destination);
            mod.IsEnabled = enabled;
            return Task.CompletedTask;
        }
        public Task DeleteAsync(LocalMod mod, CancellationToken ct) => throw new NotSupportedException();
    }
}
