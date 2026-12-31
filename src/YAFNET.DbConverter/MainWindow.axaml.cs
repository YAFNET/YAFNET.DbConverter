// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.UI;

using System.Diagnostics;

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

using Serilog;

using YAF.DbConverter.Forum;
using YAF.DbConverter.Schema;

public partial class MainWindow : Window
{
    private CancellationTokenSource? cancellation;

    private bool closeWhenFinished;

    public MainWindow()
    {
        this.InitializeComponent();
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

        this.lblRestore.IsVisible = this.inpSource.Type.IsBackup;
        this.lblRestore.Text = this.inpSource.Type == DatabaseType.SqlServerBackup
                                   ? "The server restores the backup to a temporary database. It must be able to read the file."
                                   : "The script is run in a temporary database on the server.";

        var type = this.inpDestination.Type;
        this.pnlMode.IsVisible = !type.IsBackup;
        this.lblBackup.IsVisible = type.IsBackup;
        this.lblBackup.Text = type.DestinationServer == null
                                  ? "Run the script in an empty database. It creates all tables."
                                  : "The server creates the backup. It can be restored on the same or a newer version of SQL Server.";
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        this.cancellation?.Cancel();
    }

    private async void Start_Click(object? sender, RoutedEventArgs e)
    {
        var source = new Database(this.inpSource.Type, this.inpSource.Location, this.inpSource.Server);
        var destination = new Database(this.inpDestination.Type, this.inpDestination.Location, this.inpDestination.Server);
        var isNew = destination.Type.IsBackup || this.rbtCreate.IsChecked == true;

        var installer = new ForumInstaller(destination.Type, destination.Location);
        var warnings = new List<string>();
        var (title, text) = ("Conversion failed", string.Empty);
        this.SetBusy(true);
        Log.Information(
            "Conversion from {Source} to {Destination} requested, {Mode}",
            source.Type.Name,
            destination.Type.Name,
            isNew ? nameof(ConversionMode.CreateTables) : nameof(ConversionMode.ReplaceData));
        try
        {
            if (await this.ConfirmAsync(destination, isNew) && await this.ConvertAsync(source, destination, isNew ? null : installer, warnings) is { } result)
            {
                (title, text) = ("Conversion finished", $"{result.Rows:N0} rows in {result.Tables} tables were converted.");
                warnings.AddRange(result.Warnings);
            }
        }
        catch (OperationCanceledException ex)
        {
            Log.Information(ex, "Conversion cancelled");
            (title, text) = ("Conversion cancelled", $"The conversion was cancelled. {installer.DestinationState}");
        }
        catch (Exception ex)
        {
            LogFile.WriteFailure(ex);

            // On Linux only the inner exception tells that the server certificate was rejected.
            var cause = ex.GetBaseException().Message;
            text = ex.Message.Contains(cause) ? ex.Message : $"{ex.Message}\n\n{cause}";
            text += $"\n\n{installer.DestinationState}";
            text += $"\n\nDetails are in the log files in {LogFile.Folder}. They can contain data of the database, so check them before you share them.";
        }

        if (warnings.Count > 0)
        {
            foreach (var warning in warnings)
            {
                Log.Warning("{Warning:l}", warning);
            }

            text += $"\n\nNot everything could be converted exactly:{string.Concat(warnings.Select(item => $"\n- {item}"))}";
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
                $"All rows in the tables of {name} will be replaced by the rows of the source. If there are no tables yet, a new forum is created first.\n\nStop the forum first, and make a backup if you still need the data.",
                "Replace data");
        }

        return destination.Type.IsFile && File.Exists(destination.Location)
                   ? MessageDialog.Confirm(this, "Replace file", $"{name} already exists and will be replaced.", "Replace file")
                   : Task.FromResult(true);
    }

    /// <summary>
    /// Converts the tables, null if the user selects none.
    /// </summary>
    /// <param name="installer">Creates missing tables of a forum, null to create new tables like those of the source.</param>
    private async Task<ConversionResult?> ConvertAsync(
        Database source,
        Database destination,
        ForumInstaller? installer,
        List<string> warnings)
    {
        var token = this.cancellation!.Token;

        // A backup is only restored once, for the selection and the conversion.
        var original = await Task.Run(() => source.Type.OpenSource(source.Location, source.Server, warnings), token);
        var upgrader = new ForumUpgrader(source.Type, source.Location, warnings);
        try
        {
            this.lblMessage.Text = source.Type.IsBackup ? "Restoring the backup file..." : "Reading the tables...";
            await Task.Run(() => original.ReadDefinition(token), token);
            var from = original;
            if (await this.NeedsUpgradeAsync(upgrader, original, installer, token))
            {
                this.lblMessage.Text = "Upgrading a copy of the forum...";
                from = await upgrader.UpgradeAsync(original, token);
            }

            this.lblMessage.Text = "Reading the tables...";
            IReadOnlySet<(string Schema, string Name)>? selection = null;
            if (installer != null)
            {
                await installer.InstallIfEmptyAsync(from, token);
            }
            else
            {
                var tables = await Task.Run(() => from.ReadDefinition(token).Tables, token);
                selection = await new TableSelectionDialog(tables).ShowDialog<IReadOnlySet<(string Schema, string Name)>?>(this);
                if (selection == null)
                {
                    return null;
                }
            }

            return await Task.Run(() => this.Convert(from, destination, selection, token), token);
        }
        finally
        {
            // Deleting a restored backup takes a moment.
            await Task.Run(
                () =>
                {
                    // Also deletes the restored backup if the copy can't be deleted.
                    using (original)
                    {
                        upgrader.Dispose();
                    }
                },
                CancellationToken.None);
        }
    }

    private async Task<bool> NeedsUpgradeAsync(
        ForumUpgrader upgrader,
        ISourceDatabase source,
        ForumInstaller? installer,
        CancellationToken token)
    {
        if (!await Task.Run(() => upgrader.CanUpgrade(source, token), token))
        {
            return false;
        }

        // New tables can have any version.
        return installer == null
                   ? await MessageDialog.Confirm(
                         this,
                         "Old forum",
                         $"The source is a forum of an old version. The converter can upgrade a copy of it to YAF.NET {ForumVersion.Name} first. The source is not changed.",
                         "Upgrade",
                         "Keep the old version")
                   : await Task.Run(() => installer.NeedsNewVersion(token), token);
    }

    private ConversionResult Convert(
        ISourceDatabase source,
        Database destination,
        IReadOnlySet<(string Schema, string Name)>? tables,
        CancellationToken token)
    {
        var mode = tables == null ? ConversionMode.ReplaceData : ConversionMode.CreateTables;
        var options = new ConversionOptions(mode)
        {
            TableFilter = tables == null ? null : (TableDefinition table) => tables.Contains((table.Schema, table.Name))
        };

        using var to = destination.Type.OpenDestination(destination.Location, mode, destination.Server);
        var watch = Stopwatch.StartNew();
        var result = DatabaseConverter.Convert(source, to, options, this.ShowProgress, token);
        Log.Information(
            "Conversion finished, {Rows} rows in {Tables} tables in {Seconds:F1} seconds",
            result.Rows,
            result.Tables,
            watch.Elapsed.TotalSeconds);
        return result;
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
