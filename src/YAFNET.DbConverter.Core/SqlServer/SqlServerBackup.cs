// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.SqlServer;

using System.Data;

using Microsoft.Data.SqlClient;

using YAF.DbConverter.Schema;

/// <summary>
/// Writes a backup file. Only SQL Server itself can create it, so the rows are written to a temporary database first.
/// </summary>
internal sealed class SqlServerBackup : IDestinationDatabase
{
    private const int CompressionNotSupported = 1844;

    private readonly string path;

    private readonly string temporaryPath;

    private readonly SqlConnectionStringBuilder settings;

    private readonly SqlConnection server;

    private ICollection<string> warnings = [];

    private string name = string.Empty;

    private SqlServerDatabase? database;

    public SqlServerBackup(string connectionString, string path)
    {
        this.path = FilePaths.GetNewFile(path);
        this.temporaryPath = FilePaths.GetTemporaryFile(this.path);
        this.settings = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master", Pooling = false };
        this.server = new SqlConnection(this.settings.ConnectionString);
    }

    public string GetIdentity() => FilePaths.GetIdentity(this.path);

    public void Begin(bool isForum, ICollection<string> warnings)
    {
        this.warnings = warnings;
        this.server.Open();

        // The name is suggested when the backup is restored, so it is the one of the file if possible.
        var fileName = Path.GetFileNameWithoutExtension(this.path);
        fileName = fileName.Length is > 0 and <= 100 ? fileName : "yafnet";
        var isUsed = this.Query("SELECT DB_ID(@name)", fileName) != null;
        var newName = isUsed ? $"{fileName}_{Guid.NewGuid():N}" : fileName;
        try
        {
            this.Execute($"CREATE DATABASE {Quote(newName)}");
        }
        catch (SqlException ex)
        {
            throw new ConversionException($"The temporary database can't be created on the SQL Server: {ex.Message}", ex);
        }

        this.name = newName;
        this.Execute($"ALTER DATABASE {Quote(this.name)} SET RECOVERY SIMPLE");

        this.database = new SqlServerDatabase(
            new SqlConnectionStringBuilder(this.settings.ConnectionString) { InitialCatalog = this.name }.ConnectionString);
        this.database.Begin(isForum, warnings);
    }

    public IReadOnlyList<TableDefinition> CreateTables(
        IReadOnlyList<TableDefinition> tables,
        IReadOnlyList<ViewDefinition> views) => this.database!.CreateTables(tables, views);

    public long WriteRows(
        TableDefinition table,
        IReadOnlyList<ColumnPair> columns,
        IEnumerable<object?[]> rows,
        long? lastIdentity) => this.database!.WriteRows(table, columns, rows, lastIdentity);

    public void Commit()
    {
        this.database!.Commit();
        this.database.Dispose();

        var serverFile = this.CreateBackup();
        try
        {
            this.Download(serverFile);
        }
        catch (SqlException ex)
        {
            // This needs a special permission, and is limited to 2 GB.
            this.warnings.Add(
                $"The backup was created, but can't be copied from the SQL Server to {this.path}. It is the file {serverFile} on the server. ({ex.Message})");
            return;
        }
        catch (IOException)
        {
            this.DeleteServerFile(serverFile);
            throw;
        }

        this.DeleteServerFile(serverFile);
        File.Move(this.temporaryPath, this.path, true);
    }

    public void Dispose()
    {
        this.database?.Dispose();
        if (this.name.Length > 0)
        {
            this.DropDatabase();
        }

        this.server.Dispose();
        if (this.name.Length > 0)
        {
            File.Delete(this.temporaryPath);
        }
    }

    private static string Quote(string name) => $"[{name.Replace("]", "]]")}]";

    /// <summary>
    /// Creates the backup in the backup folder of the server, the only one where it surely can write.
    /// </summary>
    /// <returns>The path on the server.</returns>
    private string CreateBackup()
    {
        var sql = $"BACKUP DATABASE {Quote(this.name)} TO DISK = @name WITH INIT, CHECKSUM";
        var fileName = $"yafnet_converter_{Guid.NewGuid():N}.bak";
        try
        {
            this.Execute($"{sql}, COMPRESSION", fileName);
        }
        catch (SqlException ex) when (ex.Errors.Cast<SqlError>().Any(error => error.Number == CompressionNotSupported))
        {
            this.Execute(sql, fileName);
        }

        return (string?)this.Query(
                   "SELECT physical_device_name FROM msdb.dbo.backupmediafamily WHERE physical_device_name LIKE '%' + @name",
                   fileName) ?? fileName;
    }

    private void Download(string serverFile)
    {
        // This statement allows no parameter for the file.
        using var command = this.CreateCommand(
            $"SELECT BulkColumn FROM OPENROWSET(BULK N'{serverFile.Replace("'", "''")}', SINGLE_BLOB) AS backup_file");
        using var reader = command.ExecuteReader(CommandBehavior.SequentialAccess);
        reader.Read();
        using var content = reader.GetStream(0);
        using var file = File.Create(this.temporaryPath);
        content.CopyTo(file);
    }

    private void DeleteServerFile(string serverFile)
    {
        try
        {
            // The second one is for versions before 2019.
            this.Execute(
                """
                IF OBJECT_ID('master.sys.xp_delete_files') IS NOT NULL EXEC master.sys.xp_delete_files @name
                ELSE EXEC master.sys.xp_delete_file 0, @name
                """,
                serverFile);
        }
        catch (SqlException ex)
        {
            this.warnings.Add($"The temporary file {serverFile} on the SQL Server can't be deleted. ({ex.Message})");
        }
    }

    private void DropDatabase()
    {
        try
        {
            // A cancelled conversion can still be active for a moment.
            this.Execute(
                $"""
                 ALTER DATABASE {Quote(this.name)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                 DROP DATABASE {Quote(this.name)};
                 """);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            this.warnings.Add($"The temporary database {this.name} on the SQL Server can't be deleted. ({ex.Message})");
            return;
        }

        try
        {
            this.Execute("EXEC msdb.dbo.sp_delete_database_backuphistory @name", this.name);
        }
        catch (SqlException)
        {
            // This needs a special permission. The entry does no harm.
        }
    }

    private void Execute(string sql, string? parameter = null)
    {
        using var command = this.CreateCommand(sql, parameter);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Reads the first value, null if there is none.
    /// </summary>
    private object? Query(string sql, string parameter)
    {
        using var command = this.CreateCommand(sql, parameter);
        return command.ExecuteScalar() is { } value and not DBNull ? value : null;
    }

    private SqlCommand CreateCommand(string sql, string? parameter = null)
    {
        var command = this.server.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 0;
        if (parameter != null)
        {
            command.Parameters.AddWithValue("@name", parameter);
        }

        return command;
    }
}
