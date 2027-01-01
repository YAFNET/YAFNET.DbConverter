// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Tests;

using Microsoft.Data.Sqlite;

using Xunit;

public class ReplaceDataTests
{
    [Fact]
    public void Rows_are_replaced_and_the_tables_are_kept()
    {
        using var server = new TestServer(
            "CREATE TABLE T(Id int IDENTITY PRIMARY KEY, Name nvarchar(50), Changed datetime, Flag bit)",
            "INSERT T VALUES ('a', '2024-01-02T03:04:05.67', 1), ('b', NULL, 0), ('c', NULL, 0)",
            "DELETE T WHERE Name = 'c'");
        server.Query(
            "CREATE TABLE t(ID INTEGER PRIMARY KEY AUTOINCREMENT, Extra TEXT NOT NULL DEFAULT 'x', Flag INTEGER NOT NULL, Changed VARCHAR(8000), name NVARCHAR(50));"
            + "CREATE TABLE Log(Text TEXT); CREATE TRIGGER Tr AFTER INSERT ON t BEGIN INSERT INTO Log VALUES (new.name); END;"
            + "INSERT INTO t(Flag, name) VALUES (1, 'old'), (1, 'old2'), (1, 'old3'), (1, 'old4'), (1, 'old5'); DELETE FROM Log");

        var result = server.ReplaceData(token: TestContext.Current.CancellationToken);

        Assert.Equal((1, 2L), (result.Tables, result.Rows));
        Assert.Contains("Log", Assert.Single(result.Warnings));
        Assert.Equal("1,a,2024-01-02 03:04:05.67,1,x", server.Query("SELECT ID || ',' || name || ',' || Changed || ',' || Flag || ',' || Extra FROM t"));
        Assert.Equal(0L, server.Query("SELECT count(*) FROM Log"));
        Assert.Equal(4L, server.Query("INSERT INTO t(Flag, name) VALUES (1, 'new'); SELECT max(ID) FROM t"));
        Assert.Equal("new", server.Query("SELECT group_concat(Text) FROM Log"));
    }

    [Fact]
    public void Nothing_is_changed_if_a_row_fails()
    {
        using var server = new TestServer(
            "CREATE TABLE A(Id int)",
            "CREATE TABLE B(Id int)",
            "INSERT A VALUES (1)",
            "INSERT B VALUES (NULL)");
        server.Query("CREATE TABLE A(Id INTEGER); CREATE TABLE B(Id INTEGER NOT NULL); INSERT INTO A VALUES (7)");

        var error = Assert.Throws<ConversionException>(() => server.ReplaceData(token: TestContext.Current.CancellationToken));

        Assert.Contains("table B", error.Message);
        Assert.Equal(7L, server.Query("SELECT Id FROM A"));
    }

    [Fact]
    public void Nothing_is_changed_if_the_conversion_is_cancelled()
    {
        using var server = new TestServer("CREATE TABLE A(Id int)", "INSERT A VALUES (1)");
        server.Query("CREATE TABLE A(Id INTEGER); INSERT INTO A VALUES (7)");
        using var cancellation = new CancellationTokenSource();

        Assert.ThrowsAny<OperationCanceledException>(
            () => server.ReplaceData(
                progress =>
                {
                    if (progress.Message.Contains("Converting"))
                    {
                        cancellation.Cancel();
                    }
                },
                cancellation.Token));
        Assert.Equal(7L, server.Query("SELECT Id FROM A"));
    }

    [Fact]
    public void Database_in_use_is_reported()
    {
        using var server = new TestServer("CREATE TABLE A(Id int)");
        server.Query("CREATE TABLE A(Id INTEGER)");
        using var other = new SqliteConnection($"Data Source={server.Path};Pooling=False");
        other.Open();
        using var transaction = other.BeginTransaction();

        var error = Assert.Throws<ConversionException>(() => server.ReplaceData(token: TestContext.Current.CancellationToken));

        Assert.Contains("in use", error.Message);
    }

    [Fact]
    public void Missing_tables_and_columns_are_reported()
    {
        using var server = new TestServer("CREATE TABLE A(Id int, Other int)", "CREATE TABLE B(Id int)");
        server.Query("CREATE TABLE A(Id INTEGER)");

        var warnings = server.ReplaceData(token: TestContext.Current.CancellationToken).Warnings;

        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, text => text.Contains("A.Other"));
        Assert.Contains(warnings, text => text.StartsWith("Table B"));
    }

    [Fact]
    public void Forum_dates_are_utc()
    {
        using var server = new TestServer([.. CreateForum("1012"), "INSERT yaf_Topic VALUES (1, '2024-01-02T03:04:05')"]);
        server.Query(string.Join(';', CreateForum("1012")));

        Assert.Empty(server.ReplaceData(token: TestContext.Current.CancellationToken).Warnings);
        Assert.Equal("2024-01-02 03:04:05Z", server.Query("SELECT Posted FROM yaf_Topic"));
    }

    [Fact]
    public void Forums_with_different_versions_are_rejected()
    {
        using var server = new TestServer(CreateForum("1008"));
        server.Query(string.Join(';', CreateForum("1012")));

        var error = Assert.Throws<ConversionException>(() => server.ReplaceData(token: TestContext.Current.CancellationToken));

        Assert.Contains("1008 and 1012", error.Message);
    }

    private static string[] CreateForum(string version) =>
    [
        "CREATE TABLE yaf_Registry(Name nvarchar(50), Value nvarchar(400))",
        "CREATE TABLE yaf_Board(Id int)",
        "CREATE TABLE yaf_Forum(Id int)",
        "CREATE TABLE yaf_Topic(Id int, Posted datetime)",
        "CREATE TABLE yaf_Message(Id int)",
        "CREATE TABLE yaf_AccessMask(Id int)",
        $"INSERT INTO yaf_Registry VALUES ('version', '{version}')"
    ];
}
