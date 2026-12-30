/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App.Resources;
using Launcher.App.Utilities;
using Launcher.Domain.Models.Ai;

namespace Launcher.App.ViewModels.Ai;

public sealed partial class ToolGroupViewModel : ObservableObject
{
    private readonly Dictionary<(Guid, int), ToolCardViewModel> bySource = [];

    public ObservableCollection<ToolCardViewModel> Steps { get; } = [];

    private bool expandedByUser;
    private bool awaitingApproval;
    public bool IsExpanded => awaitingApproval || expandedByUser;

    public string Header
    {
        get
        {
            var current = Steps.FirstOrDefault(s => s.IsActive) ??
                Steps.LastOrDefault(s => s.Execution.Stage != ToolStage.Completed);
            return current is null
                ? string.Format(Strings.Ai_ToolStepsCompleted, Steps.Count,
                    string.Join(Strings.Ai_ToolStepSeparator, Steps.Select(s => s.Title).Distinct()))
                : string.Format(Strings.Ai_ToolStepsStatus, Steps.Count, current.Stage);
        }
    }

    [RelayCommand]
    private void Toggle()
    {
        if (awaitingApproval)
            return;
        expandedByUser = !expandedByUser;
        OnPropertyChanged(nameof(IsExpanded));
    }

    internal void Apply((Guid MessageId, int Index) key, ToolExecution execution,
        Func<Guid, ApprovalDecision, bool>? decide)
    {
        if (!bySource.TryGetValue(key, out var step))
        {
            step = new(execution, key.MessageId, decide);
            bySource.Add(key, step);
            Steps.Add(step);
        }
        else
        {
            if (step.Execution.Stage == execution.Stage && step.Execution.Preview == execution.Preview
                && step.Execution.Percent == execution.Percent)
                return;
            step.Execution = execution;
        }
        var wasExpanded = IsExpanded;
        awaitingApproval = Steps.Any(s => s.NeedsApproval);
        if (wasExpanded != IsExpanded)
            OnPropertyChanged(nameof(IsExpanded));
        OnPropertyChanged(nameof(Header));
    }
}

public sealed partial class ToolCardViewModel(ToolExecution tool, Guid messageId,
    Func<Guid, ApprovalDecision, bool>? decide) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Stage), nameof(Summary), nameof(NeedsApproval))]
    private ToolExecution execution = tool;

    internal bool IsActive => Execution.Stage is not (ToolStage.Completed or ToolStage.Failed
        or ToolStage.Cancelled or ToolStage.Rejected);
    public bool NeedsApproval => decide is not null && Execution.Stage == ToolStage.Approval;

    public string Title => Execution.Name switch
    {
        "get_latest_versions" or "resolve_target_versions" => Strings.Ai_ReadVersions,
        "list_minecraft_versions" => Strings.Ai_ListMinecraftVersions,
        "get_loader_versions" => Strings.Ai_ReadLoaderVersions,
        "list_instances" => Strings.Ai_ReadInstances,
        "search_mods" => Strings.Ai_SearchMods,
        "get_mod_versions" => Strings.Ai_ReadModVersions,
        "get_instance_mods" => Strings.Ai_ReadMods,
        "prepare_instance" => Strings.Ai_PrepareInstance,
        "create_instance" => Strings.Ai_CreateInstance,
        "install_mod" => Strings.Ai_InstallMod,
        _ => Strings.Ai_UnknownTool
    };

    public string Stage => Execution.Stage == ToolStage.Installing && Execution.Percent is { } percent
        ? string.Format(Strings.Ai_InstallProgress, Strings.Ai_Installing, percent)
        : StageLabel;

    private string StageLabel => Execution.Stage switch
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

    public string Summary
    {
        get
        {
            var target = AiToolTargetFormatter.Format(Execution, NeedsApproval);
            return string.IsNullOrWhiteSpace(target) ? Title : string.Format(Strings.Ai_ToolStep, Title, target);
        }
    }

    [RelayCommand]
    private void AllowOnce() => decide?.Invoke(messageId, ApprovalDecision.Once);

    [RelayCommand]
    private void Reject() => decide?.Invoke(messageId, ApprovalDecision.Rejected);
}
