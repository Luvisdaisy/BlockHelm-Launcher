/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Launcher.App.ViewModels.Ai;

namespace Launcher.App.Views.Ai;

public partial class AiPageView : UserControl
{
    private bool followTail = true;

    public AiPageView() => InitializeComponent();

    public FrameworkElement RootElement => PageRoot;

    private void PromptBox_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None || DataContext is not AiChatViewModel chat)
            return;

        e.Handled = true;
        if (!e.IsRepeat && chat.SendCommand.CanExecute(null))
        {
            followTail = true;
            chat.SendCommand.Execute(null);
        }
    }

    private void Send_OnClick(object sender, RoutedEventArgs e)
    {
        followTail = true;
        PromptBox.Focus();
    }

    private void MessageList_OnTargetUpdated(object sender, DataTransferEventArgs e)
    {
        if (e.Property != ItemsControl.ItemsSourceProperty || e.TargetObject != MessageList)
            return;

        followTail = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (MessageList.Template?.FindName("PART_ScrollViewer", MessageList) is ScrollViewer scroll)
                scroll.ScrollToEnd();
        });
    }

    private void MessageList_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer scroll || scroll.TemplatedParent != MessageList)
            return;

        if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
            followTail = scroll.ScrollableHeight - scroll.VerticalOffset < 4;
        else if (followTail)
            scroll.ScrollToEnd();
    }

    private void ApiKeyBox_OnTargetUpdated(object sender, DataTransferEventArgs e)
    {
        if (e.Property == TagProperty)
            ((PasswordBox)sender).Clear();
    }

    private void ApiKeyBox_OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox { DataContext: AiConfigurationViewModel settings } box)
            settings.UpdateKey(box.Password);
    }

    private void ApiKeyBox_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false)
            ((PasswordBox)sender).Clear();
    }
}
