/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed partial class AgentToolTests
{
    private const string CompositionRequest = "创建 Minecraft 1.20.1 实例，Fabric Loader 固定在 0.16.0，" +
        "实例名称叫 Fresh，安装模组 Alpha，调整内存到 5120 MB，然后启动验证。";

    private void QueueCompositionBuild()
    {
        script.Call("search_mods", new { query = "a" });
        script.Call("get_mod_versions", new { projectId = "a" });
        script.Call("create_instance", new { targetId = "t1", instanceName = "Fresh", versionIds = new[] { "a" } });
    }

    [Fact]
    public async Task LinkedSettingsUseFreshInspectionsAndDoNotAcceptTextAsExecution()
    {
        var instance = LinkPack();
        script.Text("内存和 Java 已设置。");
        script.Call("inspect_instance", Pack);
        script.Call("set_instance_memory", new { mode = "manual", memoryMb = 5120 });
        script.Call("set_instance_java", new { runtimeId = "j1" });
        script.Call("inspect_instance", Pack);
        script.Call("set_instance_java", new { runtimeId = "j1" });
        var session = await RunAsync(_ => ApprovalDecision.Once, prompt: "调整内存为 5120 MB，然后设置 Java。");

        Assert.Equal(new[] { "set_instance_memory", "set_instance_java" }, Approvals.Select(e => e.Tool!.Name));
        Assert.Contains(Results, r => r.Name == "set_instance_java" && r.ErrorCode == "tools_disabled");
        Assert.Equal(5120, instance.MemoryMb);
        Assert.Equal("private-java-path", instance.SelectedJavaExecutablePath);
        Assert.Equal("task_summary\nPack\nmemory\njava", session.Messages[^1].Parts[0].Text);
    }

    [Fact]
    public async Task UnexecutedTasksRemainIncompleteAfterTextOnlyReplies()
    {
        LinkPack();
        script.Text("已完成优化和启动。");
        script.Text("已启动游戏。");
        var saved = await RunAsync(_ => ApprovalDecision.Once, prompt: "调整内存到 5120 MB，然后启动验证。");
        Assert.Empty(Approvals);
        Assert.Equal(0, host.Started);
        Assert.Equal("task_summary\nPack\nincomplete", saved.Messages[^1].Parts[0].Text);
    }

    private void QueueComposition(bool tryOther = false)
    {
        QueueCompositionBuild();
        if (tryOther)
            script.Call("inspect_instance", new { instanceName = "Fresh-Other" });
        script.Call("inspect_instance", new { instanceName = "Fresh" });
        script.Call("set_instance_memory", new { mode = "manual", memoryMb = 5120 });
        script.Call("inspect_launch", new { instanceName = "Fresh" });
        script.Call("launch_instance", new { });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ComposedBuildRequiresIndependentApprovalsAndKeepsTheCreatedTarget(bool rejectMemory)
    {
        var other = new GameInstance
        {
            Name = "Fresh-Other", VersionName = "Fresh-Other", InstanceDirectory = Path.Combine(TempRoot, "other"),
            MinecraftVersion = "1.20.1", Loader = LoaderKind.Fabric, MemoryMb = 4096
        };
        instances.CreatedInstances.Add(other);
        QueueComposition(tryOther: true);
        await RunAsync(e => rejectMemory && e.Tool!.Name == "set_instance_memory"
            ? ApprovalDecision.Rejected : ApprovalDecision.Once, prompt: CompositionRequest, verification: new(3, 0, 2));

        var created = Assert.Single(instances.CreatedInstances.Where(i => i.Name == "Fresh"));
        Assert.Equal(new[] { "a" }, catalog.Installed);
        Assert.Equal(4096, other.MemoryMb);
        Assert.Contains(Results, r => r.Name == "inspect_instance" && r.ErrorCode is not null);
        Assert.Equal(rejectMemory
                ? new[] { "create_instance", "set_instance_memory" }
                : new[] { "create_instance", "set_instance_memory", "launch_instance" },
            Approvals.Select(e => e.Tool!.Name));
        Assert.All(Approvals, e => Assert.Equal("Fresh", e.Tool!.Preview!.InstanceName));
        Assert.Equal(rejectMemory ? 0 : 1, instances.SaveCallCount);
        Assert.Equal(rejectMemory ? 0 : 1, host.Started);
        if (!rejectMemory)
        {
            Assert.Equal(5120, created.MemoryMb);
            Assert.Equal(created.InstanceDirectory, host.Session!.InstanceDirectory);
            Assert.Equal("Fresh", host.Session.InstanceName);
        }
    }

    [Fact]
    public async Task ReplacedCreatedInstanceCannotUseTheMemoryApproval()
    {
        QueueComposition();
        GameInstance? replacement = null;
        await RunAsync(e =>
        {
            if (e.Tool!.Name == "set_instance_memory")
            {
                var original = Assert.Single(instances.CreatedInstances);
                replacement = new GameInstance
                {
                    Name = original.Name, VersionName = original.VersionName,
                    InstanceDirectory = Path.Combine(TempRoot, "replacement"), MinecraftVersion = original.MinecraftVersion,
                    Loader = original.Loader, LoaderVersion = original.LoaderVersion, MemoryMb = 4096
                };
                instances.CreatedInstances[0] = replacement;
            }
            return ApprovalDecision.Once;
        }, prompt: CompositionRequest, verification: new(3, 0, 2));

        Assert.NotNull(replacement);
        Assert.Equal(4096, replacement.MemoryMb);
        Assert.Equal(0, instances.SaveCallCount);
        Assert.Equal(0, host.Started);
        Assert.Contains(Results, r => r.Name == "set_instance_memory" && r.ErrorCode == "instance_changed");
        Assert.DoesNotContain(Approvals, e => e.Tool!.Name == "launch_instance");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedLaunchAfterCreationRequiresItsOwnRepairApproval(bool approveRepair)
    {
        host.Failure = new LaunchFailedException(new(LaunchFailureKind.StartupFailed, "Fresh", "Fresh",
            null, null, null, new(LaunchFailureCategory.GameFileIntegrity, "", "", "",
                GameFileFailureReason: GameFileRepairFailureReason.Missing)), new IOException());
        QueueCompositionBuild();
        var saved = await RunAsync(e => e.Tool!.Name == "repair_game_files" && !approveRepair
                ? ApprovalDecision.Rejected : ApprovalDecision.Once,
            prompt: "创建 Minecraft 1.20.1 实例，Fabric Loader 固定在 0.16.0，实例名称叫 Fresh，安装模组 Alpha，启动验证，失败的话尝试修复。",
            verification: new(3, 0, 2));

        Assert.Equal(new[] { "create_instance", "launch_instance", "repair_game_files" }, Approvals.Select(e => e.Tool!.Name));
        Assert.All(Approvals, e => Assert.Equal("Fresh", e.Tool!.Preview!.InstanceName));
        Assert.Contains(Results, r => r.Name == "launch_instance" && r.ErrorCode == "launch_failed");
        Assert.Equal(approveRepair ? ToolStage.Completed : ToolStage.Rejected, Results.Last().Stage);
        Assert.Equal(approveRepair ? 2 : 1, host.Started);
        Assert.Equal(approveRepair ? 1 : 0, host.Repairs);
        Assert.Single(instances.CreatedInstances);
        Assert.Contains(saved.Messages.SelectMany(m => m.Parts), p => p.Kind == ChatPartKind.Verification);
        Assert.Contains(saved.Messages.SelectMany(m => m.Parts), p => p.Kind == ChatPartKind.BuildStatus && p.Text.StartsWith("task_summary\n"));
    }

    [Fact]
    public async Task CompositeRepairCannotReplaceTheFailedLaunchWithAnEarlierChatTarget()
    {
        var session = ChatSession.Create();
        var other = new GameInstance { Name = "Earlier", InstanceDirectory = Path.Combine(TempRoot, "earlier") };
        launches.Complete(launches.Start(session.Id, other, TempRoot), null, 0);
        InspectPack();
        host.Failure = new LaunchFailedException(new(LaunchFailureKind.StartupFailed, "Pack", "Pack",
            null, null, null, new(LaunchFailureCategory.GameFileIntegrity, "", "", "",
                GameFileFailureReason: GameFileRepairFailureReason.Missing)), new IOException());
        await RunAsync(_ => ApprovalDecision.Once, history: session, prompt: "启动 Pack，失败的话尝试修复。", verification: new(3, 0, 2));

        Assert.DoesNotContain(Results, r => r.Name == "read_launch_diagnostics" && r.ErrorCode is null);
        Assert.Equal(1, host.Repairs);
        Assert.All(Approvals, a => Assert.Equal("Pack", a.Tool!.Preview!.InstanceName));
    }

    [Fact]
    public async Task QueuedLaunchCannotBorrowTheNextTasksPermission()
    {
        QueueCompositionBuild();
        script.Call("inspect_instance", new { instanceName = "Fresh" });
        script.Calls("", ("set_instance_memory", new { mode = "manual", memoryMb = 5120 }),
            ("inspect_launch", new { instanceName = "Fresh" }), ("launch_instance", new { }));
        script.Call("inspect_launch", _ =>
        {
            Assert.Equal(0, host.Started);
            Assert.Equal(1, instances.SaveCallCount);
            return new { instanceName = "Fresh" };
        });
        script.Call("launch_instance", new { });
        await RunAsync(_ => ApprovalDecision.Once, prompt: CompositionRequest, verification: new(3, 0, 2));

        Assert.Equal(new[] { "create_instance", "set_instance_memory", "launch_instance" }, Approvals.Select(e => e.Tool!.Name));
        Assert.Contains(Results, r => r.Name == "inspect_launch" && r.ErrorCode is not null);
        Assert.Contains(Results, r => r.Name == "launch_instance" && r.ErrorCode is not null);
        Assert.Equal(1, host.Started);
        Assert.Equal("Fresh", host.Session!.InstanceName);
    }

    [Fact]
    public async Task ExplicitlySkippingLaunchEndsAfterMemoryChange()
    {
        QueueCompositionBuild();
        script.Call("inspect_instance", new { instanceName = "Fresh" });
        script.Call("set_instance_memory", new { mode = "manual", memoryMb = 5120 });
        var saved = await RunAsync(_ => ApprovalDecision.Once, prompt:
            "创建 Minecraft 1.20.1 实例，Fabric Loader 固定在 0.16.0，实例名称叫 Fresh，安装模组 Alpha，调整内存到 5120 MB，不要启动验证。",
            verification: new(3, 0, 2));

        Assert.Equal(new[] { "create_instance", "set_instance_memory" }, Approvals.Select(e => e.Tool!.Name));
        Assert.Equal(5120, Assert.Single(instances.CreatedInstances).MemoryMb);
        Assert.Equal(0, host.Started);
        Assert.DoesNotContain(Results, r => r.Name is "inspect_launch" or "launch_instance");
        Assert.Contains(saved.Messages.Last().Parts, p => p.Kind == ChatPartKind.BuildStatus && p.Text.StartsWith("task_summary\n"));
    }

    [Fact]
    public async Task ModelDisconnectAfterBuildApprovalCompletesTheRequestedTasks()
    {
        QueueCompositionBuild();
        var requestsAtApproval = 0;
        var saved = await RunAsync(e =>
        {
            if (e.Tool!.Name == "create_instance")
            {
                requestsAtApproval = script.Requests.Count;
                script.Offline = true;
            }
            return ApprovalDecision.Once;
        }, prompt: CompositionRequest.Replace("调整内存到 5120 MB", "调整内存"), verification: new(3, 0, 2));

        Assert.Equal(requestsAtApproval, script.Requests.Count);
        Assert.Equal(new[] { "create_instance", "set_instance_memory", "launch_instance" }, Approvals.Select(e => e.Tool!.Name));
        Assert.Equal("Fresh", Assert.Single(instances.CreatedInstances).Name);
        Assert.Equal(new[] { "a" }, catalog.Installed);
        Assert.Equal(0, instances.DeleteCallCount);
        Assert.Equal(1, instances.SaveCallCount);
        Assert.Equal(1, host.Started);
        Assert.True(host.Options!.VerifyWorld);
        Assert.Equal(1, host.WorldCloseRequests);
        Assert.Contains(saved.Messages.SelectMany(m => m.Parts), p => p.Kind == ChatPartKind.Verification);
        Assert.Contains(saved.Messages.Last().Parts, p => p.Kind == ChatPartKind.BuildStatus && p.Text.StartsWith("task_summary\n"));
    }
}
