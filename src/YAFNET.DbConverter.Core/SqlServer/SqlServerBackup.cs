// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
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

    private readonly SqlServerConnection server;

    private ICollection<string> warnings = [];

    private string name = string.Empty;

    private SqlServerDatabase? database;

    public SqlServerBackup(string connectionString, string path)
    {
        this.path = FilePaths.GetNewFile(path);
        this.temporaryPath = FilePaths.GetTemporaryFile(this.path);
        this.server = new SqlServerConnection(connectionString);
    }

    public string GetIdentity() => FilePaths.GetIdentity(this.path);

    public void Begin(bool isForum, ICollection<string> warnings)
    {
        this.warnings = warnings;
        this.server.Open();

        // The name is suggested when the backup is restored, so it is the one of the file if possible.
        var fileName = Path.GetFileNameWithoutExtension(this.path);
        fileName = fileName.Length is > 0 and <= 100 ? fileName : "yafnet";
        var isUsed = this.server.Query("SELECT DB_ID(@name)", fileName) != null;
        var newName = isUsed ? $"{fileName}_{Guid.NewGuid():N}" : fileName;
        try
        {
            this.server.Execute($"CREATE DATABASE {SqlServerConnection.Quote(newName)}");
        }
        catch (SqlException ex)
        {
            throw new ConversionException($"The temporary database can't be created on the SQL Server: {ex.Message}", ex);
        }

        this.name = newName;
        this.server.Execute($"ALTER DATABASE {SqlServerConnection.Quote(this.name)} SET RECOVERY SIMPLE");

        this.database = new SqlServerDatabase(this.server.GetConnectionString(this.name));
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
            this.server.DropDatabase(this.name, this.warnings);
        }

        this.server.Dispose();
        if (this.name.Length > 0)
        {
            File.Delete(this.temporaryPath);
        }
    }

    /// <summary>
    /// Creates the backup in the backup folder of the server, the only one where it surely can write.
    /// </summary>
    /// <returns>The path on the server.</returns>
    private string CreateBackup()
    {
        var sql = $"BACKUP DATABASE {SqlServerConnection.Quote(this.name)} TO DISK = @name WITH INIT, CHECKSUM";
        var fileName = $"yafnet_converter_{Guid.NewGuid():N}.bak";
        try
        {
            this.server.Execute($"{sql}, COMPRESSION", fileName);
        }
        catch (SqlException ex) when (ex.Errors.Cast<SqlError>().Any(error => error.Number == CompressionNotSupported))
        {
            this.server.Execute(sql, fileName);
        }

        return (string?)this.server.Query(
                   "SELECT physical_device_name FROM msdb.dbo.backupmediafamily WHERE physical_device_name LIKE '%' + @name",
                   fileName) ?? fileName;
    }

    private void Download(string serverFile)
    {
        // This statement allows no parameter for the file.
        using var command = this.server.CreateCommand(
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
            this.server.Execute(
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
}
