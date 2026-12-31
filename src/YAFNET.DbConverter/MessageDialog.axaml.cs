// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.UI;

using Avalonia.Controls;
using Avalonia.Interactivity;

/// <summary>
/// A simple message box, as Avalonia does not provide one.
/// </summary>
public partial class MessageDialog : Window
{
    public MessageDialog()
    {
        this.InitializeComponent();
    }

    public static Task Show(Window owner, string title, string text)
    {
        var dialog = new MessageDialog { Title = title };
        dialog.lblText.Text = text;
        dialog.btnOk.IsCancel = true;
        return dialog.ShowDialog(owner);
    }

    /// <summary>
    /// Asks for a confirmation.
    /// </summary>
    public static Task<bool> Confirm(Window owner, string title, string text, string action, string cancel = "Cancel")
    {
        var dialog = new MessageDialog { Title = title };
        dialog.lblText.Text = text;
        dialog.btnOk.Content = action;
        dialog.btnCancel.Content = cancel;
        dialog.btnCancel.IsVisible = true;
        return dialog.ShowDialog<bool>(owner);
    }

    private void Ok_Click(object? sender, RoutedEventArgs e)
    {
        this.Close(true);
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        this.Close(false);
    }
}
