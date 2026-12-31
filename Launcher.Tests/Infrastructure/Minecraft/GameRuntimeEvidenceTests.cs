/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Diagnostics;
using Launcher.Application.Services;
using Launcher.Infrastructure.Minecraft;

namespace Launcher.Tests.Infrastructure.Minecraft;

public sealed class GameRuntimeEvidenceTests
{
    [Theory]
    [InlineData("Alex joined the game")]
    [InlineData("System chat: Alex joined the game")]
    [InlineData("System chat: Alex加入了游戏")]
    public void OnlyIntegratedLocalPlayerJoinConfirmsWorldEntry(string join)
    {
        var evidence = new GameRuntimeLogEvidence();
        const string prefix = "[12:00:00] [Server thread/INFO]: ";
        evidence.Observe(prefix + "Preparing level \"World\"");
        evidence.Observe(prefix + "Alex joined the game");
        Assert.Equal(new GameRuntimeEvidence(), evidence.Snapshot(false));

        evidence.Observe(prefix + "Starting integrated minecraft server version 1.21");
        evidence.Observe(prefix + "Preparing level \"World\"");
        evidence.Observe(prefix + "Alex[/127.0.0.1:1234] logged in with entity id 1 at (0, 0, 0)");
        evidence.Observe(prefix + "Alex joined the game");
        Assert.Equal(new GameRuntimeEvidence(true, true, false), evidence.Snapshot(true));

        evidence.Observe(prefix + "Alex[local:E:123] logged in with entity id 1 at (0, 0, 0)");
        evidence.Observe(prefix + "Steve joined the game");
        evidence.Observe("[Render thread/INFO]: Alex joined the game");
        Assert.False(evidence.Snapshot(false).LocalWorldEnteredObserved);
        evidence.Observe(prefix + join);
        Assert.Equal(new GameRuntimeEvidence(false, true, true), evidence.Snapshot(false));
    }

    [Fact]
    public void XmlEventsRecognizeLocalizedJoinAndKeepStreamsSeparate()
    {
        var evidence = new GameRuntimeLogEvidence();
        void Event(string message, string thread = "Server thread")
        {
            evidence.Observe("stdout", $"  <log4j:Event logger=\"MinecraftServer\" timestamp=\"1\" level=\"INFO\" thread=\"{thread}\">");
            evidence.Observe("stdout", $"    <log4j:Message><![CDATA[{message}]]></log4j:Message>");
            evidence.Observe("stdout", "  </log4j:Event>");
        }

        Event("Starting integrated minecraft server version 1.21.11");
        Event("Loading 48 chunks for player spawn...");
        Event("准备生成区域中：16%");
        Event("Alex[local:E:123] logged in with entity id 17 at (0, 0, 0)");
        evidence.Observe("stdout", "<log4j:Event level=\"INFO\" thread=\"Render thread\">");
        evidence.Observe("stderr", "<log4j:Message><![CDATA[Alex加入了游戏]]></log4j:Message>");
        evidence.Observe("stdout", "<log4j:Message><![CDATA[Alex加入了游戏]]></log4j:Message>");
        evidence.Observe("stdout", "</log4j:Event>");
        Assert.Equal(new GameRuntimeEvidence(false, true, false), evidence.Snapshot(false));
        Event("Alex加入了游戏");
        Assert.Equal(new GameRuntimeEvidence(false, true, true), evidence.Snapshot(false));
    }

    [Fact]
    public void GbkDecodedJoinRequiresMatchingLocalLoginAndDamagedCdataTerminator()
    {
        var evidence = new GameRuntimeLogEvidence();
        void Event(string message, string terminator = "]]>")
        {
            evidence.Observe("<log4j:Event level=\"INFO\" thread=\"Server thread\">");
            evidence.Observe($"<log4j:Message><![CDATA[{message}{terminator}</log4j:Message>");
            evidence.Observe("</log4j:Event>");
        }

        const string damagedJoin = "\u9354\u72B2\u53C6\u6D5C\u55D8\u7236\u93B4\u5EEC";
        Event("Starting integrated minecraft server version 1.21.11");
        Event("Alex[local:E:123] logged in with entity id 17 at (0, 0, 0)");
        Event("Steve" + damagedJoin, "]>");
        Assert.False(evidence.Snapshot(false).LocalWorldEnteredObserved);
        Event("Alex" + damagedJoin, "]>");
        Assert.True(evidence.Snapshot(false).LocalWorldEnteredObserved);
    }

    [Fact]
    public void WrappingExitTaskPreservesEvidenceAndCloseRequest()
    {
        var evidence = new GameRuntimeEvidence(true, true, false);
        var session = new GameLaunchSession("instance", "name", Task.FromResult(LaunchExitResult.Success),
            runtimeEvidence: () => evidence, closeRequest: () => GameCloseRequestResult.Requested);
        var wrapped = session.WithExitTask(Task.FromResult(LaunchExitResult.Success));
        Assert.Equal(evidence, wrapped.GetRuntimeEvidence());
        Assert.Equal(GameCloseRequestResult.Requested, wrapped.RequestClose());
    }

    [Fact]
    public void UnassociatedProcessCannotBeClosed()
    {
        using var process = new Process();
        var controls = new GameProcessControls(process, new GameRuntimeLogEvidence());
        Assert.Equal(GameCloseRequestResult.Failed, controls.RequestClose());
        Assert.Equal(new GameRuntimeEvidence(), controls.GetEvidence());
    }
}
