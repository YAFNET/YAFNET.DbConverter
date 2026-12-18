// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sqlite;

using System.Data;

using Microsoft.Data.Sqlite;

using YAF.DbConverter.Schema;

/// <summary>
/// Reads and writes a SQLite database.
/// </summary>
public sealed class SqliteDatabase : IDestinationDatabase
{
    private const int DatabaseIsBusy = 5;

    private readonly SqliteConnection connection;

    private readonly string path;

    /// <summary>
    /// A new database is written to this file first, so that a failure does not destroy an existing one.
    /// </summary>
    private readonly string? temporaryPath;

    private readonly List<string> triggers = [];

    private SqliteTransaction? transaction;

    private bool datesAreUtc;

    private ICollection<string> warnings = [];

    private SqliteDatabase(string path, bool isNew)
    {
        this.path = Path.GetFullPath(path);
        this.temporaryPath = isNew ? $"{this.path}.converting" : null;

        if (this.temporaryPath != null)
        {
            File.Delete(this.temporaryPath);
        }

        this.connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = this.temporaryPath ?? this.path,
                Mode = isNew ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = 5
            }.ConnectionString);

        try
        {
            this.connection.Open();

            // The rows are not written in the order of the foreign keys, they are checked at the end.
            this.Execute("PRAGMA foreign_keys = OFF");
        }
        catch
        {
            this.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens an existing database.
    /// </summary>
    public static SqliteDatabase Open(string path) =>
        File.Exists(path)
            ? new SqliteDatabase(path, false)
            : throw new ConversionException($"The SQLite database {path} does not exist.");

    /// <summary>
    /// Creates a database. An existing file is replaced when the conversion has succeeded.
    /// </summary>
    public static SqliteDatabase Create(string path) =>
        Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(path)))
            ? new SqliteDatabase(path, true)
            : throw new ConversionException($"The folder of {path} does not exist.");

    public DatabaseDefinition ReadDefinition(CancellationToken cancellationToken)
    {
        var tables = this.Query(
            "SELECT name, sql FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name",
            row => (Name: row.GetString(0), Sql: row.GetString(1))).ToList();

        return new DatabaseDefinition(tables.Select(table => this.ReadTable(table.Name, table.Sql)).ToList());
    }

    public IEnumerable<object?[]> ReadRows(
        TableDefinition table,
        IReadOnlyList<ColumnDefinition> columns,
        CancellationToken cancellationToken)
    {
        var values = new object?[columns.Count];

        return this.Query(
            $"SELECT {SqliteNames.QuoteList(columns.Select(column => column.Name))} FROM {SqliteNames.Quote(table.Name)}",
            row =>
            {
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = row.IsDBNull(i) ? null : row.GetValue(i);
                }

                return values;
            });
    }

    public void Begin(bool datesAreUtc, ICollection<string> warnings)
    {
        this.datesAreUtc = datesAreUtc;
        this.warnings = warnings;
        try
        {
            this.transaction = this.connection.BeginTransaction(IsolationLevel.Serializable);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == DatabaseIsBusy)
        {
            throw new ConversionException(
                $"The SQLite database {this.path} is in use. Stop the forum or the program that uses it.",
                ex);
        }
    }

    public IReadOnlyList<TableDefinition> CreateTables(IReadOnlyList<TableDefinition> tables)
    {
        var builder = new SqliteTableBuilder(tables, this.datesAreUtc, this.warnings);
        foreach (var sql in builder.Statements)
        {
            this.Execute(sql);
        }

        return builder.Tables;
    }

    public void ClearTables(IReadOnlyList<TableDefinition> tables)
    {
        this.RemoveTriggers(tables);

        foreach (var table in tables)
        {
            this.Execute($"DELETE FROM {SqliteNames.Quote(table.Name)}");
        }
    }

    public long WriteRows(
        TableDefinition table,
        IReadOnlyList<ColumnPair> columns,
        IEnumerable<object?[]> rows,
        long? lastIdentity)
    {
        var parameters = Enumerable.Range(0, columns.Count).Select(i => $"$p{i}").ToList();
        using var command = this.CreateCommand(
            $"INSERT INTO {SqliteNames.Quote(table.Name)} ({SqliteNames.QuoteList(columns.Select(pair => pair.Destination.Name))}) VALUES ({string.Join(", ", parameters)})");
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new SqliteParameter { ParameterName = parameter });
        }

        var rounded = new bool[columns.Count];
        long count = 0;
        foreach (var row in rows)
        {
            for (var i = 0; i < columns.Count; i++)
            {
                command.Parameters[i].Value = SqliteValues.Convert(
                    row[i],
                    columns[i].Source.Type,
                    this.datesAreUtc,
                    ref rounded[i]);
            }

            try
            {
                command.ExecuteNonQuery();
            }
            catch (SqliteException ex)
            {
                throw new ConversionException($"Row {count + 1} of table {table.Name} can't be written: {ex.Message}", ex);
            }

            count++;
        }

        for (var i = 0; i < columns.Count; i++)
        {
            if (rounded[i])
            {
                this.warnings.Add($"Some numbers of {table.Name}.{columns[i].Destination.Name} have too many digits for SQLite and were rounded");
            }
        }

        if (table.Columns.Any(column => column.IsIdentity))
        {
            this.SetLastIdentity(table, lastIdentity);
        }

        return count;
    }

    public void Commit()
    {
        foreach (var trigger in this.triggers)
        {
            this.Execute(trigger);
        }

        this.CheckForeignKeys();
        this.transaction!.Commit();

        if (this.temporaryPath == null)
        {
            return;
        }

        this.connection.Dispose();

        // A remaining journal of the replaced database would damage the new one.
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            File.Delete(this.path + suffix);
        }

        File.Move(this.temporaryPath, this.path, true);
    }

    public void Dispose()
    {
        this.transaction?.Dispose();
        this.connection.Dispose();

        if (this.temporaryPath != null)
        {
            File.Delete(this.temporaryPath);
            File.Delete($"{this.temporaryPath}-journal");
        }
    }

    private static string QuoteText(string text) => $"'{text.Replace("'", "''")}'";

    private TableDefinition ReadTable(string name, string sql)
    {
        var hasAutoIncrement = sql.Contains("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase);
        var columns = this.Query(
            $"SELECT name, type, \"notnull\", dflt_value, pk, hidden FROM pragma_table_xinfo({QuoteText(name)}) ORDER BY cid",
            row => (Definition: new ColumnDefinition(row.GetString(0), SqliteTypes.GetColumnType(row.GetString(1)))
                                {
                                    NativeType = row.GetString(1),
                                    IsNullable = row.GetInt32(2) == 0,
                                    Default = row.IsDBNull(3) ? null : new DefaultValue.Unsupported(row.GetString(3)),
                                    IsIdentity = row.GetInt32(4) > 0 && hasAutoIncrement,
                                    IsComputed = row.GetInt32(5) > 1
                                }, KeyPosition: row.GetInt32(4))).ToList();

        return new TableDefinition(string.Empty, name, columns.Select(column => column.Definition).ToList())
        {
            PrimaryKey = columns.Where(column => column.KeyPosition > 0).OrderBy(column => column.KeyPosition)
                .Select(column => column.Definition.Name).ToList(),
            RowCount = this.Query($"SELECT count(*) FROM {SqliteNames.Quote(name)}", row => row.GetInt64(0)).Single()
        };
    }

    /// <summary>
    /// Removes the triggers until the end, as the rows already contain what they did in the source.
    /// </summary>
    private void RemoveTriggers(IReadOnlyList<TableDefinition> tables)
    {
        var found = this.Query(
                "SELECT name, sql, tbl_name FROM sqlite_master WHERE type = 'trigger'",
                row => (Name: row.GetString(0), Sql: row.GetString(1), Table: row.GetString(2)))
            .Where(trigger => tables.Any(table => table.Name.Equals(trigger.Table, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        foreach (var (name, sql, _) in found)
        {
            this.triggers.Add(sql);
            this.Execute($"DROP TRIGGER {SqliteNames.Quote(name)}");
        }
    }

    /// <summary>
    /// Continues the numbering where the source stopped, so that the numbers of deleted rows are not used again.
    /// </summary>
    private void SetLastIdentity(TableDefinition table, long? lastIdentity)
    {
        var key = SqliteNames.Quote(table.Columns.First(column => column.IsIdentity).Name);
        this.Execute($"DELETE FROM sqlite_sequence WHERE name = {QuoteText(table.Name)}");
        this.Execute(
            $"INSERT INTO sqlite_sequence (name, seq) SELECT {QuoteText(table.Name)}, max(coalesce(max({key}), 0), {lastIdentity ?? 0}) FROM {SqliteNames.Quote(table.Name)}");
    }

    private void CheckForeignKeys()
    {
        var violations = this.Query("PRAGMA foreign_key_check", row => (Table: row.GetString(0), Parent: row.GetString(2)))
            .CountBy(violation => violation);
        foreach (var ((table, parent), count) in violations)
        {
            this.warnings.Add($"{count} rows of {table} refer to rows of {parent} that do not exist");
        }
    }

    private SqliteCommand CreateCommand(string sql)
    {
        var command = this.connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = this.transaction;
        return command;
    }

    private void Execute(string sql)
    {
        using var command = this.CreateCommand(sql);
        command.ExecuteNonQuery();
    }

    private IEnumerable<T> Query<T>(string sql, Func<SqliteDataReader, T> read)
    {
        using var command = this.CreateCommand(sql);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            yield return read(reader);
        }
    }
}
