/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Launcher.App.ViewModels.Ai;

namespace Launcher.App.Views.Ai;

public partial class AiPageView : UserControl
{
    private bool followTail = true;
    private bool scrollQueued;

    public AiPageView()
    {
        InitializeComponent();
        MessageList.AddHandler(ScrollBar.ScrollEvent, new ScrollEventHandler(MessageList_OnScroll), true);
        Unloaded += (_, _) => CancelScroll();
    }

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
        QueueScroll();
    }

    private void Generation_OnTargetUpdated(object sender, DataTransferEventArgs e)
    {
        // The visibility change follows the entire settlement projection, even if the
        // collapsed turn happens to have exactly the same height as the live turn.
        if (e.Property == VisibilityProperty)
            QueueScroll();
    }

    private void MessageList_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta > 0 && Viewer is { VerticalOffset: > 0 })
            followTail = false;
    }

    private void UserMessage_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // A read-only text box hosts its own ScrollViewer, so scroll the message list directly.
        if (Viewer is not { } scroll)
            return;
        e.Handled = true;
        scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset - e.Delta * 0.5, 0, scroll.ScrollableHeight));
    }

    private void MessageList_OnScroll(object sender, ScrollEventArgs e)
    {
        if (e.OriginalSource is ScrollBar { Orientation: Orientation.Vertical } bar)
            followTail = bar.Maximum - e.NewValue < 4;
    }

    private void MessageList_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer scroll || scroll.TemplatedParent != MessageList)
            return;

        var atEnd = scroll.ScrollableHeight - scroll.VerticalOffset < 4;
        if (atEnd)
            followTail = true;
        else if (DataContext is AiChatViewModel { IsGenerating: true } &&
                 (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0))
            QueueScroll();
        JumpToBottom.Visibility = atEnd || (followTail && scrollQueued) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void JumpToBottom_OnClick(object sender, RoutedEventArgs e)
    {
        followTail = true;
        JumpToBottom.Visibility = Visibility.Collapsed;
        QueueScroll();
    }

    private ScrollViewer? Viewer => MessageList.Template?.FindName("PART_ScrollViewer", MessageList) as ScrollViewer;

    private void QueueScroll()
    {
        if (scrollQueued || !followTail)
            return;
        scrollQueued = true;
        CompositionTarget.Rendering += ScrollAfterLayout;
    }

    private void CancelScroll()
    {
        CompositionTarget.Rendering -= ScrollAfterLayout;
        scrollQueued = false;
    }

    private void ScrollAfterLayout(object? sender, EventArgs e)
    {
        CancelScroll();
        if (followTail)
            Viewer?.ScrollToEnd();
    }
}
