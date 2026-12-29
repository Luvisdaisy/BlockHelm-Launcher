using Launcher.App.Services;
using Launcher.App.ViewModels.Ai;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Tests.ViewModels.Ai;

public sealed class AiChatOrderingTests
{
    [Fact]
    public void ReloadedSessionPlacesReadToolCardsBeforeTrailingAssistantText()
    {
        var messages = Chain(
            Message(ChatRole.User, Text("帮我配轻量整合包")),
            Message(ChatRole.Assistant, Text("先说明方案，接下来我会搜索这些模组。")),
            Message(ChatRole.Assistant, ToolCall("search_mods")),
            Message(ChatRole.Tool, ToolPart("search_mods", requiresApproval: false, ToolStage.Completed)),
            Message(ChatRole.Assistant, Text("全部完成。")));

        var display = AiChatViewModel.Arrange(messages).ToArray();

        Assert.Equal(new[] { "user", "tool", "先说明方案，接下来我会搜索这些模组。", "全部完成。" }, Labels(display));
        var card = display.First(message => message.IsTool).Parts.Single(part => part.ToolCard is not null).ToolCard!;
        Assert.Equal(ToolStage.Completed, card.Execution.Stage);
    }

    [Fact]
    public void ApprovalCardsKeepChronologicalPositionAfterThePlan()
    {
        var messages = Chain(
            Message(ChatRole.User, Text("创建一个实例")),
            Message(ChatRole.Assistant, Text("方案如下：实例 Fresh，Minecraft 1.21，Fabric 0.16。")),
            Message(ChatRole.Assistant, ToolCall("create_instance")),
            Message(ChatRole.Tool, ToolPart("create_instance", requiresApproval: true, ToolStage.Completed)),
            Message(ChatRole.Assistant, Text("实例已创建。")));

        var display = AiChatViewModel.Arrange(messages).ToArray();

        Assert.Equal(new[] { "user", "方案如下：实例 Fresh，Minecraft 1.21，Fabric 0.16。", "tool", "实例已创建。" }, Labels(display));
    }

    [Fact]
    public async Task LiveTurnInsertsReadToolCardBeforePlanAndStillUpdatesIt()
    {
        var plan = Message(ChatRole.Assistant, Text("先说明方案，接下来我会搜索这些模组。"));
        var tool = new ToolExecution("call_1", "search_mods", false, "{}", null, ToolStage.Approval,
            Preview: new("Fresh", Mod: "Sodium"));
        var final = Message(ChatRole.Assistant, Text("全部完成。"));
        var loop = new ScriptedLoop(publish =>
        {
            var user = Message(ChatRole.User, Text("帮我配轻量整合包"));
            publish(new(AgentEventKind.AgentStart));
            publish(new(AgentEventKind.MessageStart, user));
            publish(new(AgentEventKind.MessageEnd, user));
            publish(new(AgentEventKind.MessageStart, plan));
            publish(new(AgentEventKind.MessageEnd, plan));
            var toolMessage = ToolMessage(tool);
            var finishedTool = tool with { Stage = ToolStage.Completed, Result = "{}" };
            publish(new(AgentEventKind.ToolExecutionStart, toolMessage, Tool: tool));
            publish(new(AgentEventKind.ToolExecutionEnd, toolMessage with
            {
                Parts = [new(ChatPartKind.ToolExecution, ChatPartState.Done, "", Tool: finishedTool)]
            }, Tool: finishedTool));
            publish(new(AgentEventKind.MessageStart, final));
            publish(new(AgentEventKind.MessageUpdate, final, Delta: "全部完成。"));
            publish(new(AgentEventKind.MessageEnd, final));
            publish(new(AgentEventKind.TurnEnd));
            publish(new(AgentEventKind.AgentEnd));
            publish(new(AgentEventKind.AgentSettled));
        });
        var vm = CreateViewModel(loop);

        await vm.InitializeAsync();
        vm.Prompt = "帮我配轻量整合包";
        await vm.SendCommand.ExecuteAsync(null);

        Assert.Equal(new[] { "user", "tool", "先说明方案，接下来我会搜索这些模组。", "全部完成。" }, Labels(vm.Messages));
        var card = vm.Messages.First(message => message.IsTool).Parts.Single(part => part.ToolCard is not null).ToolCard!;
        Assert.Equal(ToolStage.Completed, card.Execution.Stage);
        Assert.Equal("Sodium", card.Preview);
    }

    private static string[] Labels(IEnumerable<ChatMessageViewModel> messages) => messages
        .Where(message => message.IsVisible)
        .Select(message => message.IsTool ? "tool" : message.IsUser ? "user" : message.Parts[0].Text)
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

    private static ChatMessage[] Chain(params ChatMessage[] messages)
    {
        var chained = new List<ChatMessage>();
        foreach (var message in messages)
        {
            chained.Add(message with { ParentId = chained.Count == 0 ? null : chained[^1].Id });
        }
        return chained.ToArray();
    }

    private static ChatMessage Message(ChatRole role, params ChatPart[] parts) =>
        new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, role, parts);

    private static ChatPart[] Text(string text) => [new(ChatPartKind.Text, ChatPartState.Done, text)];

    private static ChatPart[] ToolCall(string name) =>
        [new(ChatPartKind.ToolCall, ChatPartState.Done, "", Tool: new ToolExecution("call", name, true))];

    private static ChatPart[] ToolPart(string name, bool requiresApproval, ToolStage stage) =>
        [new(ChatPartKind.ToolExecution, ChatPartState.Done, "", Tool: new ToolExecution("call_" + name, name,
            requiresApproval, "{}", null, stage))];

    private static ChatMessage ToolMessage(ToolExecution tool) =>
        new(Guid.NewGuid(), null, DateTimeOffset.UtcNow, ChatRole.Tool,
            [new(ChatPartKind.ToolExecution, ChatPartState.Done, "", Tool: tool)]);

    private sealed class ScriptedLoop(Action<Action<AgentEvent>> script) : IAgentLoop
    {
        public Task RunAsync(ChatSession session, ChatConfiguration configuration, string prompt,
            Action<AgentEvent> publish, CancellationToken cancellationToken)
        {
            script(publish);
            return Task.CompletedTask;
        }

        public bool Decide(Guid messageId, ApprovalDecision decision) => true;
    }

    private sealed class EmptyConfigurationStore : IChatConfigurationStore
    {
        public Task<ChatSettings> LoadSettingsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(ChatSettings.Empty.WithProvider(new(Guid.Empty, "", "http://localhost:11434/v1",
                ChatProvider.Ollama, [new("local")], "local")));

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
