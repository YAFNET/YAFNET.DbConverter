// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Tests;

using System.Text;

using Microsoft.Data.SqlClient;

using Xunit;

/// <summary>
/// Writes backup files and restores the scripts.
/// </summary>
public sealed class BackupTests : IDisposable
{
    /// <summary>A query for all values of <see cref="CreateSource"/> on SQL Server.</summary>
    internal const string AllValues =
        """
        SELECT Id, CONVERT(int, Flag), Big, CONVERT(varchar(60), Huge), CONVERT(varchar(60), CONVERT(float, Number), 3), Text,
               CONVERT(varchar(max), Data, 2), CONVERT(varchar(60), CONVERT(datetime2(6), Created), 126), CONVERT(varchar(60), Token)
        FROM Items ORDER BY Id
        """;

    private const string Text = "line 1\r\nline 2\ttab \\n \\\\ 'quote' \"double\" ` \\N {0} @x $1 $converter$ ; -- /* :a % \x1a ä 漢 😀";

    private readonly string path = Path.Combine(Path.GetTempPath(), $"converter_{Guid.NewGuid():N}");

    public static TheoryData<Server> ScriptServers => [Server.PostgreSql, Server.MySql, Server.MariaDb];

    public void Dispose()
    {
        File.Delete(this.path);
    }

    [Theory]
    [MemberData(nameof(ScriptServers))]
    public void A_script_contains_the_whole_database(Server server)
    {
        using var source = CreateSource();
        using var restored = new TestDatabase(server);
        using var result = new TestDatabase(Server.SqlServer);

        Assert.Empty(this.Write(source, server).Warnings);
        this.Restore(restored);
        Assert.Empty(restored.ConvertTo(result, ConversionMode.CreateTables).Warnings);

        Assert.Equal(source.Query(AllValues), result.Query(AllValues));
        Assert.Equal("1", result.Query("SELECT count(*) FROM sys.foreign_keys"));
        Assert.Equal("1", result.Query("SELECT count(*) FROM sys.indexes WHERE is_unique = 1 AND is_primary_key = 0 AND object_id = OBJECT_ID('Items')"));

        // The numbers of the deleted rows are not used again, and the default values work.
        restored.Execute("INSERT INTO \"Items\" (\"Big\") VALUES (77)");
        Assert.Equal("6", restored.Query("SELECT \"Id\" FROM \"Items\" WHERE \"Big\" = 77"));
        Assert.Equal(@"it's \ ok", restored.Query("SELECT \"Text\" FROM \"Items\" WHERE \"Id\" = 6"));
        restored.Execute("INSERT INTO \"Empty\" (\"Name\") VALUES ('first')");
        Assert.Equal("1", restored.Query("SELECT \"Id\" FROM \"Empty\""));
    }

    [Theory]
    [MemberData(nameof(ScriptServers))]
    public void Missing_rows_of_foreign_keys_do_not_stop_a_script(Server server)
    {
        using var source = CreateSource();
        using var restored = new TestDatabase(server);
        source.Execute("ALTER TABLE Items NOCHECK CONSTRAINT ALL; UPDATE Items SET ParentId = 99 WHERE Id = 1; ALTER TABLE Items WITH NOCHECK CHECK CONSTRAINT ALL");

        this.Write(source, server);
        this.Restore(restored);

        Assert.Equal("99", restored.Query("SELECT \"ParentId\" FROM \"Items\" WHERE \"Id\" = 1"));
    }

    [Fact]
    public void A_failure_keeps_an_existing_script()
    {
        using var source = CreateSource();
        File.WriteAllText(this.path, "old");
        source.Execute("ALTER TABLE Items ADD Moment datetimeoffset");
        using var cancellation = new CancellationTokenSource();

        Assert.ThrowsAny<OperationCanceledException>(
            () => this.Write(source, Server.PostgreSql, _ => cancellation.Cancel(), cancellation));

        Assert.Equal("old", File.ReadAllText(this.path));
        Assert.False(File.Exists($"{this.path}.converting"));
    }

