// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.UI;

using System.Text;

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

using YAF.DbConverter.Schema;

public partial class MainWindow : Window
{
    private CancellationTokenSource? cancellation;

    private bool closeWhenFinished;

    public MainWindow()
    {
        this.InitializeComponent();
        this.inpDestination.Types = DatabaseType.Destinations;
        this.inpDestination.Type = DatabaseType.Sqlite;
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

    private void Input_Changed(object? sender, EventArgs e)
    {
        this.btnStart.IsEnabled = this.inpSource.IsComplete && this.inpDestination.IsComplete;

        var type = this.inpDestination.Type;
        this.pnlMode.IsVisible = !type.IsBackup;
        this.lblBackup.IsVisible = type.IsBackup;
        this.lblBackup.Text = type.Server == null
                                  ? "Run the script in an empty database. It creates all tables."
                                  : "The server creates the backup. It can be restored on the same or a newer version of SQL Server.";
    }

    private void Mode_Changed(object? sender, RoutedEventArgs e)
    {
        this.inpDestination.AllowsNewFile = this.rbtReplace.IsChecked != true;
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        this.cancellation?.Cancel();
    }

    private async void Start_Click(object? sender, RoutedEventArgs e)
    {
        var source = new Database(this.inpSource.Type, this.inpSource.Location, null);
        var destination = new Database(this.inpDestination.Type, this.inpDestination.Location, this.inpDestination.Server);
        var isNew = destination.Type.IsBackup || this.rbtCreate.IsChecked == true;

        var (title, text) = ("Conversion failed", string.Empty);
        this.SetBusy(true);
        try
        {
            if (await this.ConfirmAsync(destination, isNew))
            {
                var tables = isNew ? await this.SelectTablesAsync(source) : null;
                if (!isNew || tables != null)
                {
                    var result = await this.ConvertAsync(source, destination, isNew, tables);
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

    private Task<bool> ConfirmAsync(Database destination, bool isNew)
    {
        var name = destination.Type.GetDisplayName(destination.Location);
        if (!isNew)
        {
            return MessageDialog.Confirm(
                this,
                "Replace data",
                $"All rows in the tables of {name} will be replaced by the rows of the source.\n\nStop the forum first, and make a backup if you still need the data.",
                "Replace data");
        }

        return destination.Type.IsFile && File.Exists(destination.Location)
                   ? MessageDialog.Confirm(this, "Replace file", $"{name} already exists and will be replaced.", "Replace file")
                   : Task.FromResult(true);
    }

    private async Task<IReadOnlySet<(string Schema, string Name)>?> SelectTablesAsync(Database source)
    {
        this.lblMessage.Text = "Reading the tables...";
        var token = this.cancellation!.Token;
        var tables = await Task.Run(
                         () =>
                         {
                             using var database = source.Type.OpenSource(source.Location);
                             return database.ReadDefinition(token).Tables;
                         },
                         token);

        return await new TableSelectionDialog(tables).ShowDialog<IReadOnlySet<(string Schema, string Name)>?>(this);
    }

    private Task<ConversionResult> ConvertAsync(
        Database source,
        Database destination,
        bool isNew,
        IReadOnlySet<(string Schema, string Name)>? tables)
    {
        var token = this.cancellation!.Token;
        var mode = isNew ? ConversionMode.CreateTables : ConversionMode.ReplaceData;
        var options = new ConversionOptions(mode)
        {
            TableFilter = tables == null ? null : (TableDefinition table) => tables.Contains((table.Schema, table.Name))
        };

        return Task.Run(
            () =>
            {
                using var from = source.Type.OpenSource(source.Location);
                using var to = destination.Type.OpenDestination(destination.Location, mode, destination.Server);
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

    private sealed record Database(DatabaseType Type, string Location, string? Server);
}
