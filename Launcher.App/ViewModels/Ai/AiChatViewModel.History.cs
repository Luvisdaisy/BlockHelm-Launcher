/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App.Resources;
using Launcher.Domain.Models.Ai;

namespace Launcher.App.ViewModels.Ai;

public enum HistoryAction { Rename, Delete, Clear }

public sealed partial class AiChatViewModel
{
    private HistoryAction action;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private bool isHistoryDialogOpen;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmHistoryCommand))]
    private string editedTitle = string.Empty;

    public bool IsRenaming => action == HistoryAction.Rename;
    public string HistoryDialogTitle => action switch
    {
        HistoryAction.Rename => Strings.Ai_Rename,
        HistoryAction.Delete => Strings.Ai_Delete,
        _ => Strings.Ai_Clear
    };
    public string HistoryWarning => action switch
    {
        HistoryAction.Delete => string.Format(Strings.Ai_DeleteWarning, Title),
        HistoryAction.Clear => Strings.Ai_ClearWarning,
        _ => string.Empty
    };

    [RelayCommand]
    private void ManageHistory(HistoryAction operation)
    {
        if (!IsIdle || (!HasSession && operation != HistoryAction.Clear))
            return;
        action = operation;
        EditedTitle = Title;
        OnPropertyChanged(nameof(IsRenaming));
        OnPropertyChanged(nameof(HistoryDialogTitle));
        OnPropertyChanged(nameof(HistoryWarning));
        ConfirmHistoryCommand.NotifyCanExecuteChanged();
        IsHistoryDialogOpen = true;
    }

    [RelayCommand]
    private void CancelHistory() => IsHistoryDialogOpen = false;

    private bool CanConfirmHistory() => !IsRenaming || !string.IsNullOrWhiteSpace(EditedTitle);

    [RelayCommand(CanExecute = nameof(CanConfirmHistory))]
    private async Task ConfirmHistoryAsync()
    {
        if (!IsHistoryDialogOpen || !CanConfirmHistory())
            return;
        await ApplyHistoryAsync(action);
    }

    internal Task ClearSessionsAsync() =>
        IsIdle ? ApplyHistoryAsync(HistoryAction.Clear) : Task.CompletedTask;

    private async Task ApplyHistoryAsync(HistoryAction operation)
    {
        IsBusy = true;
        IsHistoryDialogOpen = false;
        Error = string.Empty;
        try
        {
            switch (operation)
            {
                case HistoryAction.Rename:
                    var title = EditedTitle.Trim();
                    await store.RenameAsync(session.Id, title);
                    ShowSession(session with { Title = title });
                    break;
                case HistoryAction.Delete:
                    await store.DeleteAsync(session.Id);
                    Sessions.Remove(Sessions.Single(item => item.Id == session.Id));
                    Select(ChatSession.Create());
                    break;
                case HistoryAction.Clear:
                    try { await store.ClearAsync(); }
                    finally
                    {
                        // A locked file can interrupt clearing after some sessions were deleted.
                        Select(ChatSession.Create());
                        Sessions = new(await store.ListAsync());
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            ReportStorageError(ex);
            Error = Strings.Ai_HistoryWriteError;
        }
        finally { IsBusy = false; }
    }
}
