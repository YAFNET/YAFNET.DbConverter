// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.SqlServer;

using Microsoft.Data.SqlClient;

using YAF.DbConverter.Sql;

/// <summary>
/// Reads a backup file of SQL Server. The server itself opens the file.
/// </summary>
internal sealed class RestoredSqlServerBackup(string connectionString, string path, ICollection<string> warnings)
    : RestoredBackup(path, warnings)
{
    private const int FileNotOpened = 3201;

    private const int FullBackup = 1;

    private readonly SqlServerConnection server = new(connectionString);

    private bool isCreated;

    public override string ConnectionString => this.server.GetConnectionString(this.DatabaseName);

    protected override SqlDatabase Restore(CancellationToken cancellationToken)
    {
        this.server.Open();
        try
        {
            var position = this.FindBackup();

            // The original folders may not exist on this server, or contain the original database.
            var folder = (string?)this.server.Query("SELECT CONVERT(nvarchar(4000), SERVERPROPERTY('InstanceDefaultDataPath'))")
                         ?? (string)this.server.Query(
                             "SELECT LEFT(physical_name, LEN(physical_name) - LEN('master.mdf')) FROM sys.master_files WHERE database_id = 1 AND file_id = 1")!;
            var files = this.server.Query(
                $"RESTORE FILELISTONLY FROM DISK = @name WITH FILE = {position}",
                this.FilePath,
                row => (Name: (string)row["LogicalName"], IsLog: (string)row["Type"] == "L"));
            var moves = files.Select(
                (file, i) => $", MOVE {Quote(file.Name)} TO {Quote($"{folder}{this.DatabaseName}_{i}.{(file.IsLog ? "ldf" : "mdf")}")}");

            this.isCreated = true;
            this.server.Execute(
                $"RESTORE DATABASE {SqlServerConnection.Quote(this.DatabaseName)} FROM DISK = @name WITH FILE = {position}{string.Concat(moves)}",
                this.FilePath,
                cancellationToken);
        }
        catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ConversionException(this.GetMessage(ex), ex);
        }

        // The backup contains its users, and the one who restores it is not added.
        if (this.server.Query("SELECT HAS_DBACCESS(@name)", this.DatabaseName) is not 1)
        {
            throw new ConversionException(
                "The backup was restored, but the user of the SQL Server has no access to its content. Use a user with the server role sysadmin.");
        }

        return new SqlServerDatabase(this.ConnectionString);
    }

    protected override void DropDatabase()
    {
        if (this.isCreated)
        {
            this.server.DropDatabase(this.DatabaseName, this.Warnings);
        }

        this.server.Dispose();
    }

    private static string Quote(string text) => $"N'{text.Replace("'", "''")}'";

    /// <summary>
    /// Finds the newest full backup, as a file can contain many.
    /// </summary>
    private int FindBackup()
    {
        var backups = this.server.Query(
            "RESTORE HEADERONLY FROM DISK = @name",
            this.FilePath,
            row => (
                Position: Convert.ToInt32(row["Position"]),
                Type: Convert.ToInt32(row["BackupType"]),
                Database: row["DatabaseName"] as string,
                Date: row["BackupFinishDate"] as DateTime?));
        var last = backups.LastOrDefault(backup => backup.Type == FullBackup);
        if (last.Position == 0)
        {
            throw new ConversionException($"{this.FilePath} does not contain a full backup of a database.");
        }

        if (backups.DistinctBy(backup => backup.Database).Count() > 1)
        {
            this.Warnings.Add($"The backup file contains several databases. Only the last one, {last.Database}, was used");
        }

        if (backups.Exists(backup => backup.Position > last.Position && backup.Database == last.Database))
        {
            this.Warnings.Add(
                $"The backup file also contains newer differential or log backups, which were not used. The data is from the full backup of {last.Date:g}");
        }

        return last.Position;
    }

    private string GetMessage(SqlException error)
    {
        if (!error.Errors.Cast<SqlError>().Any(item => item.Number == FileNotOpened))
        {
            return $"The backup can't be restored on the SQL Server: {error.Message}";
        }

        var folder = this.server.Query("SELECT CONVERT(nvarchar(4000), SERVERPROPERTY('InstanceDefaultBackupPath'))");
        return $"The SQL Server can't open {this.FilePath}. Copy the file to a folder on the computer of the SQL Server that it can read{(folder == null ? string.Empty : $", such as {folder}")}, and enter the path it has there.\n\n{error.Message}";
    }
}
