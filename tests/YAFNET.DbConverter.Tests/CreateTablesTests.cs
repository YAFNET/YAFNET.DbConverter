// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Tests;

using Xunit;

public class CreateTablesTests
{
    [Theory]
    [InlineData("bit", "1", "integer", "1")]
    [InlineData("tinyint", "255", "integer", "255")]
    [InlineData("bigint", "9223372036854775807", "integer", "9223372036854775807")]
    [InlineData("decimal(18,4)", "1234.5", "real", "1234.5")]
    [InlineData("decimal(38,0)", "9007199254740993", "integer", "9007199254740993")]
    [InlineData("money", "-5.55", "real", "-5.55")]
    [InlineData("real", "0.1", "real", "0.1")]
    [InlineData("float", "1e300", "real", "1.0e+300")]
    [InlineData("nvarchar(20)", "N'Grüße 🎉 ''x'''", "text", "Grüße 🎉 'x'")]
    [InlineData("nvarchar(20)", "'007'", "text", "007")]
    [InlineData("nvarchar(max)", "N''", "text", "")]
    [InlineData("xml", "'<a>1</a>'", "text", "<a>1</a>")]
    [InlineData("datetime", "'2024-02-29T13:14:15.123'", "text", "2024-02-29 13:14:15.123")]
    [InlineData("datetime2", "'2024-02-29T13:14:15.1234567'", "text", "2024-02-29 13:14:15.1234567")]
    [InlineData("datetime", "'2024-02-29'", "text", "2024-02-29 00:00:00")]
    [InlineData("date", "'2024-02-29'", "text", "2024-02-29")]
    [InlineData("time", "'13:14:15.5'", "text", "13:14:15.5")]
    [InlineData("datetimeoffset", "'2024-02-29T13:14:15+02:00'", "text", "2024-02-29 13:14:15+02:00")]
    [InlineData("varbinary(max)", "0x00FF", "blob", "00FF")]
    [InlineData("uniqueidentifier", "'00112233-4455-6677-8899-AABBCCDDEEFF'", "blob", "33221100554477668899AABBCCDDEEFF")]
    [InlineData("sql_variant", "N'5'", "text", "5")]
    [InlineData("sql_variant", "5", "integer", "5")]
    [InlineData("hierarchyid", "'/1/2/'", "text", "/1/2/")]
    [InlineData("geography", "'POINT (1.5 2)'", "text", "POINT (1.5 2)")]
    [InlineData("sysname", "'x'", "text", "x")]
    public void Values_are_kept(string type, string value, string storage, string expected)
    {
        using var server = new TestServer($"CREATE TABLE T(V {type}, N {type} NULL)", $"INSERT T(V) VALUES ({value})");

        var result = server.CreateTables();

        Assert.Empty(result.Warnings);
        Assert.Equal(1, result.Rows);
        Assert.Equal(storage, server.Query("SELECT typeof(V) FROM T"));
        Assert.Equal(expected, server.Query("SELECT CASE typeof(V) WHEN 'blob' THEN hex(V) ELSE CAST(V AS TEXT) END FROM T"));
        Assert.Null(server.Query("SELECT N FROM T"));
    }

    [Fact]
    public void Numbers_with_too_many_digits_are_reported()
    {
        using var server = new TestServer(
            "CREATE TABLE T(A decimal(38,10), B decimal(38,0))",
            "INSERT T VALUES (1234567890123456789.0123456789, 99999999999999999999999999999999999999)");

        var result = server.CreateTables();

        Assert.Equal(2, result.Warnings.Count);
        Assert.Equal(1e38, server.Query("SELECT B FROM T"));
    }

    [Theory]
    [InlineData("int", "5", "5")]
    [InlineData("int", "-5", "-5")]
    [InlineData("bit", "'1'", "1")]
    [InlineData("nvarchar(20)", "N'it''s (ok)'", "it's (ok)")]
    [InlineData("nvarchar(20)", "5", "5")]
    [InlineData("datetime", "'20240229'", "2024-02-29 00:00:00")]
    public void Default_values_are_kept(string type, string value, string expected)
    {
        using var server = new TestServer($"CREATE TABLE T(Id int, V {type} NOT NULL DEFAULT {value})");

        Assert.Empty(server.CreateTables().Warnings);
        Assert.Equal(expected, server.Query("INSERT INTO T(Id) VALUES (1); SELECT CAST(V AS TEXT) FROM T"));
    }

    [Fact]
    public void Calculated_default_values_are_kept()
    {
        using var server = new TestServer(
            "CREATE TABLE T(Id int, L datetime DEFAULT getdate(), U datetime DEFAULT getutcdate(), G uniqueidentifier DEFAULT newid())");

        Assert.Empty(server.CreateTables().Warnings);
        Assert.Equal(
            1L,
            server.Query(
                "INSERT INTO T(Id) VALUES (1); SELECT abs(julianday('now') - julianday(U)) < 0.001 AND abs(julianday('now', 'localtime') - julianday(L)) < 0.001 AND length(G) = 16 FROM T"));
    }

