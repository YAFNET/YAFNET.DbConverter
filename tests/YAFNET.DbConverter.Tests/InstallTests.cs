// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Tests;

using Xunit;

using YAF.DbConverter.Schema;
using YAF.DbConverter.UI;

public sealed class InstallTests : IDisposable
{
    /// <summary>A small database that looks like a forum, but has not all of its columns.</summary>
    internal const string ForumSql =
        """
        CREATE TABLE abc_Registry(RegistryID INTEGER PRIMARY KEY, Name TEXT NOT NULL, Value TEXT, BoardID INTEGER);
        CREATE TABLE abc_Board(BoardID INTEGER PRIMARY KEY, Name TEXT NOT NULL, Description TEXT);
        CREATE TABLE abc_Forum(ForumID INTEGER PRIMARY KEY);
        CREATE TABLE abc_Topic(TopicID INTEGER PRIMARY KEY);
        CREATE TABLE abc_Message(MessageID INTEGER PRIMARY KEY);
        CREATE TABLE abc_AccessMask(AccessMaskID INTEGER PRIMARY KEY);
        INSERT INTO abc_Registry VALUES (1, 'version', '1012', NULL);
        INSERT INTO abc_Board VALUES (5, 'Grüße', NULL)
        """;

    private const string CountTables = "SELECT count(*) FROM sqlite_master WHERE type = 'table'";

    private readonly TestDatabase source = new(Server.Sqlite);

    public InstallTests()
    {
        this.source.Execute(ForumSql);
    }

    public static TheoryData<Server> AllServers => [.. Enum.GetValues<Server>()];

    public void Dispose()
    {
        this.source.Dispose();
    }

    [Theory]
    [MemberData(nameof(AllServers))]
    public async Task Forum_is_created_in_an_empty_database(Server server)
    {
        using var destination = new TestDatabase(server);

        await this.InstallAsync(destination);

        Assert.Equal("version|1012", destination.Query("SELECT \"Name\", \"Value\" FROM \"abc_Registry\""));
        Assert.Equal("0", destination.Query("SELECT count(*) FROM \"abc_vaccess\""));

        // A source with all tables, so that every column of the new forum gets a value.
        using var full = new TestDatabase(Server.Sqlite);
        await this.InstallAsync(full);
        full.Execute("INSERT INTO abc_Board(BoardID, Name) VALUES (5, 'Grüße')");
        var result = full.ConvertTo(destination, ConversionMode.ReplaceData);

        // All tables and columns fit. Other warnings are about the precision of dates.
        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("does not exist"));
        Assert.Equal("5|Grüße", destination.Query("SELECT \"BoardID\", \"Name\" FROM \"abc_Board\""));
    }

    /// <summary>
    /// SQLite stores a bool as a number, so the converter has to know the names of these columns.
    /// </summary>
    [Fact]
    public async Task Booleans_of_a_new_forum_are_known()
    {
        using var server = new TestDatabase(Server.SqlServer);
        using var file = new TestDatabase(Server.Sqlite);
        await this.InstallAsync(server);
        await this.InstallAsync(file);

        var expected = ReadBooleans(server);

        Assert.NotEmpty(expected);
        Assert.Equal(expected, ReadBooleans(file));

        static List<string> ReadBooleans(TestDatabase forum)
        {
            using var database = forum.Type.OpenSource(forum.Location);
            var booleans = from table in database.ReadDefinition(TestContext.Current.CancellationToken).Tables
                           from column in table.Columns
                           where column.Type == ColumnType.Boolean
                           select $"{table.Name}.{column.Name}";
            return [.. booleans.Order(StringComparer.Ordinal)];
        }
    }

    [Fact]
    public async Task Nothing_is_created_if_the_versions_are_different()
    {
        this.source.Execute("UPDATE abc_Registry SET Value = '1000'");
        using var destination = new TestDatabase(Server.Sqlite);

        var error = await Assert.ThrowsAsync<ConversionException>(() => this.InstallAsync(destination));

        Assert.Contains("database version 1000", error.Message);
        Assert.Contains("1012", error.Message);
        AssertNoFiles(destination);
    }

    [Fact]
    public async Task Nothing_is_created_if_the_source_is_not_a_forum()
    {
        this.source.Execute("DROP TABLE abc_Topic");
        using var destination = new TestDatabase(Server.Sqlite);

        await this.InstallAsync(destination);

        AssertNoFiles(destination);
    }

    [Fact]
    public async Task Nothing_is_created_if_the_destination_has_tables()
    {
        using var destination = new TestDatabase(Server.Sqlite);
        destination.Execute("CREATE TABLE T(A integer)");

        await this.InstallAsync(destination);

        Assert.Equal("1", destination.Query(CountTables));
    }

    /// <summary>
    /// The program is stopped while it uses the database, so it can't delete the files of the journal itself.
    /// </summary>
    /// <param name="suffix">The end of the name of the file that has to exist before the installation is cancelled.</param>
    [Theory]
    [InlineData("")]
    [InlineData("-wal")]
    public async Task No_file_is_left_if_the_installation_is_cancelled(string suffix)
    {
        using var destination = new TestDatabase(Server.Sqlite);
        using var cancellation = new CancellationTokenSource();

        var installation = this.InstallAsync(destination, cancellation.Token);
        while (!installation.IsCompleted && !File.Exists($"{destination.Location}.installing{suffix}"))
        {
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => installation);

        AssertNoFiles(destination);
    }

    private static void AssertNoFiles(TestDatabase database)
    {
        Assert.Empty(Directory.GetFiles(Path.GetTempPath(), $"{database.Name}*"));
    }

    private async Task InstallAsync(TestDatabase destination, CancellationToken? token = null)
    {
        using var from = this.source.Type.OpenSource(this.source.Location);
        await new ForumInstaller(destination.Type, destination.Location).InstallIfEmptyAsync(
            from,
            token ?? TestContext.Current.CancellationToken);
    }
}
