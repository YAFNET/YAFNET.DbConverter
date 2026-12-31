// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.SqlServer;

using System.Data.Common;

using Microsoft.Data.SqlClient;

/// <summary>
/// The connection to a SQL Server, to manage temporary databases.
/// </summary>
internal sealed class SqlServerConnection : IDisposable
{
    private readonly SqlConnectionStringBuilder settings;

    private readonly SqlConnection connection;

    public SqlServerConnection(string connectionString)
    {
        this.settings = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master", Pooling = false };
        this.connection = new SqlConnection(this.settings.ConnectionString);
    }

    public static string Quote(string name) => $"[{name.Replace("]", "]]")}]";

    public void Open() => this.connection.Open();

    public string GetConnectionString(string database) =>
        new SqlConnectionStringBuilder(this.settings.ConnectionString) { InitialCatalog = database }.ConnectionString;

    public void Execute(string sql, string? parameter = null, CancellationToken cancellationToken = default)
    {
        using var command = this.CreateCommand(sql, parameter);
        using var registration = cancellationToken.Register(command.Cancel);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Reads the first value, null if there is none.
    /// </summary>
    public object? Query(string sql, string? parameter = null)
    {
        using var command = this.CreateCommand(sql, parameter);
        return command.ExecuteScalar() is { } value and not DBNull ? value : null;
    }

    public List<T> Query<T>(string sql, string parameter, Func<DbDataReader, T> read)
    {
        using var command = this.CreateCommand(sql, parameter);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    /// <summary>
    /// Creates a command with the optional parameter @name.
    /// </summary>
    public SqlCommand CreateCommand(string sql, string? parameter = null)
    {
        var command = this.connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 0;
        if (parameter != null)
        {
            command.Parameters.AddWithValue("@name", parameter);
        }

        return command;
    }

    /// <summary>
    /// Deletes a temporary database, and adds a warning if this is not possible.
    /// </summary>
    public void DropDatabase(string name, ICollection<string> warnings)
    {
        try
        {
            // A cancelled conversion can still be active for a moment. A cancelled restore leaves a database
            // that is not online, or none at all.
            this.Execute(
                $"""
                 IF DATABASEPROPERTYEX(@name, 'Status') = 'ONLINE'
                     ALTER DATABASE {Quote(name)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                 IF DB_ID(@name) IS NOT NULL
                     DROP DATABASE {Quote(name)};
                 """,
                name);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            warnings.Add($"The temporary database {name} on the SQL Server can't be deleted. ({ex.Message})");
            return;
        }

        try
        {
            this.Execute("EXEC msdb.dbo.sp_delete_database_backuphistory @name", name);
        }
        catch (SqlException)
        {
            // This needs a special permission. The entry does no harm.
        }
    }

    public void Dispose()
    {
        this.connection.Dispose();
    }
}
