// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.UI;

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

/// <summary>
/// The input of a database: its type, and the connection string or file.
/// </summary>
public partial class DatabaseInput : UserControl
{
    public DatabaseInput()
    {
        this.InitializeComponent();
        this.cboType.ItemsSource = DatabaseType.All;
        this.cboType.SelectedIndex = 0;
    }

    public event EventHandler? LocationChanged;

    public DatabaseType Type
    {
        get => (DatabaseType)this.cboType.SelectedItem!;
        set => this.cboType.SelectedItem = value;
    }

    /// <summary>Gets the connection string or file.</summary>
    public string Location => this.txtLocation.Text?.Trim() ?? string.Empty;

    /// <summary>Gets or sets a value indicating whether a file that does not exist yet can be selected.</summary>
    public bool AllowsNewFile { get; set; }

    private void Type_Changed(object? sender, SelectionChangedEventArgs e)
    {
        this.lblLocation.Text = this.Type.IsFile ? "Database file:" : "Connection string:";
        this.btnSelect.Content = this.Type.IsFile ? "Browse..." : "Create...";
        this.txtLocation.PlaceholderText = this.Type.Example;
        this.txtLocation.Text = string.Empty;
    }

    private void Location_Changed(object? sender, TextChangedEventArgs e)
    {
        this.LocationChanged?.Invoke(this, EventArgs.Empty);
    }

    private async void Select_Click(object? sender, RoutedEventArgs e)
    {
        var window = (Window)TopLevel.GetTopLevel(this)!;
        try
        {
            var location = this.Type.IsFile
                               ? await this.SelectFileAsync(window.StorageProvider)
                               : await new ConnectionDialog(this.Type, this.Location).ShowDialog<string?>(window);
            if (location != null)
            {
                this.txtLocation.Text = location;
            }
        }
        catch (Exception ex)
        {
            await MessageDialog.Show(window, "Database not selected", ex.Message);
        }
    }

    private async Task<string?> SelectFileAsync(IStorageProvider storage)
    {
        FilePickerFileType[] types =
        [
            new("SQLite databases") { Patterns = ["*.db", "*.sqlite", "*.sqlite3"] },
            new("All files") { Patterns = ["*"] }
        ];

        var file = this.AllowsNewFile
                       ? await storage.SaveFilePickerAsync(
                             new FilePickerSaveOptions { DefaultExtension = "db", FileTypeChoices = types })
                       : (await storage.OpenFilePickerAsync(
                              new FilePickerOpenOptions { FileTypeFilter = types })).FirstOrDefault();

        return file?.TryGetLocalPath();
    }
}
