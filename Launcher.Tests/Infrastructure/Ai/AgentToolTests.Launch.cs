/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Diagnostics;
using System.Text.Json;
using Launcher.Application.Accounts;
using Launcher.Application.Services;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;
using Launcher.Infrastructure.Resources.ResourceLocalization;
using Launcher.Infrastructure.Ai;
using Launcher.Infrastructure.Minecraft;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed partial class AgentToolTests
{
    private readonly LaunchHost host = new();
    private AgentInstanceContext? linkedInstance;
    private readonly AgentLaunchTracker launches = new(NullLogger<AgentLaunchTracker>.Instance);
    private static readonly object Pack = new { instanceName = "Pack" };

    private IEnumerable<IAgentTool> AdditionalTools(ISettingsService prefs)
    {
        var scope = new AgentLaunchScope(instances, prefs, host);
        var activity = new InstanceActivityCoordinator();
        return [new RemoveRepairModTool(catalog, new RepairBoundary(), activity),
            new DisableRepairModTool(catalog, new RepairBoundary(), activity), new AddRepairModTool(catalog, catalog, activity, new RepairBoundary()),
            new InspectLaunchTool(scope), new AuthorizeLaunchOptionTool(scope),
            new CloseGameTool(launches, scope), new RecycleRepairBackupTool(scope, backupCleanup),
            new LaunchInstanceTool(scope, host, launches), new ReadLaunchDiagnosticsTool(launches, scope),
            new RepairGameFilesTool(scope, launches, activity, host),
            new InstallRequiredJavaTool(scope, launches, activity, host, host),
            new InstallMissingModTool(scope, launches, activity, new EmbeddedModNameLocalizationService(), catalog, catalog, new RepairBoundary()),
            new ModRecommendationsTool(), new AnalyzeErrorTextTool(new LaunchErrorTextAnalyzer()),
            new InspectInstanceTool(scope, host, catalog, host, host),
            new SetInstanceMemoryTool(scope, instances, activity, host),
            new SetInstanceJavaTool(scope, instances, activity, host, host),
            new CheckModUpdatesTool(scope, catalog, host), new UpdateModTool(scope, host, activity)];
    }

    private void InspectPack()
    {
        settings.MinecraftDirectory = TempRoot;
        settings.DefaultPreLaunchCommand = "private-command";
        settings.DefaultPostExitCommand = "other-command";
        instances.CreatedInstances.Add(new()
        {
            Name = "Pack", VersionName = "Pack", InstanceDirectory = Path.Combine(TempRoot, "versions", "Pack"),
            MinecraftVersion = "1.20.1", Loader = LoaderKind.Fabric
        });
        script.Call("list_instances", new { });
        script.Call("inspect_launch", Pack);
    }

    [Fact]
    public async Task NewToolsUnlockedByEarlierCallInBatchCannotExecuteUntilOffered()
    {
        InspectPack();
        host.Failure = new LaunchFailedException(new(LaunchFailureKind.StartupFailed, "Pack", "Pack", null,
            null, null, new(LaunchFailureCategory.MissingGameFiles, "", "", "")), new IOException());
        script.Calls("", ("launch_instance", new { }), ("repair_game_files", new { }));
        await RunAsync(_ => ApprovalDecision.Once);
        Assert.Equal("tools_disabled", Results.Last().ErrorCode);
        Assert.Equal(0, host.Repairs);
    }

    [Fact]
    public async Task LaunchExtrasRequireSeparateApprovalAndCannotBeReplayed()
    {
        script.Call("launch_instance", new { });
        InspectPack();
        script.Call("authorize_launch_option", new { option = "PostExitCommand" });
        script.Call("launch_instance", new { });
        var session = await RunAsync(_ => ApprovalDecision.Once);
        Assert.Equal("tools_disabled", Results.First().ErrorCode);
        Assert.Equal(new[] { "authorize_launch_option", "launch_instance" }, Approvals.Select(a => a.Tool!.Name));
        Assert.Equal(LaunchExtras.PostExitCommand, host.Options?.ApprovedExtras);
        Assert.DoesNotContain("private-command", JsonSerializer.Serialize(session) + Audit);
        Assert.DoesNotContain("account-secret", JsonSerializer.Serialize(script.Requests) + Audit);
        script.Call("launch_instance", new { });
        await RunAsync(_ => ApprovalDecision.Once, history: session);
        Assert.Equal("tools_disabled", Results.Last().ErrorCode);
        Assert.Equal(1, host.Started);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectedOrChangedLaunchIsNeverDispatched(bool reject)
    {
        InspectPack();
        script.Call("authorize_launch_option", new { option = "PreLaunchCommand" });
        script.Call("launch_instance", new { });
        await RunAsync(e =>
        {
            if (e.Tool?.Name != "launch_instance")
                return ApprovalDecision.Once;
            if (reject)
                return ApprovalDecision.Rejected;
            settings.DefaultPreLaunchCommand = "different";
            return ApprovalDecision.Once;
        });
        Assert.Equal(reject ? "user_rejected_stop_or_ask" : "launch_settings_changed", Results.Last().ErrorCode);
        Assert.Equal(0, host.Started);
    }

    [Fact]
    public async Task LateCrashCanBeReadOnlyInItsOwnChatWithoutPathsSecretsOrConsumingTheUiExit()
    {
        InspectPack();
        var notification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        launches.RuntimeFailure += (_, _) => notification.TrySetResult();
        script.Call("launch_instance", new { });
        var saved = await RunAsync(_ => ApprovalDecision.Once);
        Assert.Contains("running", Results.Last().Result);
        Assert.Equal(LaunchExtras.None, host.Options?.ApprovedExtras);
        var report = new LaunchFailureReport(LaunchFailureKind.RuntimeAbnormalExit, "Pack", "Pack", 1,
            "private-path", "private-path", new(LaunchFailureCategory.OutOfMemory, "", "", "")
            {
                Evidence = [new(LaunchFailureEvidenceKind.Reason, "OutOfMemoryError opaque-secret --accessToken abc-secret"),
                    new(LaunchFailureEvidenceKind.Reason, @"C:\Users\private-path")]
            }) { ExportSensitiveValues = ["opaque-secret"] };
        host.Exit.SetResult(new(report));
        await notification.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(host.Session!.TryMarkExitHandled());
        script.Call("read_launch_diagnostics", Pack);
        await RunAsync(_ => ApprovalDecision.Once);
        Assert.Equal("no_launch_in_this_chat", Results.Last().ErrorCode);
        script.Call("read_launch_diagnostics", new { instanceName = "Pack", path = "test" });
        script.Call("read_launch_diagnostics", Pack);
        script.Call("repair_game_files", new { });
        var latest = await RunAsync(_ => ApprovalDecision.Once, history: saved);
        Assert.Equal("invalid_arguments", Results.ElementAt(^3).ErrorCode);
        Assert.Contains("OutOfMemoryError", Results.ElementAt(^2).Result);
        Assert.Equal("tools_disabled", Results.Last().ErrorCode);
        var all = JsonSerializer.Serialize(latest) + Audit + JsonSerializer.Serialize(script.Requests);
        foreach (var secret in new[] { "private-path", "opaque-secret", "abc-secret", "ExportSensitiveValues" })
            Assert.DoesNotContain(secret, all);
    }

    [Theory]
    [InlineData("repair_game_files", true)]
    [InlineData("install_required_java", true)]
    [InlineData("install_missing_mod", true)]
    [InlineData("repair_game_files", false)]
    [InlineData("install_required_java", false)]
    [InlineData("install_missing_mod", false)]
    public async Task RepairsRequireLiveEvidenceAndTheirOwnApproval(string tool, bool approve)
    {
        InspectPack();
        var java = tool == "install_required_java";
        var analysis = tool == "install_missing_mod"
            ? new LaunchFailureAnalysis(LaunchFailureCategory.ModDependencyMissing, "", "", "")
            {
                Details = [new(LaunchFailureDetailKind.MissingDependency, ModName: "Library", DependencyName: "Fabric API",
                    DependencyId: "fabric-api", RequiredVersion: "any version")]
            }
            : new LaunchFailureAnalysis(LaunchFailureCategory.GameFileIntegrity, "", "", "",
                GameFileFailureReason: GameFileRepairFailureReason.Missing);
        host.Failure = new LaunchFailedException(new(LaunchFailureKind.StartupFailed, "Pack", "Pack",
            null, null, null, java ? null : analysis), java
                ? new JavaRuntimeSelectionException("missing", JavaRuntimeSelectionFailureReason.AutomaticRuntimeMissing, 17)
                : new IOException());
        script.Call(tool, new { });
        script.Call("launch_instance", new { });
        script.Call(tool, new { });
        await RunAsync(e => e.Tool!.Name == tool && !approve ? ApprovalDecision.Rejected : ApprovalDecision.Once);
        Assert.Equal("tools_disabled", Results.ElementAt(2).ErrorCode);
        Assert.Equal("launch_failed", Results.ElementAt(3).ErrorCode);
        Assert.Equal(new[] { "launch_instance", tool }, Approvals.Select(a => a.Tool!.Name));
        Assert.Equal(approve ? ToolStage.Completed : ToolStage.Rejected, Results.Last().Stage);
        Assert.Equal(approve ? 1 : 0, host.Repairs + catalog.Installed.Count);
        Assert.Equal(1, host.Started);
    }

    [Theory]
    [InlineData("0.10.0 or later", "0.9.3", false)]
    [InlineData("0.10.0 or later", "0.11.1+1.21", true)]
    [InlineData("[1,2)", "2.1.0", false)]
    public void MissingModVersionMustMeetTheReportedRequirement(string required, string version, bool matches) =>
        Assert.Equal(matches, InstallMissingModTool.Matches(required, version));

    [Fact]
    public async Task RecommendationsAreQueryableAndAbsentFromBasePrompt()
    {
        script.Call("get_mod_recommendations", new { });
        await RunAsync(_ => ApprovalDecision.Rejected);
        Assert.DoesNotContain("Sodium", script.Requests[0].GetRawText());
        Assert.Contains("Sodium", Results.Single().Result);
        Assert.Empty(Approvals);
    }

    [Fact]
    public async Task PastedErrorsAreRedactedBeforeHistoryAndCannotGrantARepair()
    {
        script.Calls("", ("analyze_error_text", new { }), ("repair_game_files", new { }));
        var session = await RunAsync(_ => ApprovalDecision.Once,
            prompt: "Unable to access jarfile C:\\Users\\private-path\\test.jar\n--accessToken abc-secret\n" + new string('x', 9000));
        Assert.Contains("MissingGameFiles", Results.First().Result);
        Assert.Contains("\"truncated\":true", Results.First().Result);
        Assert.Equal("tools_disabled", Results.Last().ErrorCode);
        var data = JsonSerializer.Serialize(session) + JsonSerializer.Serialize(script.Requests) + Audit;
        Assert.DoesNotContain("private-path", data);
        Assert.DoesNotContain("abc-secret", data);
        Assert.Empty(Approvals);
    }

    private GameInstance LinkPack(LaunchFailureReport? report = null)
    {
        settings.MinecraftDirectory = TempRoot;
        var pack = new GameInstance
        {
            Name = "Pack", VersionName = "Pack", InstanceDirectory = Path.Combine(TempRoot, "versions", "Pack"),
            MinecraftVersion = "1.20.1", Loader = LoaderKind.Fabric
        };
        instances.CreatedInstances.Add(pack);
        linkedInstance = AgentInstanceContext.Create(pack, settings, report);
        return pack;
    }

    [Fact]
    public async Task ExternalReportAndLinkedNameDoNotGrantOtherTargetsOrARepair()
    {
        LinkPack(new(LaunchFailureKind.RuntimeAbnormalExit, "Pack", "Pack", 1, "private-path", "private-path",
            new(LaunchFailureCategory.MissingGameFiles, "", "", "")));
        instances.CreatedInstances.Add(new() { Name = "Other" });
        script.Call("list_instances", new { });
        script.Call("inspect_launch", new { instanceName = "Other" });
        script.Call("repair_game_files", new { });
        await RunAsync(_ => ApprovalDecision.Once);
        Assert.Contains("MissingGameFiles", script.Requests.First().GetRawText());
        Assert.DoesNotContain("private-path", script.Requests.First().GetRawText());
        Assert.DoesNotContain("Other", Results.First().Result);
        Assert.Equal("linked_instance_only", Results.ElementAt(1).ErrorCode);
        Assert.Equal("tools_disabled", Results.Last().ErrorCode);
        Assert.Empty(Approvals);
    }

    [Theory]
    [InlineData("stale", "instance_changed")]
    [InlineData("failure", "tool_failed")]
    [InlineData("excessive", "unsafe_memory_limit")]
    [InlineData("dormant", "confirm_instance_launch_settings_first")]
    [InlineData("success", null)]
    public async Task MemoryOverrideRechecksApprovalAndRestoresOnlyItsFields(string scenario, string? error)
    {
        var instance = LinkPack();
        if (scenario == "failure")
            instances.SaveException = new IOException();
        if (scenario == "dormant")
            instance.PreLaunchCommand = "hidden";
        script.Call("inspect_instance", Pack);
        script.Call("set_instance_memory", new { mode = "manual", memoryMb = scenario == "excessive" ? 10000 : 5120 });
        await RunAsync(_ =>
        {
            if (scenario == "stale")
                instance.GameArguments = "changed";
            return ApprovalDecision.Once;
        });
        Assert.Equal(error, Results.Last().ErrorCode);
        Assert.Equal(error is null ? 5120 : 4096, instance.MemoryMb);
        Assert.Equal(error is null ? LaunchSettingsMode.PerInstance : LaunchSettingsMode.UseGlobal, instance.LaunchSettingsMode);
        Assert.Equal(0, instances.DeleteCallCount);
    }

    [Fact]
    public async Task JavaSelectionAcceptsOnlyDiscoveredHandlesWithoutSendingPaths()
    {
        var instance = LinkPack();
        script.Call("inspect_instance", Pack);
        script.Call("set_instance_java", new { runtimeId = "arbitrary" });
        script.Call("set_instance_java", new { runtimeId = "j1" });
        var session = await RunAsync(_ => ApprovalDecision.Once);
        Assert.Equal("unknown_runtime", Results.ElementAt(1).ErrorCode);
        Assert.Single(Approvals);
        Assert.Equal("private-java-path", instance.SelectedJavaExecutablePath);
        Assert.DoesNotContain("private-java-path", JsonSerializer.Serialize(session) + JsonSerializer.Serialize(script.Requests) + Audit);
    }

    [Fact]
    public async Task ModUpdateConflictNeverRollsBackTheInstance()
    {
        LinkPack();
        script.Call("inspect_instance", Pack);
        script.Call("check_mod_updates", new { });
        script.Call("update_mod", new { updateId = "u1" });
        await RunAsync(_ => ApprovalDecision.Once);
        Assert.Equal("mod_changed", Results.Last().ErrorCode);
        Assert.Equal("2.0", Assert.Single(Approvals).Tool!.Preview!.Version);
        Assert.Equal(0, instances.DeleteCallCount);
        Assert.Single(instances.CreatedInstances);
    }

    private sealed class LaunchHost : IAccountStore, ILaunchService, IGameFileIntegrityService,
        IVerifiedJavaRuntimeProvisioner, IJavaRuntimeSelectionService, IJavaRuntimeDiscoveryService, ISystemMemoryService, IModUpdateService
    {
        internal int Started, Repairs;
        internal bool TimeoutOnce;
        internal LaunchRequestOptions? Options;
        internal GameLaunchSession? Session;
        internal GameRuntimeEvidence Evidence = new();
        internal Func<GameCloseRequestResult>? Close;
        internal Exception? Failure;
        internal Func<int, Exception?>? FailureForAttempt;
        internal GameRuntimeEvidence WorldEvidence = new(true, true, true);
        internal Func<GameCloseRequestResult>? WorldClose;
        internal int WorldCloseRequests;
        internal Action? Launched;
        internal TaskCompletionSource<LaunchExitResult> Exit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AccountStoreSnapshot> LoadCachedAsync(CancellationToken ct) =>
            Task.FromResult(new AccountStoreSnapshot([new() { Id = "account-secret", DisplayName = "Player" }], "account-secret"));
        public Task<AccountStoreSnapshot> LoadAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SaveOrderAsync(string? selected, IEnumerable<LauncherAccount> accounts, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<GameLaunchSession> LaunchAsync(GameInstance instance, LauncherAccount account, LauncherSettings prefs,
            IProgress<LauncherProgress>? progress, LaunchRequestOptions? options, CancellationToken ct)
        {
            Started++;
            Options = options;
            if (TimeoutOnce && Started == 1)
                return WaitForTimeoutAsync(ct);
            if ((FailureForAttempt is null ? Failure : FailureForAttempt(Started)) is { } failure)
                throw failure;
            if (options?.VerifyWorld == true)
            {
                // Existing repair tests can supply an already-finished process and its evidence.
                if (Exit.Task.IsCompleted)
                {
                    Session = new(instance.InstanceDirectory, instance.Name, Exit.Task,
                        runtimeEvidence: () => Evidence, closeRequest: Close);
                    Launched?.Invoke();
                    return Task.FromResult(Session);
                }
                var exit = new TaskCompletionSource<LaunchExitResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                Session = new(instance.InstanceDirectory, instance.Name, exit.Task,
                    runtimeEvidence: () => WorldEvidence, closeRequest: () =>
                    {
                        WorldCloseRequests++;
                        var result = WorldClose?.Invoke() ?? GameCloseRequestResult.Requested;
                        if (result is GameCloseRequestResult.Requested or GameCloseRequestResult.AlreadyExited)
                            exit.TrySetResult(new(null, 0));
                        return result;
                    });
                Launched?.Invoke();
                return Task.FromResult(Session);
            }
            Session = new(instance.InstanceDirectory, instance.Name, Exit.Task,
                runtimeEvidence: () => Evidence, closeRequest: Close);
            Launched?.Invoke();
            return Task.FromResult(Session);
        }

        private static async Task<GameLaunchSession> WaitForTimeoutAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException();
        }

        public Task<GameFileRepairResult> ValidateAndRepairAsync(GameFileIntegrityRequest request,
            GameFileRepairOptions options, IProgress<LauncherProgress>? progress, CancellationToken ct)
        {
            if (!options.AllowRepair)
                return Task.FromResult(new GameFileRepairResult(false, 1, 1, 0, 0, 1, 0, 1,
                    [new("missing.jar", "client", GameFileRepairFailureReason.Missing, "download", null)]));
            Assert.Single(options.ExpectedFailures!);
            Repairs++;
            return Task.FromResult(GameFileRepairResult.Empty with { RepairedCount = 1 });
        }

        public Task<GameFileRepairResult> ValidateFinalLaunchCommandAsync(GameFileIntegrityRequest request,
            ProcessStartInfo info, CancellationToken ct) => throw new NotSupportedException();
        public Task<int?> GetMajorAsync(GameInstance instance, LauncherSettings prefs, CancellationToken ct) =>
            Task.FromResult<int?>(17);
        public Task InstallAsync(GameInstance instance, LauncherSettings prefs, int approvedMajor,
            IProgress<LauncherProgress> progress, CancellationToken ct)
        {
            Assert.Equal(17, approvedMajor);
            Repairs++;
            return Task.CompletedTask;
        }
        public Task<JavaRuntimeInfo> SelectForLaunchAsync(GameInstance instance, LauncherSettings prefs,
            LaunchRequestOptions? options, CancellationToken ct) =>
            Task.FromResult(new JavaRuntimeInfo("Java", "17", 17, "x64", "", "", ""));
        public Task<JavaRuntimeInfo?> PreviewAutomaticSelectionAsync(GameInstance instance, LauncherSettings prefs,
            IReadOnlyList<JavaRuntimeInfo> availableRuntimes, CancellationToken ct) => Task.FromResult(availableRuntimes.FirstOrDefault());

        public SystemMemorySnapshot GetSnapshot() => new(16L << 30, 8L << 30);

        public Task<IReadOnlyList<JavaRuntimeInfo>> DiscoverAsync(string? directory, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<JavaRuntimeInfo>>([new("runtime", "17", 17, "x64", "private-java-path", "", "")]);
        public Task<IReadOnlyList<JavaRuntimeInfo>> SearchAllAsync(string? directory, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<JavaRuntimeInfo> DiscoverExecutableAsync(string path, CancellationToken ct) => throw new NotSupportedException();

        public Task<ModUpdateCheckResult> CheckAsync(GameInstance instance, LocalMod mod, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<ModUpdateBatchCheckResult> CheckManyAsync(GameInstance instance, IReadOnlyList<LocalMod> mods,
            IProgress<LauncherProgress>? progress, CancellationToken ct)
        {
            var local = new ModUpdateLocalFileState(mods.Single().FullPath, "sha1", 1, 1, 1, true);
            var candidate = new ModUpdateCandidate(local, ResourceProjectSource.Modrinth, "abc", "first", "1.0",
                DateTimeOffset.MinValue, new()
                {
                    FileName = "new.jar", VersionId = "second", VersionNumber = "2.0",
                    FileHashes = [new(ResourceFileHashAlgorithm.Sha512, new string('a', 128))],
                    Loaders = ["fabric"], GameVersions = [instance.MinecraftVersion]
                });
            return Task.FromResult(new ModUpdateBatchCheckResult([new(local.FullPath,
                new(ModUpdateCheckStatus.UpdateAvailable, candidate))], 1));
        }
        public Task<ModUpdateResult> UpdateAsync(GameInstance instance, ModUpdateCandidate candidate,
            IProgress<LauncherProgress>? progress, CancellationToken ct) =>
            throw new ModUpdateConflictException(candidate.LocalFile.FullPath, ModUpdateConflictReason.SourceChanged);
        public Task<ModUpdateBatchResult> UpdateManyAsync(GameInstance instance, IReadOnlyList<ModUpdateCandidate> choices,
            IProgress<LauncherProgress>? progress, CancellationToken ct) => throw new NotSupportedException();
    }
}
