/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App.Resources;
using Launcher.Domain.Models.Ai;

namespace Launcher.App.ViewModels.Ai;

public sealed partial class ToolCardViewModel(ToolExecution tool, Guid messageId,
    Func<Guid, ApprovalDecision, bool>? decide) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Stage), nameof(Preview), nameof(Details), nameof(ShowProgress), nameof(NeedsApproval))]
    private ToolExecution execution = tool;

    [ObservableProperty]
    private bool isExpanded;

    public bool NeedsApproval => decide is not null && Execution.Stage == ToolStage.Approval;
    public bool ShowProgress => Execution.Percent.HasValue;
    public string Details => string.Join(Environment.NewLine,
        new[] { Execution.Arguments, Execution.Result, Execution.ErrorCode }.Where(value => !string.IsNullOrWhiteSpace(value)));

    public string Title => Execution.Name switch
    {
        "get_latest_versions" => Strings.Ai_ReadVersions,
        "list_instances" => Strings.Ai_ReadInstances,
        "search_mods" => Strings.Ai_SearchMods,
        "get_mod_versions" => Strings.Ai_ReadModVersions,
        "get_instance_mods" => Strings.Ai_ReadMods,
        "create_instance" => Strings.Ai_CreateInstance,
        "install_mod" => Strings.Ai_InstallMod,
        _ => Strings.Ai_UnknownTool
    };

    public string Stage => Execution.Stage switch
    {
        ToolStage.Approval => Strings.Ai_Approval,
        ToolStage.Installing => Strings.Ai_Installing,
        ToolStage.Dependencies => Strings.Ai_Dependencies,
        ToolStage.Verifying => Strings.Ai_Verifying,
        ToolStage.Completed => Strings.Ai_Completed,
        ToolStage.Failed => Strings.Ai_Failed,
        ToolStage.Cancelled => Strings.Ai_Cancelled,
        ToolStage.Rejected => Strings.Ai_Rejected,
        _ => Strings.Ai_Running
    };

    public string Preview
    {
        get
        {
            if (Execution.Preview is not { } p)
                return string.Empty;
            if (!Execution.RequiresApproval)
                return p.Mod ?? p.InstanceName;
            if (!string.IsNullOrWhiteSpace(p.Mod))
                return string.Format(Strings.Ai_ModPreview, p.InstanceName, p.Mod, p.Version,
                    p.Size is long size ? string.Format(Strings.Ai_ByteSize, size) : Strings.Ai_UnknownSize);
            var summary = string.Format(Strings.Ai_CreatePreview, p.InstanceName, p.Minecraft, p.Loader, p.FabricApi);
            return p.PlannedMods is { Length: > 0 } mods
                ? summary + Environment.NewLine + string.Join(", ", mods) : summary;
        }
    }

    [RelayCommand]
    private void ToggleDetails() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private void AllowOnce() => decide?.Invoke(messageId, ApprovalDecision.Once);

    [RelayCommand]
    private void AllowSession() => decide?.Invoke(messageId, ApprovalDecision.Session);

    [RelayCommand]
    private void Reject() => decide?.Invoke(messageId, ApprovalDecision.Rejected);
}