    [Fact]
    public void Unknown_default_values_are_reported()
    {
        using var server = new TestServer("CREATE TABLE T(Id int, V datetime DEFAULT dateadd(day, 1, getdate()))");

        Assert.Contains("T.V", Assert.Single(server.CreateTables().Warnings));
    }

    [Fact]
    public void Keys_and_indexes_are_kept()
    {
        using var server = new TestServer(
            "CREATE TABLE P(A int, B int, PRIMARY KEY (B, A))",
            "CREATE TABLE C(Id int IDENTITY PRIMARY KEY, A int, B int, U nvarchar(10), F int, FOREIGN KEY (B, A) REFERENCES P(B, A) ON DELETE CASCADE)",
            "CREATE UNIQUE INDEX I ON C(U DESC) INCLUDE (F) WHERE U IS NOT NULL",
            "CREATE UNIQUE INDEX J ON C(F) WHERE F > 5",
            "INSERT P VALUES (1, 2)",
            "INSERT C VALUES (1, 2, 'a', 1), (NULL, NULL, NULL, 2)",
            "DELETE C WHERE Id = 2");

        var result = server.CreateTables();

        Assert.Contains("J of C", Assert.Single(result.Warnings));
        Assert.Equal("B,A", server.Query("SELECT group_concat(name) FROM (SELECT name FROM pragma_table_info('P') WHERE pk > 0 ORDER BY pk)"));
        Assert.Equal(3L, server.Query("INSERT INTO C(U) VALUES (NULL); INSERT INTO C(U) VALUES (NULL); SELECT min(Id) FROM C WHERE Id > 1"));
        Assert.ThrowsAny<Exception>(() => server.Query("INSERT INTO C(U) VALUES ('A')"));
        Assert.ThrowsAny<Exception>(() => server.Query("INSERT INTO C(A, B) VALUES (7, 7)"));
        Assert.Equal(0L, server.Query("DELETE FROM P; SELECT count(*) FROM C WHERE A = 1"));
    }

    [Fact]
    public void Unusual_names_are_kept()
    {
        using var server = new TestServer(
            "CREATE SCHEMA [my-app]",
            "CREATE TABLE [my-app].[Order \"x\".]]](Id int IDENTITY PRIMARY KEY, [a]]b] int, [select] int)",
            "CREATE INDEX [i.1] ON [my-app].[Order \"x\".]]]([a]]b])",
            "CREATE TABLE Customer(Id int PRIMARY KEY)",
            "CREATE TABLE [my-app].Customer(Id int REFERENCES Customer(Id))",
            "INSERT [my-app].[Order \"x\".]]] VALUES (1, 2)",
            "INSERT Customer VALUES (1), (2)",
            "INSERT [my-app].Customer VALUES (2)");

        var result = server.CreateTables();

        Assert.Empty(result.Warnings);
        Assert.Equal((3, 4L), (result.Tables, result.Rows));
        Assert.Equal(3L, server.Query("SELECT \"a]b\" + \"select\" FROM \"Order \"\"x\"\".]\""));
        Assert.Equal(2L, server.Query("SELECT c.Id FROM \"my-app_Customer\" c JOIN Customer USING (Id)"));
    }

    [Fact]
    public void Other_objects_are_reported()
    {
        using var server = new TestServer("CREATE TABLE T(A int, B AS A + 1, CHECK (A > 0))", "CREATE VIEW V AS SELECT A FROM T", "INSERT T VALUES (1)");

        var warnings = server.CreateTables().Warnings;

        Assert.Equal(3, warnings.Count);
        Assert.Contains("View V was not converted", warnings);
        Assert.Equal(2L, server.Query("SELECT B FROM T"));
    }

    [Fact]
    public void Only_selected_tables_are_converted()
    {
        using var server = new TestServer("CREATE TABLE A(Id int PRIMARY KEY)", "CREATE TABLE B(Id int REFERENCES A(Id))");

        var result = server.CreateTables(
            new ConversionOptions(ConversionMode.CreateTables) { TableFilter = table => table.Name == "B" });

        Assert.Equal(1, result.Tables);
        Assert.Contains("left out", Assert.Single(result.Warnings));
        Assert.Equal("B", server.Query("SELECT group_concat(name) FROM sqlite_master"));
    }

    [Fact]
    public void Existing_file_is_kept_if_the_conversion_fails()
    {
        using var server = new TestServer("CREATE TABLE T(Id int)");
        server.Query("CREATE TABLE Old(Id int)");

        var options = new ConversionOptions(ConversionMode.CreateTables)
        {
            TableFilter = _ => throw new InvalidOperationException()
        };

        Assert.Throws<InvalidOperationException>(() => server.CreateTables(options));
        Assert.Equal("Old", server.Query("SELECT name FROM sqlite_master"));
        Assert.False(File.Exists($"{server.Path}.converting"));

        server.CreateTables();
        Assert.Equal("T", server.Query("SELECT name FROM sqlite_master"));
    }
}
