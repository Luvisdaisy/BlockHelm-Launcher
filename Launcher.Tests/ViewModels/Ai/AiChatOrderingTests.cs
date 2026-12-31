using Launcher.App.Resources;
using Launcher.App.Services;
using Launcher.App.ViewModels.Ai;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Tests.ViewModels.Ai;

public sealed class AiChatOrderingTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildNoticeSurvivesHistorySettlementWithoutLeakingProtocolCodes(bool advice)
    {
        var status = new ChatPart(ChatPartKind.BuildStatus, ChatPartState.Done,
            advice ? "target_verified\nMinecraft 1.20.1 · Fabric 0.16.0" : "approval_missing");
        var final = (advice ? Message(ChatRole.Assistant, Text("Alpha"), status) :
            Message(ChatRole.Assistant, status)) with { IsFinal = true };
        var turn = Assert.IsType<ChatTurnViewModel>(AiChatViewModel.Arrange([final]).Single());
        Assert.Equal(advice ? "Alpha" : Strings.Ai_BuildApprovalMissing, turn.Conclusion);
        Assert.Equal(advice ? Strings.Ai_BuildTargetVerified + Environment.NewLine + "Minecraft 1.20.1 · Fabric 0.16.0" :
            "", turn.Notice);
    }

    [Theory]
    [InlineData("loader_incompatible\n0.14\n0.16\nSodium")]
    [InlineData("inspection_missing")]
    [InlineData("rejected")]
    [InlineData("omitted_mods\nSodium\nLithium")]
    [InlineData("api_unavailable")]
    [InlineData("api_search_pending\n12\n24")]
    [InlineData("server_rules_unverified")]
    [InlineData("approval_missing")]
    public void StandaloneBuildStatusIsTheConclusionInLiveAndHistory(string status)
    {
        var final = Message(ChatRole.Assistant, new ChatPart(ChatPartKind.BuildStatus, ChatPartState.Done, status))
            with { IsFinal = true };
        var live = new ChatTurnViewModel(live: true);
        live.Project(final);
        live.Settle(ChatError.None);
        var history = Assert.IsType<ChatTurnViewModel>(AiChatViewModel.Arrange([final]).Single());
        var expected = status.Split('\n')[0] switch
        {
            "loader_incompatible" => string.Format(Strings.Ai_BuildLoaderIncompatible, "0.14", "0.16", "Sodium"),
            "inspection_missing" => Strings.Ai_BuildInspectionMissing,
            "rejected" => Strings.Ai_BuildRejected,
            "omitted_mods" => string.Format(Strings.Ai_BuildOmittedMods, "Sodium" + Environment.NewLine + "Lithium"),
            "api_search_pending" => string.Format(Strings.Ai_BuildApiSearchPending, "12", "24"),
            "server_rules_unverified" => Strings.Ai_BuildServerRulesUnverified,
            "approval_missing" => Strings.Ai_BuildApprovalMissing,
            _ => Strings.Ai_BuildApiUnavailable
        };
        Assert.Equal(expected, live.Conclusion);
        Assert.Equal(expected, history.Conclusion);
        Assert.Empty(live.Notice);
        Assert.Empty(history.Notice);
    }

    [Theory]
    [InlineData("""{"query":"Sodium","token":"private"}""", "Sodium")]
    [InlineData("""{"query":"access_token=private"}""", null)]
    [InlineData("""{"query":{"token":"private"}}""", null)]
    [InlineData("{", null)]
    public void MissingPreviewUsesOnlyTheDisplayField(string arguments, string? expected)
    {
        var step = new ToolCardViewModel(new("call", "search_mods", false, arguments, "private"),
            Guid.NewGuid(), null);
        Assert.Equal(expected is null ? Strings.Ai_SearchMods :
            string.Format(Strings.Ai_ToolStep, Strings.Ai_SearchMods, expected), step.Summary);
    }

    [Fact]
    public void HistoryGroupsConsecutiveStepsInOrderAndTotalsUsagePerUserTurn()
    {
        var display = AiChatViewModel.Arrange([
            Message(ChatRole.User, Text("帮我配轻量整合包")),
            Message(ChatRole.Assistant, Text("先搜索模组。")) with { Usage = new(7, 3, 10) },
            Message(ChatRole.Assistant, Call("search_mods")) with { Usage = new(15, 1, 16) },
            Message(ChatRole.Tool, Step(new("call1", "search_mods", false, Stage: ToolStage.Completed,
                Preview: new("", Mod: "Sodium")))),
            Message(ChatRole.Assistant, Text(""), Call("get_mod_versions")),
            Message(ChatRole.Tool, Step(new("call2", "get_mod_versions", false, Stage: ToolStage.Completed))),
            Message(ChatRole.Assistant, Text("全部完成。")) with { Usage = new(25, 2, 27) },
            Message(ChatRole.User, Text("再检查一下。")),
            Message(ChatRole.Assistant, Text("正在核对。")) with { Usage = new(30, 3, 33) },
            Message(ChatRole.Assistant, Text("已核对。")) with { Usage = new(null, null, 41) }
        ]).ToArray();

        Assert.Equal(new[] { true, false, true, false }, display.Select(m => m.IsUser));
        Assert.Equal(new[] { "先搜索模组。", "steps", "全部完成。" }, Labels(display[1]));
        var group = display[1].Parts[1].ToolGroup!;
        Assert.Equal(new[] { Strings.Ai_SearchMods, Strings.Ai_ReadModVersions }, group.Steps.Select(s => s.Title));
        Assert.Equal(string.Format(Strings.Ai_ToolStep, Strings.Ai_SearchMods, "Sodium"), group.Steps[0].Summary);
        Assert.False(group.IsExpanded);
        group.ToggleCommand.Execute(null);
        Assert.True(group.IsExpanded);
        Assert.Equal(string.Format(Strings.Ai_Usage, 47, 6, 53), display[1].Usage);
        Assert.Equal(string.Format(Strings.Ai_TotalTokens, 74), display[3].Usage);
    }

    [Fact]
    public void RepeatedPlanIsHiddenButRevisionsAndRollbackWarningsRemainVisible()
    {
        const string plan = "方案如下：实例 Fresh，Minecraft 1.21，Fabric 0.16。";
        var reply = AiChatViewModel.Arrange([
            Message(ChatRole.User, Text("创建一个实例")),
            Message(ChatRole.Assistant, Text("初步方案：实例 Fresh。")),
            Message(ChatRole.Assistant, Text(plan)),
            Message(ChatRole.Assistant, Text(plan), Call("create_instance")),
            Message(ChatRole.Tool, Step(new("call", "create_instance", true, Stage: ToolStage.Failed)),
                new(ChatPartKind.Approval, ChatPartState.Done, "", Approval: ApprovalDecision.Once),
                new(ChatPartKind.Rollback, ChatPartState.Error, "Fresh", ChatError.RollbackFailed))
        ]).Last();

        Assert.Equal(new[] { "初步方案：实例 Fresh。", plan, "steps", "" }, Labels(reply));
        Assert.Contains(Strings.Ai_Failed, reply.Parts[2].ToolGroup!.Header);
        Assert.Equal(string.Format(Strings.Ai_RollbackFailed, "Fresh"), reply.Parts[3].Status);
    }

    [Fact]
    public async Task LiveTurnTracksStreamingTextAndApprovalBySourceMessage()
    {
        AiChatViewModel vm = null!;
        var plan = Message(ChatRole.Assistant, Text("方案：为 Fresh 安装 Sodium。")) with { Usage = new(5, 4, 9) };
        var tool = new ToolExecution("call_1", "create_instance", true);
        var request = Message(ChatRole.Tool, Step(tool));
        var final = Message(ChatRole.Assistant, new ChatPart(ChatPartKind.Text, ChatPartState.Pending, ""));
        var loop = new ScriptedLoop(publish =>
        {
            var user = Message(ChatRole.User, Text("安装 Sodium。"));
            publish(new(AgentEventKind.AgentStart));
            publish(new(AgentEventKind.MessageStart, user));
            publish(new(AgentEventKind.MessageEnd, user));
            publish(new(AgentEventKind.MessageStart, plan));
            publish(new(AgentEventKind.MessageEnd, plan));
            publish(new(AgentEventKind.ToolExecutionStart, request, Tool: tool));
            var turn = Assert.IsType<ChatTurnViewModel>(vm.Messages[1]);
            Assert.True(turn.IsExpanded);
            turn.ToggleCommand.Execute(null);
            Assert.True(turn.IsExpanded);
            var group = turn.Parts.Last().ToolGroup!;
            Assert.False(group.IsExpanded);
            group.ToggleCommand.Execute(null);
            Assert.True(group.IsExpanded);
            group.ToggleCommand.Execute(null);
            var approval = tool with
            {
                Stage = ToolStage.Approval, Preview = new("Fresh", "1.21.8", "0.17.0", "0.129", PlannedMods: ["Sodium 1.0"])
            };
            publish(new(AgentEventKind.ApprovalRequested, request with { Parts = [Step(approval)] }, Tool: approval));
            var step = Assert.Single(group.Steps);
            group.ToggleCommand.Execute(null);
            Assert.True(group.IsExpanded);
            Assert.True(step.NeedsApproval);
            Assert.Contains("Fresh", step.Summary);
            Assert.Contains("Sodium 1.0", step.Summary);
            Assert.Contains("Fabric API 0.129", step.Summary);
            step.AllowOnceCommand.Execute(null);
            var finished = approval with { Stage = ToolStage.Completed, Result = "{}" };
            publish(new(AgentEventKind.ToolExecutionEnd, request with { Parts = [Step(finished)] }, Tool: finished));
            Assert.False(step.NeedsApproval);
            Assert.DoesNotContain("Sodium 1.0", step.Summary);
            Assert.False(group.IsExpanded);
            Assert.Equal(Strings.Ai_Completed, step.Stage);

            publish(new(AgentEventKind.MessageStart, final));
            publish(new(AgentEventKind.Reasoning, final));
            Assert.Equal(Strings.Ai_Thinking, turn.Parts[^2].Status);
            publish(new(AgentEventKind.MessageUpdate, final, Delta: "全部完成。"));
            Assert.Equal("全部完成。", turn.Parts.Last().Text);
            publish(new(AgentEventKind.MessageEnd, final with { Parts = [Text("已完成。")], Usage = new(10, 3, 13) }));
            publish(new(AgentEventKind.TurnEnd));
            publish(new(AgentEventKind.AgentEnd));
            Assert.Equal("已完成。", turn.Parts.Last().Text);
            Assert.Empty(turn.Conclusion);
            Assert.False(turn.IsSettled);
            publish(new(AgentEventKind.AgentSettled));
        });
        vm = CreateViewModel(loop);

        await vm.InitializeAsync();
        vm.Prompt = "安装 Sodium。";
        await vm.SendCommand.ExecuteAsync(null);

        Assert.Equal((request.Id, ApprovalDecision.Once), loop.Decision);
        Assert.Equal(2, vm.Messages.Count);
        var settled = Assert.IsType<ChatTurnViewModel>(vm.Messages[1]);
        Assert.True(settled.IsSettled);
        Assert.False(settled.IsExpanded);
        Assert.Equal("已完成。", settled.Conclusion);
        Assert.Equal(string.Format(Strings.Ai_Usage, 15, 7, 22), settled.Usage);
        settled.ToggleCommand.Execute(null);
        Assert.True(settled.IsExpanded);
        Assert.Equal(new[] { "", plan.Parts[0].Text, "steps", "" }, Labels(settled));
        Assert.Equal("已完成。", settled.Conclusion);
        Assert.All(settled.Parts.Where(p => p.ToolGroup is null && p.Text.Length == 0),
            part => Assert.Equal(Strings.Ai_ThoughtProcess, part.Status));
        settled.ToggleCommand.Execute(null);
        Assert.False(settled.IsExpanded);
    }

    [Fact]
    public void SettledHistoryTurnReplacesThinkingPlaceholderWithStaticLabel()
    {
        var final = Message(ChatRole.Assistant, Text("完成。")) with { IsFinal = true, ElapsedMs = 2500 };
        var turn = Assert.IsType<ChatTurnViewModel>(AiChatViewModel.Arrange([final]).Single());

        Assert.True(turn.IsSettled);
        Assert.Equal(string.Format(Strings.Ai_CompletedSeconds, 2), turn.Header);
        Assert.Equal("完成。", turn.Conclusion);
        Assert.Equal(Strings.Ai_ThoughtProcess, Assert.Single(turn.Parts).Status);
        Assert.NotEqual(Strings.Ai_Thinking, turn.Parts[0].Status);
    }

    [Fact]
    public void ToolUpdatesRespectManualExpansionAndRestoreItAfterApproval()
    {
        var group = new ToolGroupViewModel();
        var first = (Guid.NewGuid(), 0);
        var second = (Guid.NewGuid(), 0);
        var tool = new ToolExecution("one", "list_instances", false);
        group.Apply(first, tool, null);
        group.ToggleCommand.Execute(null);
        group.Apply(first, tool with { Stage = ToolStage.Completed }, null);
        Assert.True(group.IsExpanded);
        var write = new ToolExecution("two", "create_instance", true, Stage: ToolStage.Approval);
        group.Apply(second, write, (_, _) => true);
        group.Apply(second, write with { Stage = ToolStage.Rejected }, null);
        Assert.True(group.IsExpanded);
        Assert.Contains(Strings.Ai_Rejected, group.Header);
    }

    [Theory]
    [InlineData("已完成。")]
    [InlineData("初步方案")]
    public void PlanFollowUpKeepsFirstTextInProcessEvenIfRepeated(string answer)
    {
        var turn = new ChatTurnViewModel(live: true);
        turn.Project(Message(ChatRole.Assistant, Text("初步方案")));
        turn.Project(Message(ChatRole.Assistant, Text(answer)));
        Assert.Empty(turn.Conclusion);
        Assert.Equal(new[] { "", "初步方案", answer }, Labels(turn));
        turn.Settle(ChatError.None);
        Assert.Equal(answer, turn.Conclusion);
        Assert.Equal(new[] { "", "初步方案" }, Labels(turn));
    }

    [Fact]
    public void VerificationIsVisibleWithoutCopyableTextAndUsesPersistedDuration()
    {
        var final = Message(ChatRole.Assistant, new ChatPart(ChatPartKind.Verification, ChatPartState.Done,
            "Fresh\n1.21\nsodium.jar")) with { IsFinal = true, ElapsedMs = 13999, Usage = new(null, null, 42) };
        var turn = Assert.IsType<ChatTurnViewModel>(AiChatViewModel.Arrange([final]).Single());
        Assert.Empty(turn.Conclusion);
        Assert.False(turn.IsExpanded);
        Assert.Equal(Strings.Ai_VerifiedFiles + Environment.NewLine + final.Parts[0].Text, turn.Notice);
        Assert.Equal(string.Format(Strings.Ai_TotalTokens, 42), turn.Usage);
        Assert.Equal(string.Format(Strings.Ai_CompletedSeconds, 13), turn.Header);
    }

    [Theory]
    [InlineData(true, ChatError.RolledBack)]
    [InlineData(false, ChatError.RollbackFailed)]
    public void ErrorAndRollbackRemainVisibleOutsideProcess(bool attachedToTool, ChatError rollbackError)
    {
        var rollback = new ChatPart(ChatPartKind.Rollback, ChatPartState.Error, "Fresh", rollbackError);
        var step = Step(new("call", "install_mod", true, Stage: ToolStage.Failed));
        var final = Message(ChatRole.Assistant, new ChatPart(ChatPartKind.Text, ChatPartState.Error,
            "失败", ChatError.Network)) with { IsFinal = true };
        var messages = new List<ChatMessage>
        {
            Message(ChatRole.Tool, attachedToTool ? [step, rollback] : [step]), final
        };
        if (!attachedToTool)
            messages.Add(Message(ChatRole.Assistant, rollback));
        var turn = Assert.IsType<ChatTurnViewModel>(AiChatViewModel.Arrange(messages).Single());
        Assert.Equal(Strings.Ai_Completed, turn.Header);
        Assert.Equal("失败", turn.Conclusion);
        Assert.Equal(Strings.Ai_NetworkError + Environment.NewLine +
            string.Format(attachedToTool ? Strings.Ai_RolledBack : Strings.Ai_RollbackFailed, "Fresh"), turn.Notice);
        Assert.Equal(new[] { "", "steps" }, Labels(turn));
    }

    [Fact]
    public void StopAtToolDoesNotPromotePriorNarration()
    {
        var turn = new ChatTurnViewModel(live: true);
        turn.Project(Message(ChatRole.Assistant, Text("开始安装"), Call("install_mod")));
        turn.Project(Message(ChatRole.Tool, Step(new("call", "install_mod", true, Stage: ToolStage.Cancelled))));
        turn.Settle(ChatError.Stopped);
        Assert.Empty(turn.Conclusion);
        Assert.Equal(Strings.Ai_Stopped, turn.Notice);
        Assert.Equal(new[] { "", "开始安装", "steps" }, Labels(turn));
    }

    private static string[] Labels(ChatMessageViewModel reply) => reply.Parts
        .Select(part => part.ToolGroup is null ? part.Text : "steps")
        .ToArray();

    [Fact]
    public async Task HomeAndFailureNavigationKeepConversationAndAllowSwitchingAndClearing()
    {
        var instances = new FakeGameInstanceService();
        var pack = new GameInstance { Name = "Pack", VersionName = "Pack", InstanceDirectory = "pack" };
        instances.CreatedInstances.AddRange([pack, new() { Name = "Other", InstanceDirectory = "other" }]);
        var vm = CreateViewModel(new ScriptedLoop(_ => { }), instances);
        var session = vm.ActiveSessionId;
        vm.Prompt = "draft";
        Assert.True(await vm.FocusInstanceAsync(pack));
        Assert.Equal("draft", vm.Prompt);
        Assert.Equal("Pack", vm.LinkedInstance?.InstanceName);
        vm.SelectedLinkChoice = vm.LinkChoices.Last();
        Assert.Equal("Pack", vm.LinkedInstance?.InstanceName);
        await vm.LinkSelectedInstanceCommand.ExecuteAsync(null);
        Assert.Equal("Other", vm.LinkedInstance?.InstanceName);
        vm.ClearLinkedInstanceCommand.Execute(null);
        Assert.Null(vm.LinkedInstance);
        vm.Prompt = "";
        Assert.True(await vm.FocusInstanceAsync(null, new(Launcher.Application.Services.LaunchFailureKind.StartupFailed,
            "Pack", "Pack", null, null, null)));
        Assert.True(vm.LinkedInstance?.HasFailure);
        Assert.Equal(Strings.Ai_AnalyzePrompt, vm.Prompt);
        Assert.Equal(session, vm.ActiveSessionId);
    }

    [Fact]
    public async Task CrashAnalysisStartsFreshWithRedactedReportAndCurrentOutput()
    {
        var instances = new FakeGameInstanceService();
        instances.CreatedInstances.Add(new() { Name = "Pack", VersionName = "Pack", InstanceDirectory = "pack",
            MinecraftVersion = "1.20.1", Loader = LoaderKind.Fabric });
        var loop = new ScriptedLoop(_ => { });
        var vm = CreateViewModel(loop, instances);
        var session = vm.ActiveSessionId;
        vm.Prompt = "another conversation";
        Assert.True(await vm.PrepareAnalysisAsync(new(Launcher.Application.Services.LaunchFailureKind.RuntimeAbnormalExit,
            "Pack", "Pack", 17, null, null) { OutputTail = "trace SECRET\n--accessToken PRIVATE", ExportSensitiveValues = ["SECRET"] }));
        await vm.SendCommand.ExecuteAsync(null);
        Assert.NotEqual(session, vm.ActiveSessionId);
        Assert.True(loop.Repair);
        Assert.Contains("Pack", loop.Question);
        Assert.Contains("1.20.1", loop.Question);
        Assert.Contains("17", loop.Question);
        Assert.Contains("trace", loop.Question);
        Assert.DoesNotContain("SECRET", loop.Question);
        Assert.DoesNotContain("PRIVATE", loop.Question);
        Assert.DoesNotContain("another conversation", loop.Question);
    }

    [Fact]
    public async Task SidebarLinkerLoadsInstancesAndSendsSelectedContext()
    {
        var instances = new FakeGameInstanceService();
        instances.CreatedInstances.AddRange([
            new() { Name = "Pack", VersionName = "Pack", InstanceDirectory = "pack", MinecraftVersion = "1.20.1", Loader = LoaderKind.Fabric },
            new() { Name = "Other", VersionName = "Other", InstanceDirectory = "other" }]);
        var loop = new ScriptedLoop(_ => { });
        var vm = CreateViewModel(loop, instances);

        await vm.ActivateAsync();

        Assert.Equal(new[] { "Pack", "Other" }, vm.LinkChoices.Select(choice => choice.InstanceName).ToArray());
        Assert.Null(vm.LinkedInstance);
        Assert.True(vm.NeedsLink);
        vm.SelectedLinkChoice = vm.LinkChoices[0];
        Assert.Null(vm.LinkedInstance);
        await vm.LinkSelectedInstanceCommand.ExecuteAsync(null);
        Assert.True(vm.HasLinkedInstance);
        Assert.False(vm.NeedsLink);
        Assert.Contains("1.20.1", vm.LinkedSummary);
        vm.Prompt = "check this instance";
        await vm.SendCommand.ExecuteAsync(null);
        Assert.Equal("Pack", loop.Linked?.InstanceName);
        vm.ClearLinkedInstanceCommand.Execute(null);
        Assert.Null(vm.LinkedInstance);
        Assert.Equal(2, vm.LinkChoices.Count);
    }

    [Fact]
    public async Task ReactivatingAiPageRefreshesLinkChoicesAndKeepsSelectedInstance()
    {
        var instances = new FakeGameInstanceService();
        instances.CreatedInstances.AddRange([
            new() { Name = "Pack", VersionName = "Pack", InstanceDirectory = "pack" },
            new() { Name = "Other", InstanceDirectory = "other" }]);
        var vm = CreateViewModel(new ScriptedLoop(_ => { }), instances);
        await vm.ActivateAsync();
        vm.SelectedLinkChoice = vm.LinkChoices.Single(choice => choice.InstanceName == "Pack");
        await vm.LinkSelectedInstanceCommand.ExecuteAsync(null);

        instances.CreatedInstances.RemoveAt(1);
        await vm.ActivateAsync();

        Assert.Equal("Pack", Assert.Single(vm.LinkChoices).InstanceName);
        Assert.Equal("Pack", vm.LinkedInstance?.InstanceName);

        instances.CreatedInstances.Clear();
        await vm.ActivateAsync();
        Assert.Empty(vm.LinkChoices);
        Assert.Null(vm.LinkedInstance);
        Assert.False(vm.HasLinkChoices);
    }

    [Theory]
    [InlineData(ToolStage.Rejected, false)]
    [InlineData(ToolStage.Completed, false)]
    [InlineData(ToolStage.Failed, true)]
    public async Task ToolSettlementAndRefreshNeverLinkAnUnselectedInstance(ToolStage stage, bool rollback)
    {
        var instances = new FakeGameInstanceService();
        instances.CreatedInstances.Add(new() { Name = "Fabulously Optimized", InstanceDirectory = "pack" });
        var loop = new ScriptedLoop(publish =>
        {
            publish(new(AgentEventKind.AgentStart));
            var tool = new ToolExecution("call", "install_mod", true, Stage: stage);
            var message = Message(ChatRole.Tool, rollback
                ? new ChatPart(ChatPartKind.Rollback, ChatPartState.Done, "")
                : Step(tool));
            publish(new(AgentEventKind.ToolExecutionEnd, message, Tool: tool));
            publish(new(AgentEventKind.AgentSettled));
        });
        var vm = CreateViewModel(loop, instances);
        await vm.ActivateAsync();
        // A WPF ComboBox can select the first item while its source is refreshed.
        vm.SelectedLinkChoice = Assert.Single(vm.LinkChoices);
        vm.Prompt = "build a new instance";
        await vm.SendCommand.ExecuteAsync(null);
        await vm.ActivateAsync();
        Assert.Null(vm.LinkedInstance);
        Assert.Null(loop.Linked);
        vm.NewChatCommand.Execute(null);
        Assert.Null(vm.LinkedInstance);
        Assert.Null(vm.SelectedLinkChoice);
    }

    [Fact]
    public async Task MissingCandidateCannotReplaceAnExistingLink()
    {
        var instances = new FakeGameInstanceService();
        instances.CreatedInstances.AddRange([
            new() { Name = "Pack", InstanceDirectory = "pack" },
            new() { Name = "Other", InstanceDirectory = "other" }]);
        var vm = CreateViewModel(new ScriptedLoop(_ => { }), instances);
        await vm.ActivateAsync();
        vm.SelectedLinkChoice = vm.LinkChoices[0];
        await vm.LinkSelectedInstanceCommand.ExecuteAsync(null);
        vm.SelectedLinkChoice = vm.LinkChoices[1];
        instances.CreatedInstances.RemoveAt(1);
        await vm.LinkSelectedInstanceCommand.ExecuteAsync(null);
        Assert.Equal("Pack", vm.LinkedInstance?.InstanceName);
    }

    private static AiChatViewModel CreateViewModel(IAgentLoop loop, FakeGameInstanceService? instances = null)
    {
        var dispatcher = ImmediateUiDispatcher.Instance;
        var configuration = new AiConfigurationViewModel(new EmptyConfigurationStore(),
            NullLogger<AiConfigurationViewModel>.Instance);
        return new AiChatViewModel(loop, new MemorySessionStore(), configuration, dispatcher,
            new ClipboardService(dispatcher, NullLogger<ClipboardService>.Instance),
            new FloatingMessageService(), NullLogger<AiChatViewModel>.Instance, instances, new TestSettingsService(new()));
    }

    private static ChatMessage Message(ChatRole role, params ChatPart[] parts) =>
        new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, role, parts);

    private static ChatPart Text(string text) => new(ChatPartKind.Text, ChatPartState.Done, text);

    private static ChatPart Call(string name) =>
        new(ChatPartKind.ToolCall, ChatPartState.Done, "", Tool: new ToolExecution("call", name, false));

    private static ChatPart Step(ToolExecution tool) =>
        new(ChatPartKind.ToolExecution, ChatPartState.Done, "", Tool: tool);

    private sealed class ScriptedLoop(Action<Action<AgentEvent>> script) : IAgentLoop
    {
        public Task RunAsync(ChatSession session, ChatConfiguration configuration, string prompt,
            Action<AgentEvent> publish, CancellationToken cancellationToken)
        {
            Question = prompt;
            Repair = configuration.AnalyzeFailure;
            script(publish);
            return Task.CompletedTask;
        }

        public Task RunAsync(ChatSession session, ChatConfiguration configuration, string prompt,
            Action<AgentEvent> publish, CancellationToken cancellationToken, AgentInstanceContext? linkedInstance)
        {
            Linked = linkedInstance;
            return RunAsync(session, configuration, prompt, publish, cancellationToken);
        }

        public string Question { get; private set; } = "";
        public bool Repair { get; private set; }
        public AgentInstanceContext? Linked { get; private set; }
        public (Guid, ApprovalDecision) Decision { get; private set; }

        public bool Decide(Guid messageId, ApprovalDecision decision)
        {
            Decision = (messageId, decision);
            return true;
        }
    }

    private sealed class EmptyConfigurationStore : IChatConfigurationStore
    {
        public Task<ChatSettings> LoadSettingsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(ChatSettings.Empty.WithProvider(new(Guid.Empty, "", "http://localhost:8888/v1",
                ChatProvider.Unsloth, [new("local")], "local")));

        public Task<ChatSettings> SaveSettingsAsync(ChatSettings settings, Guid? keyProviderId, string? apiKey,
            CancellationToken cancellationToken) => Task.FromResult(settings);
    }

    private sealed class MemorySessionStore : IChatSessionStore
    {
        public Task<IReadOnlyList<ChatSessionSummary>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ChatSessionSummary>>([]);

        public Task<ChatSession> LoadAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RenameAsync(Guid id, string title, CancellationToken token) => throw new NotSupportedException();
        public Task DeleteAsync(Guid id, CancellationToken token) => throw new NotSupportedException();
        public Task ClearAsync(CancellationToken token) => throw new NotSupportedException();

        public Task AppendAsync(Guid sessionId, ChatMessage message, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
