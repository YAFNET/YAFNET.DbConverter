// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sqlite;

using System.Data.Common;

using Microsoft.Data.Sqlite;

using YAF.DbConverter.Schema;
using YAF.DbConverter.Sql;

/// <summary>
/// Reads and writes a SQLite database.
/// </summary>
public sealed class SqliteDatabase : SqlDatabase
{
    private const int DatabaseIsBusy = 5;

    private readonly string path;

    /// <summary>
    /// A new database is written to this file first, so that a failure does not destroy an existing one.
    /// </summary>
    private readonly string? temporaryPath;

    private readonly List<string> triggers = [];

    private SqliteDatabase(string path, string? temporaryPath, SqliteOpenMode mode)
        : base(
            new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = temporaryPath ?? path, Mode = mode, Pooling = false, DefaultTimeout = 5
                }.ConnectionString))
    {
        this.path = path;
        this.temporaryPath = temporaryPath;
    }

    private protected override SqlDialect Dialect { get; } = new SqliteDialect();

    /// <summary>
    /// Opens an existing database.
    /// </summary>
    public static SqliteDatabase Open(string path) =>
        File.Exists(path)
            ? new SqliteDatabase(Path.GetFullPath(path), null, SqliteOpenMode.ReadWrite)
            : throw new ConversionException($"The SQLite database {path} does not exist.");

    /// <summary>
    /// Creates a database. An existing file is replaced when the conversion has succeeded.
    /// </summary>
    public static SqliteDatabase Create(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!Directory.Exists(Path.GetDirectoryName(fullPath)))
        {
            throw new ConversionException($"The folder of {path} does not exist.");
        }

        var temporaryPath = $"{fullPath}.converting";
        File.Delete(temporaryPath);
        return new SqliteDatabase(fullPath, temporaryPath, SqliteOpenMode.ReadWriteCreate);
    }

    public override string GetIdentity() => OperatingSystem.IsWindows() ? this.path.ToUpperInvariant() : this.path;

    public override DatabaseDefinition ReadDefinition(CancellationToken cancellationToken) =>
        new SqliteDefinitionReader(this, cancellationToken).Read();

    public override void Begin(bool datesAreUtc, ICollection<string> warnings)
    {
        try
        {
            base.Begin(datesAreUtc, warnings);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == DatabaseIsBusy)
        {
            throw new ConversionException(
                $"The SQLite database {this.path} is in use. Stop the forum or the program that uses it.",
                ex);
        }
    }

    /// <summary>
    /// Deletes the rows. The triggers are removed until the end, as they already ran in the source.
    /// </summary>
    public override void ClearTables(IReadOnlyList<TableDefinition> tables)
    {
        var found = this.Query(
                "SELECT name, sql, tbl_name FROM sqlite_master WHERE type = 'trigger'",
                row => (Name: row.GetString(0), Sql: row.GetString(1), Table: row.GetString(2)))
            .Where(trigger => tables.Any(table => table.Name.Equals(trigger.Table, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        foreach (var (name, sql, _) in found)
        {
            this.triggers.Add(sql);
            this.Execute($"DROP TRIGGER {this.Dialect.Quote(name)}");
        }

        foreach (var table in tables)
        {
            this.Execute($"DELETE FROM {this.QuoteTable(table)}");
        }
    }

    public override void Commit()
    {
        this.CreateIndexesAndForeignKeys();
        foreach (var trigger in this.triggers)
        {
            this.Execute(trigger);
        }

        this.CheckForeignKeys();
        base.Commit();

        if (this.temporaryPath == null)
        {
            return;
        }

        this.Connection.Dispose();

        // A remaining journal of the replaced database would damage the new one.
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            File.Delete(this.path + suffix);
        }

        File.Move(this.temporaryPath, this.path, true);
    }

    public override void Dispose()
    {
        base.Dispose();

        if (this.temporaryPath != null)
        {
            File.Delete(this.temporaryPath);
            File.Delete($"{this.temporaryPath}-journal");
        }
    }

    private protected override void OnOpened()
    {
        // The rows are not written in the order of the foreign keys, they are checked at the end.
        this.Execute("PRAGMA foreign_keys = OFF");
    }

    private protected override object? ReadValue(DbDataReader reader, int index, ColumnDefinition column)
    {
        var value = reader.GetValue(index);

        // A text column can contain bytes. The type of the destination decides if they are allowed.
        return value is byte[] && column.Type != ColumnType.Guid ? value : Values.Convert(value, column.Type);
    }

    private protected override object? ConvertValue(object? value, ColumnPair columns, ref bool isRounded) =>
        SqliteValues.Convert(value, columns.Source.Type, this.DatesAreUtc, ref isRounded);

    private protected override void AddRounded(TableDefinition table, ColumnPair columns)
    {
        this.Warnings.Add($"Some numbers of {table.Name}.{columns.Destination.Name} have too many digits for SQLite and were rounded");
    }

    private protected override void WriteRows(
        TableDefinition table,
        IReadOnlyList<ColumnDefinition> columns,
        IEnumerable<object?[]> rows)
    {
        var parameters = Enumerable.Range(0, columns.Count).Select(i => $"$p{i}").ToList();
        using var command = ((SqliteConnection)this.Connection).CreateCommand();
        command.Transaction = (SqliteTransaction?)this.Transaction;
        command.CommandText =
            $"INSERT INTO {this.QuoteTable(table)} ({this.Dialect.QuoteList(columns.Select(column => column.Name))}) VALUES ({string.Join(", ", parameters)})";
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new SqliteParameter { ParameterName = parameter });
        }

        long count = 0;
        foreach (var row in rows)
        {
            count++;
            for (var i = 0; i < row.Length; i++)
            {
                command.Parameters[i].Value = row[i];
            }

            try
            {
                command.ExecuteNonQuery();
            }
            catch (SqliteException ex)
            {
                throw new ConversionException($"Row {count} of table {table.Name} can't be written: {ex.Message}", ex);
            }
        }
    }

    private protected override void SetLastIdentity(TableDefinition table, ColumnDefinition column, long lastIdentity)
    {
        var name = QuoteText(table.Name);
        if (this.QueryValue<long>(
                $"SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = {name} AND sql LIKE '%AUTOINCREMENT%'") == 0)
        {
            return;
        }

        this.Execute($"DELETE FROM sqlite_sequence WHERE name = {name}");
        this.Execute(
            $"INSERT INTO sqlite_sequence (name, seq) SELECT {name}, max(coalesce(max({this.Dialect.Quote(column.Name)}), 0), {lastIdentity}) FROM {this.QuoteTable(table)}");
    }

    /// <summary>
    /// A new database is always empty.
    /// </summary>
    private protected override void CheckNewTables(IReadOnlyList<TableDefinition> tables)
    {
    }

    private void CheckForeignKeys()
    {
        var violations = this.Query("PRAGMA foreign_key_check", row => (Table: row.GetString(0), Parent: row.GetString(2)))
            .CountBy(violation => violation);
        foreach (var ((table, parent), count) in violations)
        {
            this.Warnings.Add($"{count} rows of {table} refer to rows of {parent} that do not exist");
        }
    }
}
