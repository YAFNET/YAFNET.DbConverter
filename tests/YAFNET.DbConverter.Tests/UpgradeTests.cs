// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Tests;

using System.IO.Compression;

using Xunit;

using YAF.DbConverter.UI;

/// <summary>
/// Moves real forums of old versions to a new one.
/// </summary>
[Collection("Backup files")]
public sealed class UpgradeTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("converter_upgrade_").FullName;

    private readonly List<string> warnings = [];

    private readonly TestDatabase result = new(Server.Sqlite);

    /// <summary>
    /// Extracts the SQLite database of YAF.NET 3.2.19.
    /// </summary>
    internal static void ExtractDatabase(string path)
    {
        using var source = File.OpenRead(GetSnapshot("3.2.19-Sqlite.db.gz"));
        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        using var target = File.Create(path);
        gzip.CopyTo(target);
    }

    public void Dispose()
    {
        this.result.Dispose();
        Directory.Delete(this.folder, true);
    }

    [Fact]
    public async Task Sqlite_database_is_upgraded_and_not_changed()
    {
        var path = Path.Combine(this.folder, "old.db");
        ExtractDatabase(path);
        var content = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);

        await this.MoveAsync(DatabaseType.Sqlite, path, null);

        this.AssertForum("UpgradeAdmin", "UpgradeUser", "A reply of the user before the upgrade.");
        Assert.Equal(content, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal([path], Directory.GetFiles(this.folder));
    }

    /// <summary>
    /// The server reads the files itself, so their folder on the server has to be set.
    /// </summary>
    [Theory]
    [InlineData("1.9.6.1", "Watcher1234!", "Watcher1234!", "attach test [ATTACH]1[/Attach]  [ATTACH]2[/Attach] ")]
    [InlineData("2.3.1.16", "UpgradeAdmin", "UpgradeUser", "A reply of the user before the upgrade.")]
    [InlineData("3.2.19", "UpgradeAdmin", "UpgradeUser", "A reply of the user before the upgrade.")]
    public async Task Sql_server_backup_is_upgraded(string version, string admin, string user, string message)
    {
        var files = GetVariable("MSSQL_TEST_SNAPSHOTS");
        var server = GetVariable("MSSQL_TEST_CONNECTION");

        await this.MoveAsync(DatabaseType.SqlServerBackup, $"{files}/{version}-SqlServer.bak", server);

        this.AssertForum(admin, user, message);
        Assert.Equal(version == "1.9.6.1", this.warnings.Exists(warning => warning.Contains("uploaded files")));
    }

    /// <summary>
    /// Databases that were created by SQL Server 2008 keep its compatibility level on newer servers.
    /// </summary>
    [Fact]
    public async Task Sql_server_backup_with_an_old_compatibility_level_is_upgraded()
    {
        var server = GetVariable("MSSQL_TEST_CONNECTION");
        var path = Path.Combine(this.folder, "old.db");
        ExtractDatabase(path);
        using var old = new TestDatabase(Server.SqlServer);
        using (var from = DatabaseType.Sqlite.OpenSource(path))
        using (var to = old.Type.OpenDestination(old.Location, ConversionMode.CreateTables))
        {
            DatabaseConverter.Convert(from, to, new ConversionOptions(ConversionMode.CreateTables), cancellationToken: TestContext.Current.CancellationToken);
        }

        var file = $"{old.Name}.bak";
        old.Execute($"ALTER DATABASE {old.Name} SET COMPATIBILITY_LEVEL = 100; BACKUP DATABASE {old.Name} TO DISK = '{file}'");
        var backupPath = old.Query($"SELECT TOP 1 physical_device_name FROM msdb.dbo.backupmediafamily WHERE physical_device_name LIKE '%{file}'");
        try
        {
            await this.MoveAsync(DatabaseType.SqlServerBackup, backupPath, server);

            this.AssertForum("UpgradeAdmin", "UpgradeUser", "A reply of the user before the upgrade.");
        }
        finally
        {
            old.Execute($"EXEC master.sys.xp_delete_files '{backupPath}'");
        }
    }

    /// <summary>
    /// The second script is from MariaDB.
    /// </summary>
    [Theory]
    [InlineData("PostgreSQL", "POSTGRESQL_TEST_CONNECTION")]
    [InlineData("MySql", "MARIADB_TEST_CONNECTION")]
    public async Task Script_is_upgraded(string name, string variable)
    {
        var type = name == "PostgreSQL" ? DatabaseType.PostgreSqlScript : DatabaseType.MySqlScript;

        await this.MoveAsync(type, GetSnapshot($"3.2.19-{name}.sql.gz"), GetVariable(variable));

        this.AssertForum("UpgradeAdmin", "UpgradeUser", "A reply of the user before the upgrade.");
    }

    private static string GetSnapshot(string name) => Path.Combine(AppContext.BaseDirectory, "Snapshots", name);

    private static string GetVariable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), $"{name} is not set");
        return value;
    }

    private void AssertForum(string admin, string user, string message)
    {
        Assert.Equal("1009", this.result.Query("SELECT Value FROM yaf_Registry WHERE Name = 'version'"));
        foreach (var name in new[] { admin, user })
        {
            // Every user can still log in, and is a member of a role.
            Assert.Equal(
                "1",
                this.result.Query(
                    $"""
                     SELECT count(DISTINCT u.UserID) FROM yaf_User u
                     INNER JOIN yaf_AspNetUsers a ON a.Id = u.ProviderUserKey
                     INNER JOIN yaf_AspNetUserRoles r ON r.UserId = a.Id
                     WHERE a.UserName = '{name}' AND coalesce(a.PasswordHash, '') <> ''
                     """));
        }

        Assert.Contains(message, this.result.Query("SELECT Message FROM yaf_Message"));
    }

    /// <summary>
    /// Does the same as the main window.
    /// </summary>
    private async Task MoveAsync(DatabaseType type, string location, string? server)
    {
        var token = TestContext.Current.CancellationToken;
        using var source = type.OpenSource(location, server, this.warnings);
        using var upgrader = new ForumUpgrader(type, location, this.warnings);
        Assert.True(upgrader.CanUpgrade(source, token));
        var upgraded = await upgrader.UpgradeAsync(source, token);
        await new ForumInstaller(this.result.Type, this.result.Location).InstallIfEmptyAsync(upgraded, token);

        using var destination = this.result.Type.OpenDestination(this.result.Location, ConversionMode.ReplaceData);
        DatabaseConverter.Convert(upgraded, destination, new ConversionOptions(ConversionMode.ReplaceData), cancellationToken: token);
    }
}
