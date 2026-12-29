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

        JumpToBottom.Visibility = Visibility.Collapsed;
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

        var atEnd = scroll.ScrollableHeight - scroll.VerticalOffset < 4;
        if (atEnd || (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0))
            followTail = atEnd;
        else if (followTail)
            scroll.ScrollToEnd();
        JumpToBottom.Visibility = followTail ? Visibility.Collapsed : Visibility.Visible;
    }

    private void JumpToBottom_OnClick(object sender, RoutedEventArgs e)
    {
        followTail = true;
        JumpToBottom.Visibility = Visibility.Collapsed;
        if (MessageList.Template?.FindName("PART_ScrollViewer", MessageList) is ScrollViewer scroll)
            scroll.ScrollToEnd();
    }
}
