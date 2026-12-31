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
using Launcher.Domain.Models;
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
    [NotifyPropertyChangedFor(nameof(Title), nameof(Stage), nameof(Summary), nameof(NeedsApproval), nameof(ApprovalHint), nameof(AllowLabel))]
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
        "get_mod_recommendations" => Strings.Ai_RecommendMods,
        "inspect_launch" => Strings.Ai_InspectLaunch,
        "inspect_instance" => Strings.Ai_InspectInstance,
        "analyze_error_text" => Strings.Ai_AnalyzeText,
        "set_instance_memory" => Strings.Ai_SetMemory,
        "set_instance_java" => Strings.Ai_SetJava,
        "check_mod_updates" => Strings.Ai_CheckUpdates,
        "update_mod" => Strings.Ai_UpdateMod,
        "close_game" => Strings.Ai_CloseGame,
        "recycle_repair_backup" => Strings.Ai_RecycleBackup,
        "add_repair_mod" or "install_missing_mod" when Execution.Preview?.EnableMod == true => Strings.Ai_EnableMod,
        "disable_mod" => Strings.Ai_DisableMod,
        "remove_mod" => Strings.Ai_RemoveMod,
        "add_repair_mod" => Strings.Ai_InstallMod,
        "authorize_launch_option" => Strings.Ai_AuthorizeOption,
        "launch_instance" => Strings.Ai_LaunchInstance,
        "read_launch_diagnostics" => Strings.Ai_Diagnostics,
        "repair_game_files" => Strings.Ai_FileRepair,
        "install_required_java" => Strings.Ai_JavaInstall,
        "install_missing_mod" => Strings.Ai_MissingMod,
        "search_mods" => Strings.Ai_SearchMods,
        "get_mod_versions" => Strings.Ai_ReadModVersions,
        "get_instance_mods" => Strings.Ai_ReadMods,
        "prepare_instance" => Strings.Ai_PrepareInstance,
        "create_instance" => Strings.Ai_CreateInstance,
        "install_mod" => Strings.Ai_InstallMod,
        _ => Strings.Ai_UnknownTool
    };

    public string AllowLabel => Execution.RepairLimit is not null
        ? Execution.Name is "repair_game_files" or "install_required_java" ? Strings.Ai_AllowSingleRepair : Strings.Ai_AllowRepair
        : Execution.Name == "create_instance" ? Strings.Ai_AllowBuild : Strings.Ai_AllowOnce;

    public string ApprovalHint
    {
        get
        {
            if (Execution.RepairLimit is { } limit)
            {
                var hint = Execution.Name is "repair_game_files" or "install_required_java"
                    ? Strings.Ai_SingleRepairVerificationHint
                    : string.Format(Strings.Ai_CycleHint, limit) +
                      (Execution.Preview?.SwitchesLaunchMode == true ? Environment.NewLine + Strings.Ai_SwitchLaunchMode : "");
                return hint + Environment.NewLine + Strings.Ai_WorldVerificationHint;
            }
            if (Execution.Name == "launch_instance" && Execution.Preview?.VerifyWorld == true)
                return Strings.Ai_WorldVerificationHint;
            return StandardApprovalHint;
        }
    }

    private string StandardApprovalHint => Execution.Name switch
    {
        "create_instance" => BuildApprovalHint(),
        "close_game" => Strings.Ai_CloseGameHint,
        "recycle_repair_backup" => Strings.Ai_RecycleBackupHint,
        "launch_instance" => Strings.Ai_LaunchHint,
        "update_mod" => Strings.Ai_UpdateHint,
        "set_instance_memory" when Execution.Preview?.SwitchesLaunchMode == true => Strings.Ai_SwitchLaunchMode,
        "set_instance_memory" or "set_instance_java" => Strings.Ai_SettingHint,
        "authorize_launch_option" when Execution.Preview?.LaunchOptions != LaunchExtras.AutoRepair => Strings.Ai_CommandWarning,
        _ => Strings.Ai_RepairHint
    };

    private string BuildApprovalHint()
    {
        var lines = new List<string> { Strings.Ai_ApprovalHint };
        if (Execution.Preview?.OmittedSuggestions is { Length: > 0 } omitted)
            lines.Add(string.Format(Strings.Ai_ProposalOmissions, string.Join(", ", omitted)));
        if (Execution.Preview?.NonReleaseMods is { Length: > 0 } nonRelease)
            lines.Add(string.Format(Strings.Ai_NonReleaseMods, string.Join(", ", nonRelease)));
        if (Execution.Preview?.UnknownLoaderRequirements is { Length: > 0 } unknown)
            lines.Add(string.Format(Strings.Ai_UnknownRequirements, string.Join(", ", unknown)));
        return string.Join(Environment.NewLine, lines);
    }

    public string Stage => Execution.Stage == ToolStage.Installing && Execution.Percent is { } percent
        ? string.Format(Strings.Ai_InstallProgress, Strings.Ai_Installing, percent)
        : StageLabel;

    private string StageLabel => Execution.Stage switch
    {
        ToolStage.Approval => Strings.Ai_Approval,
        ToolStage.Installing => Strings.Ai_Installing,
        ToolStage.Dependencies => Strings.Ai_Dependencies,
        ToolStage.Verifying when Execution.RepairRound is { } round =>
            string.Format(Strings.Ai_RepairVerifying, round, Execution.RepairLimit),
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
