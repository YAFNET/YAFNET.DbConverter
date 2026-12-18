// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.SqlServer;

using System.Data;

using Microsoft.Data.SqlClient;

using YAF.DbConverter.Schema;

/// <summary>
/// Reads a SQL Server database.
/// </summary>
public sealed class SqlServerDatabase : ISourceDatabase
{
    private readonly SqlConnection connection;

    public SqlServerDatabase(string connectionString)
    {
        try
        {
            this.connection = new SqlConnection(connectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException)
        {
            throw new ConversionException($"The connection string is not valid: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Reads the names of the databases of the server.
    /// </summary>
    public static IReadOnlyList<string> ReadDatabaseNames(string connectionString)
    {
        using var database = new SqlServerDatabase(
            new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString);
        return database.Query(
                "SELECT name FROM sys.databases WHERE database_id > 4 AND state = 0 AND HAS_DBACCESS(name) = 1 ORDER BY name",
                row => row.GetString(0),
                CancellationToken.None)
            .ToList();
    }

    public DatabaseDefinition ReadDefinition(CancellationToken cancellationToken) =>
        new SqlServerDefinitionReader(this, cancellationToken).Read();

    public IEnumerable<object?[]> ReadRows(
        TableDefinition table,
        IReadOnlyList<ColumnDefinition> columns,
        CancellationToken cancellationToken)
    {
        var expressions = columns.Select(GetExpression);
        var sql = $"SELECT {string.Join(", ", expressions)} FROM {Quote(table.Schema)}.{Quote(table.Name)}";
        var values = new object?[columns.Count];

        return this.Query(
            sql,
            reader =>
            {
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = ReadValue(reader, i, columns[i]);
                }

                return values;
            },
            cancellationToken);
    }

    public void Dispose()
    {
        this.connection.Dispose();
    }

    internal IEnumerable<T> Query<T>(string sql, Func<SqlDataReader, T> read, CancellationToken cancellationToken)
    {
        if (this.connection.State != ConnectionState.Open)
        {
            this.connection.Open();
        }

        using var command = new SqlCommand(sql, this.connection);
        command.CommandTimeout = 0;
        using var registration = cancellationToken.Register(command.Cancel);
        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            yield return read(reader);
        }
    }

    private static string Quote(string name) => $"[{name.Replace("]", "]]")}]";

    private static string GetExpression(ColumnDefinition column)
    {
        var name = Quote(column.Name);

        // The client can't read the types implemented in .NET, and gets the others as text.
        return column.NativeType switch
        {
            "geography" or "geometry" or "hierarchyid" => $"{name}.ToString()",
            _ when column.Type == ColumnType.String && !SqlServerTypes.IsText(column.NativeType) =>
                $"CONVERT(nvarchar(max), {name})",
            _ => name
        };
    }

    private static object? ReadValue(SqlDataReader reader, int index, ColumnDefinition column)
    {
        if (reader.IsDBNull(index))
        {
            return null;
        }

        if (column.NativeType is not ("decimal" or "numeric"))
        {
            return reader.GetValue(index);
        }

        var number = reader.GetSqlDecimal(index);
        try
        {
            return number.Value;
        }
        catch (OverflowException)
        {
            // SQL Server has up to 38 digits, .NET only 28.
            return number.ToString();
        }
    }
}
