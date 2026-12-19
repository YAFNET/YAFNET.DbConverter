// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.UI;

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

using Serilog;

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

    /// <summary>Gets the connection string of the server that reads or creates a backup, null if none is needed.</summary>
    public string? Server => this.ServerType == null ? null : this.txtServer.Text?.Trim() ?? string.Empty;

    /// <summary>Gets a value indicating whether nothing is missing.</summary>
    public bool IsComplete => this.Location.Length > 0 && this.Server != string.Empty;

    /// <summary>Gets or sets a value indicating whether this is the destination instead of the source.</summary>
    public bool IsDestination { get; set; }

    /// <summary>Gets or sets a value indicating whether a file that does not exist yet can be selected.</summary>
    public bool AllowsNewFile { get; set; }

    private DatabaseType? ServerType => this.IsDestination ? this.Type.DestinationServer : this.Type.SourceServer;

    private void Type_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (this.cboType.SelectedItem == null)
        {
            return;
        }

        // The connection strings of two types of servers are different.
        var server = this.ServerType;
        this.lblServer.IsVisible = this.txtServer.IsVisible = this.btnServer.IsVisible = server != null;
        this.lblServer.Text = $"{server?.Name}:";
        this.txtServer.PlaceholderText = server?.ServerExample;
        this.txtServer.Text = string.Empty;
        this.lblLocation.Text = this.Type switch
        {
            { IsBackup: true } => "Backup file:",
            { IsFile: true } => "Database file:",
            _ => "Connection string:"
        };
        this.btnSelect.Content = this.Type.IsFile ? "Browse..." : "Create...";
        this.txtLocation.PlaceholderText = this.Type.Example;
        this.txtLocation.Text = string.Empty;
        this.LocationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Location_Changed(object? sender, TextChangedEventArgs e)
    {
        this.LocationChanged?.Invoke(this, EventArgs.Empty);
    }

    private async void Select_Click(object? sender, RoutedEventArgs e)
    {
        await this.SelectAsync(
            this.txtLocation,
            window => this.Type.IsFile
                          ? this.SelectFileAsync(window.StorageProvider)
                          : new ConnectionDialog(this.Type, this.Location).ShowDialog<string?>(window));
    }

    private async void Server_Click(object? sender, RoutedEventArgs e)
    {
        await this.SelectAsync(
            this.txtServer,
            window => new ConnectionDialog(this.ServerType!, this.Server!, false).ShowDialog<string?>(window));
    }

    private async Task SelectAsync(TextBox box, Func<Window, Task<string?>> select)
    {
        var window = (Window)TopLevel.GetTopLevel(this)!;
        try
        {
            if (await select(window) is { } text)
            {
                box.Text = text;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "The selection of a database of type {Type} failed", this.Type.Name);
            await MessageDialog.Show(window, "Database not selected", ex.Message);
        }
    }

    private async Task<string?> SelectFileAsync(IStorageProvider storage)
    {
        FilePickerFileType[] types =
        [
            new(this.Type.Name) { Patterns = [.. this.Type.FileExtensions.Select(extension => $"*{extension}")] },
            new("All files") { Patterns = ["*"] }
        ];

        var file = this.AllowsNewFile || (this.IsDestination && this.Type.IsBackup)
                       ? await storage.SaveFilePickerAsync(
                             new FilePickerSaveOptions 
                             {
                                 DefaultExtension = this.Type.FileExtensions[0].TrimStart('.'), FileTypeChoices = types
                             })
                       : (await storage.OpenFilePickerAsync(
                              new FilePickerOpenOptions { FileTypeFilter = types })).FirstOrDefault();

        return file?.TryGetLocalPath();
    }
}
