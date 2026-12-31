/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App.Resources;
using Launcher.App.Utilities;
using Microsoft.Extensions.Logging;
using Launcher.Application.Services;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.App.ViewModels.Ai;

public sealed partial class AiChatViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLinkChoices))]
    private IReadOnlyList<AgentInstanceContext> linkChoices = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LinkedSummary), nameof(HasLinkedInstance), nameof(NeedsLink))]
    private AgentInstanceContext? linkedInstance;

    // Selecting a list item only prepares a candidate. Linking requires an explicit command.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLinkChoice), nameof(NeedsLinkChoice))]
    private AgentInstanceContext? selectedLinkChoice;

    public bool HasLinkChoices => LinkChoices.Count > 0;
    public bool HasLinkedInstance => LinkedInstance is not null;
    public bool NeedsLink => LinkedInstance is null;
    public bool NeedsLinkChoice => SelectedLinkChoice is null;
    public bool CanLinkChoice => SelectedLinkChoice is not null && !ReferenceEquals(SelectedLinkChoice, LinkedInstance);

    private string SettingsSummary => LinkedInstance is not { } link ? "" : string.Format(Strings.Ai_LinkSummary,
        link.Minecraft, LoaderDisplayNameProvider.GetDisplayName(link.Loader), link.LoaderVersion,
        link.MemoryMode == MemorySettingsMode.Auto ? Strings.Settings_MemoryModeAuto : $"{link.MemoryMb} MB",
        link.JavaMode == JavaSelectionMode.Auto ? Strings.Settings_JavaSelectionAuto : Strings.Settings_JavaSelectionManual);

    public string LinkedSummary => LinkedInstance is not { } link ? string.Empty :
        $"{link.InstanceName} · {SettingsSummary}" +
        (link.HasFailure ? Environment.NewLine + Strings.Ai_ReadOnlyFailure : "");

    private AgentInstanceContext? pendingAnalysis;

    public async Task<bool> PrepareAnalysisAsync(LaunchFailureReport report)
    {
        await InitializeAsync();
        if (!await LoadLinkAsync(null, report, null) || LinkedInstance is not { HasFailure: true } link)
            return false;

        Select(ChatSession.Create());
        LinkedInstance = pendingAnalysis = link;
        SelectedLinkChoice = link;
        Prompt = link.AnalysisMessage(Strings.Ai_AnalyzePrompt, SettingsSummary);
        return true;
    }

    partial void OnLinkedInstanceChanged(AgentInstanceContext? value)
    {
        OnPropertyChanged(nameof(CanLinkChoice));
        if (!ReferenceEquals(pendingAnalysis, value))
            pendingAnalysis = null;
        if (Prompt == Strings.Ai_AnalyzePrompt)
            Prompt = string.Empty;
        if (value?.HasFailure == true && string.IsNullOrWhiteSpace(Prompt))
            Prompt = Strings.Ai_AnalyzePrompt;
    }

    [RelayCommand]
    private void ClearLinkedInstance()
    {
        if (IsIdle)
        {
            logger.LogInformation("AI instance link cleared. Reason=ExplicitUnlink");
            LinkedInstance = null;
            SelectedLinkChoice = null;
        }
    }

    [RelayCommand]
    private async Task LinkSelectedInstanceAsync()
    {
        if (IsIdle && CanLinkChoice && SelectedLinkChoice is { } choice)
        {
            var success = await LoadLinkAsync(null, null, choice);
            logger.LogInformation("AI instance link requested. Reason=ExplicitLink Success={Success}", success);
        }
    }

    // Called whenever the shell activates the AI page so instances created after
    // startup can be linked without reopening the launcher.
    public async Task ActivateAsync()
    {
        await InitializeAsync();
        if (IsIdle && pendingAnalysis is null)
            await RefreshLinkChoicesAsync();
    }

    private async Task RefreshLinkChoicesAsync()
    {
        if (linkedInstanceService is null || linkedSettingsService is null)
            return;
        try
        {
            var prefs = await linkedSettingsService.LoadAsync();
            var list = await linkedInstanceService.GetStoredInstancesAsync(prefs);
            var current = LinkedInstance;
            var candidate = SelectedLinkChoice;
            var choices = new List<AgentInstanceContext>(list.Count);
            AgentInstanceContext? refreshedCandidate = null;
            var matched = false;
            foreach (var instance in list)
            {
                if (current is not null && !matched && current.Matches(instance, prefs))
                {
                    matched = true;
                    choices.Add(current);
                }
                else
                {
                    choices.Add(AgentInstanceContext.Create(instance, prefs));
                }
                if (candidate?.Matches(instance, prefs) == true)
                    refreshedCandidate = choices[^1];
            }
            if (current is not null && !matched)
            {
                logger.LogInformation("AI instance link cleared. Reason=InstanceChanged");
                LinkedInstance = null;
            }
            LinkChoices = choices;
            SelectedLinkChoice = refreshedCandidate;
        }
        catch (Exception ex)
        {
            logger.LogWarning("AI instance link list failed. Type={Type} Code={Code}", ex.GetType().Name, ex.HResult);
        }
    }

    public Task<bool> FocusInstanceAsync(GameInstance? instance, LaunchFailureReport? report = null) =>
        LoadLinkAsync(instance, report, null);

    private async Task<bool> LoadLinkAsync(GameInstance? instance, LaunchFailureReport? report, AgentInstanceContext? refresh)
    {
        if (!IsIdle || linkedInstanceService is null || linkedSettingsService is null)
        {
            notifications.Show(Strings.Ai_LinkBusy);
            return false;
        }
        IsBusy = true;
        try
        {
            var prefs = await linkedSettingsService.LoadAsync();
            var list = await linkedInstanceService.GetStoredInstancesAsync(prefs);
            var targets = list.Where(i => refresh is not null ? refresh.Matches(i, prefs) : instance is not null
                ? i.InstanceDirectory == instance.InstanceDirectory && i.Name == instance.Name
                : report is not null && i.Name == report.InstanceName &&
                    (report.InstanceDirectory is null || report.InstanceDirectory == i.InstanceDirectory) &&
                    (string.IsNullOrWhiteSpace(i.VersionName) ? i.MinecraftVersion : i.VersionName) == report.VersionName)
                .Take(2).ToArray();
            if (targets.Length != 1)
            {
                notifications.Show(Strings.Ai_LinkFailed);
                return false;
            }
            var selected = AgentInstanceContext.Create(targets[0], prefs, report);
            LinkChoices = list.Select(i => ReferenceEquals(i, targets[0]) ? selected : AgentInstanceContext.Create(i, prefs))
                .ToArray();
            LinkedInstance = selected;
            SelectedLinkChoice = selected;
            if (report is not null)
                logger.LogInformation("AI instance linked. Reason=LaunchDiagnosis");
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning("AI instance link failed. Type={Type} Code={Code}", ex.GetType().Name, ex.HResult);
            notifications.Show(Strings.Ai_LinkFailed);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
