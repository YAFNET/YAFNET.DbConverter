// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.UI;

using System.Text;

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

using YAF.DbConverter.Schema;
using YAF.DbConverter.Sqlite;
using YAF.DbConverter.SqlServer;

public partial class MainWindow : Window
{
    private CancellationTokenSource? cancellation;

    private bool closeWhenFinished;

    public MainWindow()
    {
        this.InitializeComponent();
        this.Title = $"YAF.NET Database Converter {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}";
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (this.cancellation != null)
        {
            // Close the window as soon as the conversion has stopped.
            this.cancellation.Cancel();
            this.closeWhenFinished = true;
            e.Cancel = true;
        }

        base.OnClosing(e);
    }

    private void Input_Changed(object? sender, RoutedEventArgs e)
    {
        this.btnStart.IsEnabled = TextOf(this.txtSource).Length > 0 && TextOf(this.txtDestination).Length > 0;
    }

    private async void Connection_Click(object? sender, RoutedEventArgs e)
    {
        var connectionString =
            await new SqlServerConnectionDialog(TextOf(this.txtSource)).ShowDialog<string?>(this);
        if (connectionString != null)
        {
            this.txtSource.Text = connectionString;
        }
    }

    private async void Browse_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            FilePickerFileType[] types =
            [
                new("SQLite databases") { Patterns = ["*.db", "*.sqlite", "*.sqlite3"] },
                new("All files") { Patterns = ["*"] }
            ];

            var file = this.rbtCreate.IsChecked == true
                           ? await this.StorageProvider.SaveFilePickerAsync(
                                 new FilePickerSaveOptions { DefaultExtension = "db", FileTypeChoices = types })
                           : (await this.StorageProvider.OpenFilePickerAsync(
                                  new FilePickerOpenOptions { FileTypeFilter = types })).FirstOrDefault();

            if (file?.TryGetLocalPath() is { } path)
            {
                this.txtDestination.Text = path;
            }
        }
        catch (Exception ex)
        {
            await MessageDialog.Show(this, "File not selected", ex.Message);
        }
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        this.cancellation?.Cancel();
    }

    private async void Start_Click(object? sender, RoutedEventArgs e)
    {
        var source = TextOf(this.txtSource);
        var path = TextOf(this.txtDestination);
        var isNew = this.rbtCreate.IsChecked == true;

        var (title, text) = ("Conversion failed", string.Empty);
        this.SetBusy(true);
        try
        {
            if (await this.ConfirmAsync(path, isNew))
            {
                var tables = isNew ? await this.SelectTablesAsync(source) : null;
                if (!isNew || tables != null)
                {
                    var result = await this.ConvertAsync(source, path, isNew, tables);
                    (title, text) = ("Conversion finished", Describe(result));
                }
            }
        }
        catch (OperationCanceledException)
        {
            (title, text) = ("Conversion cancelled", "The conversion was cancelled. The destination was not changed.");
        }
        catch (Exception ex)
        {
            // On Linux only the inner exception tells that the server certificate was rejected.
            var cause = ex.GetBaseException().Message;
            text = ex.Message.Contains(cause) ? ex.Message : $"{ex.Message}\n\n{cause}";
            text += "\n\nThe destination was not changed.";
        }

        this.SetBusy(false);
        if (this.closeWhenFinished)
        {
            this.Close();
        }
        else if (text.Length > 0)
        {
            await MessageDialog.Show(this, title, text);
        }
    }

    private Task<bool> ConfirmAsync(string path, bool isNew)
    {
        if (!isNew)
        {
            return MessageDialog.Confirm(
                this,
                "Replace data",
                $"All rows in the tables of {path} will be replaced by the rows of the source.\n\nStop the forum first, and make a backup if you still need the data.",
                "Replace data");
        }

        return File.Exists(path)
                   ? MessageDialog.Confirm(this, "Replace file", $"{path} already exists and will be replaced.", "Replace file")
                   : Task.FromResult(true);
    }

    private async Task<IReadOnlySet<(string Schema, string Name)>?> SelectTablesAsync(string source)
    {
        this.lblMessage.Text = "Reading the tables...";
        var token = this.cancellation!.Token;
        var tables = await Task.Run(
                         () =>
                         {
                             using var database = new SqlServerDatabase(source);
                             return database.ReadDefinition(token).Tables;
                         },
                         token);

        return await new TableSelectionDialog(tables).ShowDialog<IReadOnlySet<(string Schema, string Name)>?>(this);
    }

    private Task<ConversionResult> ConvertAsync(
        string source,
        string path,
        bool isNew,
        IReadOnlySet<(string Schema, string Name)>? tables)
    {
        var token = this.cancellation!.Token;
        var options = new ConversionOptions(isNew ? ConversionMode.CreateTables : ConversionMode.ReplaceData)
        {
            TableFilter = tables == null ? null : (TableDefinition table) => tables.Contains((table.Schema, table.Name))
        };

        return Task.Run(
            () =>
            {
                using var from = new SqlServerDatabase(source);
                using var to = isNew ? SqliteDatabase.Create(path) : SqliteDatabase.Open(path);
                return DatabaseConverter.Convert(from, to, options, this.ShowProgress, token);
            },
            token);
    }

    private void ShowProgress(ConversionProgress progress)
    {
        Dispatcher.UIThread.Post(
            () =>
            {
                if (this.cancellation != null)
                {
                    this.lblMessage.Text = progress.Message;
                    this.pbrProgress.Value = progress.Percent;
                }
            });
    }

    private static string Describe(ConversionResult result)
    {
        var text = new StringBuilder($"{result.Rows:N0} rows in {result.Tables} tables were converted.");
        if (result.Warnings.Count > 0)
        {
            text.Append("\n\nNot everything could be converted exactly:");
            foreach (var warning in result.Warnings)
            {
                text.Append("\n- ").Append(warning);
            }
        }

        return text.ToString();
    }

    private void SetBusy(bool isBusy)
    {
        if (isBusy)
        {
            this.cancellation = new CancellationTokenSource();
        }
        else
        {
            this.cancellation?.Dispose();
            this.cancellation = null;
        }

        this.pnlInput.IsEnabled = !isBusy;
        this.btnStart.IsEnabled = !isBusy;
        this.btnCancel.IsVisible = isBusy;
        this.lblMessage.Text = string.Empty;
        this.pbrProgress.Value = 0;
    }

    private static string TextOf(TextBox box) => box.Text?.Trim() ?? string.Empty;
}
