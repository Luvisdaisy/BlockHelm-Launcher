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

    public bool HasLinkChoices => LinkChoices.Count > 0;
    public bool HasLinkedInstance => LinkedInstance is not null;
    public bool NeedsLink => LinkedInstance is null;

    private string SettingsSummary => LinkedInstance is not { } link ? "" : string.Format(Strings.Ai_LinkSummary,
        link.Minecraft, LoaderDisplayNameProvider.GetDisplayName(link.Loader), link.LoaderVersion,
        link.MemoryMode == MemorySettingsMode.Auto ? Strings.Settings_MemoryModeAuto : $"{link.MemoryMb} MB",
        link.JavaMode == JavaSelectionMode.Auto ? Strings.Settings_JavaSelectionAuto : Strings.Settings_JavaSelectionManual);

    public string LinkedSummary => SettingsSummary +
        (LinkedInstance?.HasFailure == true ? Environment.NewLine + Strings.Ai_ReadOnlyFailure : "");

    private AgentInstanceContext? pendingAnalysis;

    public async Task<bool> PrepareAnalysisAsync(LaunchFailureReport report)
    {
        await InitializeAsync();
        if (!await LoadLinkAsync(null, report, null) || LinkedInstance is not { HasFailure: true } link)
            return false;

        Select(ChatSession.Create());
        LinkedInstance = pendingAnalysis = link;
        Prompt = link.AnalysisMessage(Strings.Ai_AnalyzePrompt, SettingsSummary);
        return true;
    }

    partial void OnLinkedInstanceChanged(AgentInstanceContext? value)
    {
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
            LinkedInstance = null;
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
            var choices = new List<AgentInstanceContext>(list.Count);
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
            }
            if (current is not null && !matched)
                LinkedInstance = null;
            LinkChoices = choices;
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
