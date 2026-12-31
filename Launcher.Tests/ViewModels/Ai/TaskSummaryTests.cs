/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.App.Resources;
using Launcher.App.ViewModels.Ai;
using Launcher.Domain.Models.Ai;

namespace Launcher.Tests.ViewModels.Ai;

public sealed class TaskSummaryTests
{
    [Fact]
    public void TaskSummaryUsesLocalizedResultsInLiveAndHistory()
    {
        var final = new ChatMessage(Guid.NewGuid(), null, DateTimeOffset.UtcNow, ChatRole.Assistant,
            [new(ChatPartKind.BuildStatus, ChatPartState.Done,
                "task_summary\nPack\nbuilt\nmemory\nunknown\nrunning\nrepaired\nincomplete")], IsFinal: true);
        var live = new ChatTurnViewModel(live: true);
        live.Project(final);
        live.Settle(ChatError.None);
        var history = Assert.IsType<ChatTurnViewModel>(AiChatViewModel.Arrange([final]).Single());
        var expected = string.Join(Environment.NewLine, string.Format(Strings.Ai_TaskSummaryTitle, "Pack"),
            Strings.Ai_TaskSummaryBuilt, Strings.Ai_TaskSummaryMemory, Strings.Ai_TaskSummaryRunning,
            Strings.Ai_TaskSummaryRepaired, Strings.Ai_TaskSummaryIncomplete);
        Assert.Equal(expected, live.Conclusion);
        Assert.Equal(expected, history.Conclusion);
    }
}
