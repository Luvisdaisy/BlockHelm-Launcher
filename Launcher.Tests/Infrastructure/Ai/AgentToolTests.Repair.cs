/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.App.Resources;
using Launcher.Application.Services;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;
using Launcher.Infrastructure.Ai;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed partial class AgentToolTests
{
    private GameInstance CrashPack()
    {
        var pack = LinkPack(new(LaunchFailureKind.RuntimeAbnormalExit, "Pack", "Pack", 1, null, null,
            new(LaunchFailureCategory.OutOfMemory, "", "", "")) { OutputTail = "ERROR old crash" });
        Directory.CreateDirectory(pack.InstanceDirectory);
        return pack;
    }

    private void PlanMemory(int amount)
    {
        script.Call("inspect_instance", Pack);
        script.Call("set_instance_memory", new { mode = "manual", memoryMb = amount });
    }

    [Theory]
    [InlineData(ApprovalDecision.Cancelled)]
    [InlineData(ApprovalDecision.Rejected)]
    public async Task RepairNeedsLiveConsentAndRejectsUnrelatedTools(ApprovalDecision decision)
    {
        var pack = CrashPack();
        script.Call("repair_game_files", new { });
        script.Call("authorize_launch_option", new { option = "AutoRepair" });
        script.Call("install_required_java", new { });
        script.Call("remove_mod", new { fileName = "../saves/data.jar" });
        script.Call("add_repair_mod", new { slug = "https://other" });
        PlanMemory(5120);
        await RunAsync(_ => decision, repair: new());
        Assert.Single(Approvals);
        Assert.All(Results.Take(5), result => Assert.Equal(ToolStage.Failed, result.Stage));
        Assert.Equal(4096, pack.MemoryMb);
        Assert.Equal(0, host.Started);
        Assert.Equal(0, host.Repairs);
        Assert.Empty(catalog.Installed);
    }

    [Fact]
    public async Task FifthFailureStopsBeforeSixthWriteWithFreshRedactedEvidenceAndDurableReport()
    {
        CrashPack();
        host.Failure = new LaunchProcessExitedException(new LaunchFailureReport(
            LaunchFailureKind.StartupAbnormalExit, "Pack", "Pack", 9, null, null,
            new(LaunchFailureCategory.ModVersionIncompatible, "", "", ""))
            { OutputTail = "new failure SECRET", ExportSensitiveValues = ["SECRET"] });
        script.Call("analyze_error_text", new { });
        for (var i = 0; i < 6; i++)
            PlanMemory(4608 + i * 128);
        var saved = await RunAsync(_ => ApprovalDecision.Once, repair: new());
        Assert.Single(Approvals);
        Assert.Equal(5, host.Started);
        Assert.Equal(4, saved.Messages.SelectMany(m => m.Parts).Count(p => p.Approval == ApprovalDecision.ApprovedPlan));
        Assert.Contains("approved_plan", Audit);
        Assert.Contains("new failure", script.Requests[3].GetRawText());
        Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(saved) + JsonSerializer.Serialize(script.Requests) + Audit);
        var final = saved.Messages.Last();
        Assert.True(final.IsFinal);
        Assert.Contains(string.Format(Strings.Ai_RepairLimit, 5), final.Parts[0].Text);
        Assert.Contains(Strings.Ai_RepairAdvice, final.Parts[0].Text);
        Assert.Contains("new failure", final.Parts[0].Text);
        Assert.Equal(5, final.Parts[0].Text.Split(Strings.Ai_SetMemory).Length - 1);
    }

    [Fact]
    public async Task TimeoutReplansOnceAndWorldVerificationEndsDespiteOldErrors()
    {
        var pack = CrashPack();
        host.TimeoutOnce = true;
        PlanMemory(4608);
        PlanMemory(5120);
        PlanMemory(5632);
        var saved = await RunAsync(_ => ApprovalDecision.Once, repair: new(3, 0, 1));
        Assert.Single(Approvals);
        Assert.Equal(2, host.Started);
        Assert.Equal(5120, pack.MemoryMb);
        Assert.True(host.Options?.RepairVerification);
        Assert.Equal(LaunchExtras.None, host.Options?.ApprovedExtras);
        Assert.Contains("timeout", script.Requests[2].GetRawText());
        Assert.True(host.Options?.VerifyWorld);
        Assert.Equal(1, host.WorldCloseRequests);
        Assert.Contains(Strings.Ai_WorldVerified, saved.Messages.Last().Parts[0].Text);
    }

    [Fact]
    public async Task UserStopDuringVerificationKeepsAppliedChangeAndReportsInterruption()
    {
        var pack = CrashPack();
        PlanMemory(4608);
        PlanMemory(5120);
        var saved = await RunAsync(_ => ApprovalDecision.Once, repair: new(5, 30, 60),
            onLaunch: cancel => cancel.Cancel());
        Assert.Single(Approvals);
        Assert.Equal(1, host.Started);
        Assert.Equal(4608, pack.MemoryMb);
        var final = saved.Messages.Last();
        Assert.True(final.IsFinal);
        Assert.Contains(Strings.Ai_RepairStopped, final.Parts[0].Text);
        Assert.Contains(Strings.Ai_VerificationStopped, final.Parts[0].Text);
    }

    [Fact]
    public async Task RemovalOnlyMovesTheApprovedJarWithinModsAndRechecksItsContents()
    {
        var pack = CrashPack();
        var mod = Assert.Single(await catalog.GetModsAsync(pack, default));
        var directory = Directory.CreateDirectory(Path.Combine(pack.InstanceDirectory, "mods"));
        mod.FullPath = Path.Combine(directory.FullName, mod.FileName);
        await File.WriteAllTextAsync(mod.FullPath, "original");
        script.Call("remove_mod", new { fileName = mod.FileName });
        await RunAsync(_ =>
        {
            File.WriteAllText(mod.FullPath, "changed");
            return ApprovalDecision.Once;
        }, repair: new(1, 0, 1));
        Assert.Equal("mod_changed", Results.Last().ErrorCode);
        Assert.Equal("changed", await File.ReadAllTextAsync(mod.FullPath));
        Assert.Equal(0, host.Started);

        script.Call("remove_mod", new { fileName = mod.FileName });
        await RunAsync(_ => ApprovalDecision.Once, repair: new(1, 0, 1));
        Assert.Equal(2, Approvals.Count());
        Assert.False(File.Exists(mod.FullPath));
        Assert.Equal("changed", await File.ReadAllTextAsync(mod.FullPath + ".removed"));
        Assert.Equal(1, host.Started);
    }

    [Fact]
    public async Task RepairBoundaryRejectsSaveAndSiblingPathsEvenForMatchingJarNames()
    {
        var pack = CrashPack();
        var boundary = new RepairBoundary();
        foreach (var path in new[] { Path.Combine(pack.InstanceDirectory, "saves"), TempRoot })
        {
            var mod = new LocalMod { FileName = "data.jar", FullPath = Path.Combine(path, "data.jar") };
            await Assert.ThrowsAsync<InvalidDataException>(() => boundary.FingerprintAsync(pack, mod, default));
            Assert.Throws<InvalidDataException>(() => boundary.Remove(pack, mod));
        }
    }

    [Theory]
    [InlineData("add_repair_mod")]
    [InlineData("install_missing_mod")]
    public async Task MissingDependencyEnablesTheApprovedLocalJarWithoutDownloading(string tool)
    {
        var report = MissingClothReport();
        var pack = LinkPack(report);
        var directory = Directory.CreateDirectory(Path.Combine(pack.InstanceDirectory, "mods"));
        var requester = catalog.Mods[0];
        requester.ModId = "fastquit";
        requester.Version = "3.1.3";
        var path = Path.Combine(directory.FullName, "cloth-config-21.11.153-fabric.jar.disabled");
        await File.WriteAllTextAsync(path, "original");
        catalog.Mods.Add(new()
        {
            ModId = "cloth-config", Name = "Cloth Config", Version = "21.11.153",
            FileName = Path.GetFileName(path), FullPath = path, IsEnabled = false
        });
        ToolPreview preview;
        if (tool == "add_repair_mod")
        {
            // The automatic path selects install_missing_mod. Check the alternate
            // model-selected repair tool independently with the same capability.
            var context = new AgentToolContext { Instances = [pack] };
            context.RepairState.Cycle = new(linkedInstance!, new());
            var add = new AddRepairModTool(catalog, catalog, new(), new RepairBoundary());
            var args = JsonSerializer.SerializeToElement(new { slug = "cloth-config" });
            preview = (await add.PrepareAsync(args, context, default))!;
            context.ApproveOnce(add, preview);
            var result = await add.ExecuteAsync(args, context, new InlineProgress<ToolProgress>(_ => { }), default);
            Assert.Null(result.ErrorCode);
        }
        else
        {
            script.Offline = true;
            var saved = await RunAsync(_ => ApprovalDecision.Once, repair: new(1, 0, 2));
            var approval = Assert.Single(Approvals).Tool!;
            Assert.Equal(tool, approval.Name);
            preview = approval.Preview!;
            Assert.Equal(1, host.Started);
            Assert.Equal(1, host.WorldCloseRequests);
            Assert.Contains(Strings.Ai_WorldVerified, saved.Messages.Last().Parts[0].Text);
            Assert.Empty(script.Requests);
        }
        Assert.True(preview.EnableMod);
        Assert.Equal(Path.GetFileName(path), preview.Mod);
        Assert.False(File.Exists(path));
        Assert.Equal("original", await File.ReadAllTextAsync(path[..^".disabled".Length]));
        Assert.Empty(catalog.Installed);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("version")]
    [InlineData("changed")]
    [InlineData("remove")]
    public async Task DisabledDependencyCannotBeOverwrittenOrRemovedAsAWorkaround(string scenario)
    {
        var pack = LinkPack(MissingClothReport());
        var directory = Directory.CreateDirectory(Path.Combine(pack.InstanceDirectory, "mods"));
        catalog.Mods[0].ModId = "fastquit";
        catalog.Mods[0].Version = "3.1.3";
        var path = Path.Combine(directory.FullName, "cloth-config.jar.disabled");
        await File.WriteAllTextAsync(path, "original");
        var mod = new LocalMod
        {
            ModId = "cloth-config", Version = scenario == "version" ? "1.0.0" : "21.11.153",
            FileName = Path.GetFileName(path), FullPath = path, IsEnabled = false
        };
        catalog.Mods.Add(mod);
        if (scenario == "duplicate")
            catalog.Mods.Add(new() { ModId = "cloth-config", FileName = "other.jar", IsEnabled = true });
        if (scenario == "remove")
        {
            var context = new AgentToolContext { Instances = [pack] };
            context.RepairState.Cycle = new(linkedInstance!, new());
            var remove = new RemoveRepairModTool(catalog, new RepairBoundary(), new());
            var blocked = await Assert.ThrowsAsync<ToolException>(() => remove.PrepareAsync(
                JsonSerializer.SerializeToElement(new { fileName = mod.FileName }), context, default));
            Assert.Equal("required_dependency_protected", blocked.Code);
        }
        else
        {
            script.Call("add_repair_mod", new { slug = "cloth-config" });
            await RunAsync(_ =>
            {
                if (scenario == "changed")
                    File.WriteAllText(path, "changed");
                return ApprovalDecision.Once;
            }, repair: new(1, 0, 1));
            Assert.NotNull(Results.Last().ErrorCode);
        }
        Assert.True(File.Exists(path));
        Assert.False(File.Exists(path + ".removed"));
        Assert.Empty(catalog.Installed);
        Assert.Equal(0, host.Started);
    }

    private static LaunchFailureReport MissingClothReport() =>
        new(LaunchFailureKind.StartupAbnormalExit, "Pack", "Pack", 1, null, null,
            new(LaunchFailureCategory.ModDependencyMissing, "", "", "")
            {
                Details = [
                    new(LaunchFailureDetailKind.MissingDependency, ModName: "fastquit", ModVersion: "3.1.3",
                        DependencyName: "cloth-config", DependencyId: "cloth-config", RequiredVersion: "any version"),
                    new(LaunchFailureDetailKind.MissingDependency, ModName: "fastquit", ModVersion: "3.1.3",
                        DependencyName: "cloth-config", DependencyId: "cloth-config", RequiredVersion: ">=16.0.0")
                ]
            });
}