    [Fact]
    public void The_existing_rows_of_a_script_can_not_be_replaced()
    {
        using var source = CreateSource();
        using var from = source.Type.OpenSource(source.Location);
        using var to = DatabaseType.MySqlScript.OpenDestination(this.path, ConversionMode.ReplaceData);

        Assert.Throws<ConversionException>(() => DatabaseConverter.Convert(from, to, new ConversionOptions(ConversionMode.ReplaceData), cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(File.Exists(this.path));
    }

    [Fact]
    public void Sql_server_creates_a_backup_file()
    {
        using var source = CreateSource();

        Assert.Empty(this.Write(source, Server.SqlServer).Warnings);

        var start = new byte[8];
        using (var file = File.OpenRead(this.path))
        {
            file.ReadExactly(start);
        }

        // The second one is for compressed backups.
        var text = Encoding.ASCII.GetString(start);
        Assert.True(text.StartsWith("TAPE", StringComparison.Ordinal) || text == "MSSQLBAK", text);
        Assert.Equal("0", source.Query($"SELECT count(*) FROM sys.databases WHERE name = '{Path.GetFileName(this.path)}'"));
        Assert.Equal("0", source.Query($"SELECT count(*) FROM msdb.dbo.backupset WHERE database_name = '{Path.GetFileName(this.path)}'"));
    }

    [Fact]
    public void A_failure_leaves_nothing_on_the_sql_server()
    {
        using var source = CreateSource();
        using var cancellation = new CancellationTokenSource();

        Assert.ThrowsAny<OperationCanceledException>(
            () => this.Write(
                source,
                Server.SqlServer,
                progress =>
                {
                    if (progress.Message.Contains("Items"))
                    {
                        cancellation.Cancel();
                    }
                },
                cancellation));

        Assert.Equal("0", source.Query($"SELECT count(*) FROM sys.databases WHERE name = '{Path.GetFileName(this.path)}'"));
        Assert.False(File.Exists(this.path));
        Assert.False(File.Exists($"{this.path}.converting"));
    }

    [Fact]
    public void A_backup_without_permission_stays_on_the_server()
    {
        using var source = CreateSource();
        var login = $"converter_{Guid.NewGuid():N}";
        source.Execute($"CREATE LOGIN {login} WITH PASSWORD = 'Passw0rd!x'; ALTER SERVER ROLE dbcreator ADD MEMBER {login}");
        try
        {
            var server = new SqlConnectionStringBuilder(source.Location) { UserID = login, Password = "Passw0rd!x" };
            ConversionResult result;
            using (var from = source.Type.OpenSource(source.Location))
            using (var to = DatabaseType.SqlServerBackup.OpenDestination(this.path, ConversionMode.CreateTables, server.ConnectionString))
            {
                result = DatabaseConverter.Convert(from, to, new ConversionOptions(ConversionMode.CreateTables), cancellationToken: TestContext.Current.CancellationToken);
            }

            var warning = Assert.Single(result.Warnings);
            Assert.Contains("It is the file", warning);
            Assert.False(File.Exists(this.path));
            Assert.Equal("0", source.Query($"SELECT count(*) FROM sys.databases WHERE name = '{Path.GetFileName(this.path)}'"));

            var file = warning.Split("It is the file ")[1].Split(" on the server")[0];
            source.Execute($"EXEC master.sys.xp_delete_files '{file}'");
        }
        finally
        {
            source.Execute($"DROP LOGIN {login}");
        }
    }

    internal static TestDatabase CreateSource()
    {
        var database = new TestDatabase(Server.SqlServer);
        database.Execute(
            $"""
             CREATE TABLE Items (
                 Id int IDENTITY PRIMARY KEY, ParentId int CONSTRAINT FK_Parent REFERENCES Items (Id), Flag bit, Big bigint, Huge decimal(38,10),
                 Number float, Text nvarchar(200) DEFAULT N'it''s \ ok', Data varbinary(max), Created datetime2(6), Token uniqueidentifier);
             CREATE UNIQUE INDEX Big ON Items (Big) WHERE Big IS NOT NULL;
             CREATE TABLE Empty (Id int IDENTITY PRIMARY KEY, Name nvarchar(20));
             INSERT INTO Items VALUES
             (4, 1, -9223372036854775808, 1234567890123456789012345678.0123456789, 0.1, N'{Text.Replace("'", "''")}', 0x00FF5C270A,
              '2026-01-02 03:04:05.123456', '00112233-4455-6677-8899-AABBCCDDEEFF'),
             (NULL, 0, 9223372036854775807, -0.0000000001, -1.7976931348623157E+308, N'', 0x, '9999-12-31 23:59:59.999999', NULL),
             (NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL), (NULL, 1, 5, NULL, 1E-300, N'x', NULL, '0001-01-01', NULL),
             (NULL, NULL, NULL, NULL, NULL, N'deleted', NULL, NULL, NULL);
             DELETE FROM Items WHERE Id = 5;
             """);
        return database;
    }

    private ConversionResult Write(
        TestDatabase source,
        Server server,
        Action<ConversionProgress>? progress = null,
        CancellationTokenSource? cancellation = null)
    {
        var type = server switch
        {
            Server.SqlServer => DatabaseType.SqlServerBackup,
            Server.PostgreSql => DatabaseType.PostgreSqlScript,
            _ => DatabaseType.MySqlScript
        };
        using var from = source.Type.OpenSource(source.Location);
        using var to = type.OpenDestination(this.path, ConversionMode.CreateTables, source.Location);
        return DatabaseConverter.Convert(from, to, new ConversionOptions(ConversionMode.CreateTables), progress, cancellation?.Token ?? TestContext.Current.CancellationToken);
    }

    private void Restore(TestDatabase database)
    {
        database.ExecuteScript(File.ReadAllText(this.path));
    }
}
