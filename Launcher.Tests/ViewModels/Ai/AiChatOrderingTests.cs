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
        var tool = new ToolExecution("call_1", "install_mod", true);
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
            var group = vm.Messages[1].Parts[1].ToolGroup!;
            Assert.True(group.IsExpanded);
            group.ToggleCommand.Execute(null);
            var approval = tool with
            {
                Stage = ToolStage.Approval, Preview = new("Fresh", Mod: "Sodium", Version: "1.0", Size: 1024)
            };
            publish(new(AgentEventKind.ApprovalRequested, request with { Parts = [Step(approval)] }, Tool: approval));
            var step = Assert.Single(group.Steps);
            Assert.True(group.IsExpanded);
            Assert.True(step.NeedsApproval);
            Assert.Contains("Fresh", step.Summary);
            Assert.Contains("Sodium 1.0", step.Summary);
            Assert.Contains(string.Format(Strings.Ai_ByteSize, 1024), step.Summary);
            step.AllowOnceCommand.Execute(null);
            var finished = approval with { Stage = ToolStage.Completed, Result = "{}" };
            publish(new(AgentEventKind.ToolExecutionEnd, request with { Parts = [Step(finished)] }, Tool: finished));
            Assert.False(step.NeedsApproval);
            Assert.DoesNotContain(string.Format(Strings.Ai_ByteSize, 1024), step.Summary);
            Assert.False(group.IsExpanded);
            Assert.Equal(Strings.Ai_Completed, step.Stage);

            publish(new(AgentEventKind.MessageStart, final));
            publish(new(AgentEventKind.Reasoning, final));
            Assert.Equal(Strings.Ai_Thinking, vm.Messages[1].Parts[2].Status);
            publish(new(AgentEventKind.MessageUpdate, final, Delta: "全部完成。"));
            Assert.Equal("全部完成。", vm.Messages[1].Parts[2].Text);
            publish(new(AgentEventKind.MessageEnd, final with { Parts = [Text("已完成。")], Usage = new(10, 3, 13) }));
            publish(new(AgentEventKind.TurnEnd));
            publish(new(AgentEventKind.AgentEnd));
            publish(new(AgentEventKind.AgentSettled));
        });
        vm = CreateViewModel(loop);

        await vm.InitializeAsync();
        vm.Prompt = "安装 Sodium。";
        await vm.SendCommand.ExecuteAsync(null);

        Assert.Equal((request.Id, ApprovalDecision.Once), loop.Decision);
        Assert.Equal(2, vm.Messages.Count);
        Assert.Equal(new[] { plan.Parts[0].Text, "steps", "已完成。" }, Labels(vm.Messages[1]));
        Assert.Equal(string.Format(Strings.Ai_Usage, 15, 7, 22), vm.Messages[1].Usage);
    }

    private static string[] Labels(ChatMessageViewModel reply) => reply.Parts
        .Select(part => part.ToolGroup is null ? part.Text : "steps")
        .ToArray();

    private static AiChatViewModel CreateViewModel(IAgentLoop loop)
    {
        var dispatcher = ImmediateUiDispatcher.Instance;
        var configuration = new AiConfigurationViewModel(new EmptyConfigurationStore(),
            NullLogger<AiConfigurationViewModel>.Instance);
        return new AiChatViewModel(loop, new MemorySessionStore(), configuration, dispatcher,
            new ClipboardService(dispatcher, NullLogger<ClipboardService>.Instance),
            new FloatingMessageService(), NullLogger<AiChatViewModel>.Instance);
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
            script(publish);
            return Task.CompletedTask;
        }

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
