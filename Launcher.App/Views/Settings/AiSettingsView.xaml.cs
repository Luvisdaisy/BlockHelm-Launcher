/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Launcher.App.ViewModels.Settings;

namespace Launcher.App.Views.Settings;

public partial class AiSettingsView : UserControl
{
    private bool resetting;

    public AiSettingsView() => InitializeComponent();

    private void KeyChanged(object sender, RoutedEventArgs e)
    {
        if (!resetting && sender is PasswordBox { DataContext: AiProviderDraft draft } box)
            draft.UpdateKey(box.Password);
    }

    private void ResetPassword(object sender, DependencyPropertyChangedEventArgs e) => ClearBox((PasswordBox)sender);

    private void KeyRevisionChanged(object sender, DataTransferEventArgs e)
    {
        if (e.Property == TagProperty)
            ClearBox((PasswordBox)sender);
    }

    private void ClearBox(PasswordBox box)
    {
        resetting = true;
        try { box.Clear(); }
        finally { resetting = false; }
    }
}
