// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Tests;

using System.Diagnostics;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;

using Microsoft.Data.Sqlite;

using Serilog;

using Xunit;

using YAF.DbConverter.UI;

/// <summary>
/// Uses the windows without a screen, and reads the log file they write.
/// </summary>
public sealed class LogTests(LogTests.Session session) : IClassFixture<LogTests.Session>, IDisposable
{
    // An unquoted semicolon, so the databases take the rest of the password for an unknown setting.
    private const string InvalidConnection = "Server=127.0.0.1;User Id=u;Password=ab;S3cret=x";

    private readonly string folder = Directory.CreateTempSubdirectory("converter_log_").FullName;

    private string Source => Path.Combine(this.folder, "source.db");

    private string Destination => Path.Combine(this.folder, "destination.db");

    public void Dispose()
    {
        Directory.Delete(this.folder, true);
    }

    [Fact]
    public async Task Conversion_is_logged()
    {
        Execute(this.Source, "CREATE TABLE T(A integer); INSERT INTO T VALUES (1), (2)");

        var log = await this.RunAsync(
            async () =>
            {
                var window = this.Start(DatabaseType.Sqlite, this.Source, true);
                Click((await WaitForAsync<TableSelectionDialog>(window)).btnOk);
                await CloseMessageAsync(window, "Conversion finished");
            });

        Assert.Contains("[INF] Conversion from SQLite to SQLite requested, CreateTables", log);
        Assert.Matches(@"\[INF\] Conversion finished, 2 rows in 1 tables in \d+\.\d seconds", log);
        Assert.DoesNotContain("[ERR]", log);
    }

    [Fact]
    public async Task Warnings_are_logged()
    {
        Execute(this.Source, "CREATE TABLE T(A integer); CREATE TABLE U(A integer)");
        Execute(this.Destination, "CREATE TABLE T(A integer)");

        var log = await this.RunAsync(
            async () =>
            {
                var window = this.Start(DatabaseType.Sqlite, this.Source, false);
                Click((await WaitForAsync<MessageDialog>(window)).btnOk);
                await CloseMessageAsync(window, "Conversion finished");
            });

        Assert.Contains("requested, ReplaceData", log);
        Assert.Contains("[WRN] Table U does not exist in the destination and was not converted", log);
    }

    [Fact]
    public async Task New_forum_is_created_and_filled()
    {
        var small = Path.Combine(this.folder, "small.db");
        Execute(small, InstallTests.ForumSql);
        using (var forum = DatabaseType.Sqlite.OpenSource(small))
        {
            await new ForumInstaller(DatabaseType.Sqlite, this.Source).InstallIfEmptyAsync(
                forum,
                TestContext.Current.CancellationToken);
        }

        Execute(this.Source, "INSERT INTO abc_Board(BoardID, Name) VALUES (5, 'Forum')");

        var log = await this.RunAsync(
            async () =>
            {
                var window = this.Start(DatabaseType.Sqlite, this.Source, false);
                Click((await WaitForAsync<MessageDialog>(window)).btnOk);
                await CloseMessageAsync(window, "Conversion finished");
            });

        Assert.Contains("[INF] A new forum with the database version 1009 was created", log);
        using var destination = DatabaseType.Sqlite.OpenSource(this.Destination);
        Assert.Equal(
            1,
            destination.ReadDefinition(TestContext.Current.CancellationToken).Tables.Single(table => table.Name == "abc_Board").RowCount);
    }

    [Fact]
    public async Task Old_forum_is_upgraded_if_the_destination_is_empty()
    {
        UpgradeTests.ExtractDatabase(this.Source);

        var log = await this.RunAsync(
            async () =>
            {
                var window = this.Start(DatabaseType.Sqlite, this.Source, false);
                Click((await WaitForAsync<MessageDialog>(window)).btnOk);
                await CloseMessageAsync(window, "Conversion finished");
            });

        Assert.Contains("A copy of the source was upgraded from the database version 96 to 1009", log);
        Assert.Equal("1009", this.ReadDestinationVersion());
    }

    [Theory]
    [InlineData(true, "1009")]
    [InlineData(false, "96")]
    public async Task User_decides_about_the_upgrade_for_new_tables(bool isUpgraded, string version)
    {
        UpgradeTests.ExtractDatabase(this.Source);

        await this.RunAsync(
            async () =>
            {
                var window = this.Start(DatabaseType.Sqlite, this.Source, true);
                var question = await WaitForAsync<MessageDialog>(window, "Old forum");
                Click(isUpgraded ? question.btnOk : question.btnCancel);
                Click((await WaitForAsync<TableSelectionDialog>(window)).btnOk);
                await CloseMessageAsync(window, "Conversion finished");
            });

        Assert.Equal(version, this.ReadDestinationVersion());
    }

    [Fact]
    public async Task User_is_told_about_the_new_forum_if_the_conversion_fails()
    {
        Execute(this.Source, InstallTests.ForumSql);

        var text = string.Empty;
        await this.RunAsync(
            async () =>
            {
                var window = this.Start(DatabaseType.Sqlite, this.Source, false);
                Click((await WaitForAsync<MessageDialog>(window)).btnOk);
                text = await CloseMessageAsync(window, "Conversion failed");
            });

        Assert.Contains("The destination contains a new, empty forum now.", text);
        Assert.DoesNotContain("not changed", text);
    }

    [Fact]
    public async Task Failed_conversion_is_logged_with_its_stack_trace()
    {
        var text = string.Empty;
        var log = await this.RunAsync(
            async () =>
            {
                var window = this.Start(DatabaseType.Sqlite, this.Source, true);
                text = await CloseMessageAsync(window, "Conversion failed");
            });

        Assert.Contains("[ERR] Conversion failed", log);
        Assert.Contains($"ConversionException: The SQLite database {this.Source} does not exist.", log);
        Assert.Contains("   at YAF.DbConverter.", log);
        Assert.Contains(LogFile.Folder, text);
    }

    [Fact]
    public async Task Cancelled_conversion_is_logged()
    {
        Execute(this.Source, "CREATE TABLE T(A integer)");

        var log = await this.RunAsync(
            async () =>
            {
                var window = this.Start(DatabaseType.Sqlite, this.Source, true);
                var selection = await WaitForAsync<TableSelectionDialog>(window);
                Click(window.btnCancel);
                Click(selection.btnOk);
                await CloseMessageAsync(window, "Conversion cancelled");
            });

        Assert.Contains("[INF] Conversion cancelled", log);
        Assert.DoesNotContain("[ERR]", log);
    }

    [Theory]
    [InlineData(Server.SqlServer)]
    [InlineData(Server.PostgreSql)]
    [InlineData(Server.MySql)]
    public async Task Password_in_an_invalid_connection_string_is_not_logged(Server server)
    {
        var text = string.Empty;
        var log = await this.RunAsync(
            async () =>
            {
                var window = this.Start(TestDatabase.GetDatabaseType(server), InvalidConnection, true);
                text = await CloseMessageAsync(window, "Conversion failed");
            });

        // Only the user sees the whole message.
        Assert.Contains("s3cret", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[ERR] Conversion failed, a connection string is not valid", log);
        Assert.DoesNotContain("s3cret", log, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Failed_connection_is_logged_without_the_password()
    {
        var log = await this.RunAsync(
            async () =>
            {
                // Nothing listens on this port.
                var dialog = new ConnectionDialog(
                    DatabaseType.PostgreSql,
                    "Server=127.0.0.1;Port=1;User Id=u;Password=S3cret");
                dialog.Show();
                Click(dialog.btnConnect);
                await CloseMessageAsync(dialog, "Not connected");
                dialog.Close();
            });

        Assert.Contains("[ERR] The connection to PostgreSQL failed", log);
        Assert.Contains("NpgsqlException", log);
        Assert.DoesNotContain("s3cret", log, StringComparison.OrdinalIgnoreCase);
    }

    private static void Execute(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task<T> WaitForAsync<T>(Window owner, string? title = null)
        where T : Window
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (owner.OwnedWindows.OfType<T>().FirstOrDefault() is { } dialog)
            {
                // Another message, such as an error, would never be followed by the expected one.
                Assert.True(title == null || dialog.Title == title, $"{dialog.Title}: {(dialog as MessageDialog)?.lblText.Text}");
                return dialog;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException($"{typeof(T).Name} was not shown.");
    }

    private static async Task<string> CloseMessageAsync(Window owner, string title)
    {
        var dialog = await WaitForAsync<MessageDialog>(owner, title);
        var text = dialog.lblText.Text ?? string.Empty;
        Click(dialog.btnOk);
        return text;
    }

    private string? ReadDestinationVersion()
    {
        var token = TestContext.Current.CancellationToken;
        using var destination = DatabaseType.Sqlite.OpenSource(this.Destination);
        return YafForum.Find(destination.ReadDefinition(token))?.ReadVersion(destination, token);
    }

    private MainWindow Start(DatabaseType type, string location, bool isNew)
    {
        var window = new MainWindow();
        window.inpSource.Type = type;
        window.inpSource.txtLocation.Text = location;
        window.inpDestination.txtLocation.Text = this.Destination;
        window.rbtCreate.IsChecked = isNew;
        window.rbtReplace.IsChecked = !isNew;
        window.Show();
        Click(window.btnStart);
        return window;
    }

    /// <summary>
    /// Runs the test in the thread of the user interface, and returns the text of the log file.
    /// </summary>
    private async Task<string> RunAsync(Func<Task> test)
    {
        var logs = Path.Combine(this.folder, "logs");
        Log.Logger = LogFile.CreateLogger(logs);
        try
        {
            await session.Headless.Dispatch(
                async () =>
                {
                    await test();
                    return true;
                },
                TestContext.Current.CancellationToken);
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }

        return await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(logs)), TestContext.Current.CancellationToken);
    }

    public sealed class Session : IDisposable
    {
        public HeadlessUnitTestSession Headless { get; } = HeadlessUnitTestSession.StartNew(typeof(App));

        public void Dispose()
        {
            this.Headless.Dispose();
        }
    }
}
