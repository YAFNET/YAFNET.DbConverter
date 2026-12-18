// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sql;

using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;

using YAF.DbConverter.Schema;

/// <summary>
/// The common part of all databases: running statements, and converting and checking the rows to write.
/// </summary>
public abstract class SqlDatabase : IDestinationDatabase
{
    private readonly List<string> roundedDates = [];

    private TableBuilder? builder;

    private protected SqlDatabase(DbConnection connection)
    {
        this.Connection = connection;
    }

    private protected DbConnection Connection { get; }

    private protected DbTransaction? Transaction { get; private set; }

    private protected ICollection<string> Warnings { get; private set; } = [];

    private protected bool DatesAreUtc { get; private set; }

    private protected abstract SqlDialect Dialect { get; }

    public abstract string GetIdentity();

    public abstract DatabaseDefinition ReadDefinition(CancellationToken cancellationToken);

    public virtual IEnumerable<object?[]> ReadRows(
        TableDefinition table,
        IReadOnlyList<ColumnDefinition> columns,
        CancellationToken cancellationToken)
    {
        var values = new object?[columns.Count];

        return this.Query(
            $"SELECT {string.Join(", ", columns.Select(this.GetReadExpression))} FROM {this.QuoteTable(table)}",
            reader =>
            {
                for (var i = 0; i < values.Length; i++)
                {
                    try
                    {
                        values[i] = reader.IsDBNull(i) ? null : this.ReadValue(reader, i, columns[i]);
                    }
                    catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException)
                    {
                        throw new ConversionException(
                            $"A value of {table.DisplayName}.{columns[i].Name} can't be read: {ex.Message}",
                            ex);
                    }
                }

                return values;
            },
            cancellationToken);
    }

    public virtual void Begin(bool datesAreUtc, ICollection<string> warnings)
    {
        this.DatesAreUtc = datesAreUtc;
        this.Warnings = warnings;
        this.Open();
        this.Transaction = this.Connection.BeginTransaction();
    }

    public IReadOnlyList<TableDefinition> CreateTables(IReadOnlyList<TableDefinition> tables)
    {
        this.builder = new TableBuilder(this.Dialect, tables, this.DatesAreUtc, this.Warnings);
        this.CheckNewTables(this.builder.Tables);

        for (var i = 0; i < tables.Count; i++)
        {
            this.Execute(this.builder.CreateStatements[i]);
            this.OnTableCreated(this.builder.Tables[i]);
        }

        return this.builder.Tables;
    }

    public abstract void ClearTables(IReadOnlyList<TableDefinition> tables);

    public long WriteRows(
        TableDefinition table,
        IReadOnlyList<ColumnPair> columns,
        IEnumerable<object?[]> rows,
        long? lastIdentity)
    {
        long count = 0;
        var rounded = new bool[columns.Count];

        this.WriteRows(table, columns.Select(pair => pair.Destination).ToList(), ConvertRows());

        for (var i = 0; i < columns.Count; i++)
        {
            if (rounded[i])
            {
                this.AddRounded(table, columns[i]);
            }
        }

        if (table.Columns.FirstOrDefault(column => column.IsIdentity) is { } identity)
        {
            this.SetLastIdentity(table, identity, lastIdentity ?? 0);
        }

        return count;

        IEnumerable<object?[]> ConvertRows()
        {
            foreach (var row in rows)
            {
                count++;
                for (var i = 0; i < columns.Count; i++)
                {
                    try
                    {
                        row[i] = this.ConvertValue(row[i], columns[i], ref rounded[i]);
                    }
                    catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException
                                                   or ArgumentException or SqlTypeException)
                    {
                        throw new ConversionException(
                            $"Row {count} of table {table.Name} can't be written, column {columns[i].Destination.Name}: {ex.Message}",
                            ex);
                    }
                }

                yield return row;
            }
        }
    }

    public virtual void Commit()
    {
        if (this.roundedDates.Count > 0)
        {
            this.Warnings.Add(
                $"The destination stores fewer fractions of a second. Dates were rounded in {this.roundedDates.Count} columns, such as {this.roundedDates[0]}");
        }

        this.Transaction!.Commit();
        this.Transaction = null;
    }

    public virtual void Dispose()
    {
        this.Transaction?.Dispose();
        this.Connection.Dispose();
        GC.SuppressFinalize(this);
    }

    internal IEnumerable<T> Query<T>(
        string sql,
        Func<DbDataReader, T> read,
        CancellationToken cancellationToken = default)
    {
        this.Open();

        using var command = this.CreateCommand(sql);
        using var registration = cancellationToken.Register(command.Cancel);
        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            yield return read(reader);
        }
    }

    internal T QueryValue<T>(string sql) => this.Query(sql, row => row.GetFieldValue<T>(0)).Single();

    internal void Run(string sql) => this.Execute(sql);

    private protected static string QuoteText(string text) => $"'{text.Replace("'", "''")}'";

    private protected string QuoteTable(TableDefinition table) =>
        table.Schema.Length > 0
            ? $"{this.Dialect.Quote(table.Schema)}.{this.Dialect.Quote(table.Name)}"
            : this.Dialect.Quote(table.Name);

    private protected void Execute(string sql)
    {
        this.Open();
        using var command = this.CreateCommand(sql);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Runs a statement, and only adds a warning if it fails.
    /// </summary>
    private protected virtual void TryExecute(OptionalStatement statement)
    {
        try
        {
            this.Execute(statement.Sql);
        }
        catch (DbException ex)
        {
            this.Warnings.Add($"The {statement.Description} was not converted: {ex.Message}");
        }
    }

    /// <summary>
    /// Creates the indexes and foreign keys of new tables, which is faster and needs no order after the rows.
    /// </summary>
    private protected void CreateIndexesAndForeignKeys()
    {
        if (this.builder == null)
        {
            return;
        }

        foreach (var statement in this.builder.IndexStatements.Concat(this.builder.ForeignKeyStatements))
        {
            this.TryExecute(statement);
        }
    }

    /// <summary>
    /// Called after the connection was opened, to change its settings.
    /// </summary>
    private protected virtual void OnOpened()
    {
    }

    private protected virtual void OnTableCreated(TableDefinition table)
    {
    }

    /// <summary>
    /// Gets the expression to read a column, in a type the client knows.
    /// </summary>
    private protected virtual string GetReadExpression(ColumnDefinition column) => this.Dialect.Quote(column.Name);

    /// <summary>
    /// Reads a value with the .NET type described at <see cref="ColumnType"/>.
    /// </summary>
    private protected virtual object? ReadValue(DbDataReader reader, int index, ColumnDefinition column) =>
        reader.GetValue(index);

    private protected abstract void WriteRows(
        TableDefinition table,
        IReadOnlyList<ColumnDefinition> columns,
        IEnumerable<object?[]> rows);

    /// <summary>
    /// Continues the numbering where the source stopped, so that the numbers of deleted rows are not used again.
    /// </summary>
    private protected abstract void SetLastIdentity(TableDefinition table, ColumnDefinition column, long lastIdentity);

    /// <summary>
    /// Throws an exception if one of the new tables already exists.
    /// </summary>
    private protected virtual void CheckNewTables(IReadOnlyList<TableDefinition> tables)
    {
        var existing = this.ReadDefinition(CancellationToken.None).Tables.Select(table => table.Name)
            .Intersect(tables.Select(table => table.Name), StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (existing != null)
        {
            throw new ConversionException(
                $"The destination already has a table named {existing}. Use an empty database to create the tables.");
        }
    }

    /// <summary>
    /// Converts a value to the type of the destination, and checks if it fits.
    /// </summary>
    /// <param name="value">The value of the source.</param>
    /// <param name="columns">The columns.</param>
    /// <param name="isRounded">Set to true if the value is not stored exactly, unchanged otherwise.</param>
    private protected virtual object? ConvertValue(object? value, ColumnPair columns, ref bool isRounded)
    {
        var column = columns.Destination;
        var result = Values.Convert(value, column.Type);

        switch (result)
        {
            case string text when column.Type == ColumnType.String && this.GetLength(text) > column.Length:
                throw new FormatException(
                    $"the text has {this.GetLength(text)} characters, but only {column.Length} are possible");
            case byte[] bytes when bytes.Length > column.Length:
                throw new FormatException(
                    $"the value has {bytes.Length} bytes, but the type {column.NativeType} only allows {column.Length}");
        }

        var ticks = result switch
        {
            DateTime date => date.Ticks,
            DateTimeOffset date => date.Ticks,
            TimeSpan time => time.Ticks,
            _ => 0
        };
        if (ticks != 0)
        {
            isRounded |= ticks % (long)Math.Pow(10, 7 - column.Scale) != 0;
        }

        return result;
    }

    /// <summary>
    /// Gets the length of a text as the database counts it.
    /// </summary>
    private protected virtual int GetLength(string text) => text.EnumerateRunes().Count();

    private protected virtual void AddRounded(TableDefinition table, ColumnPair columns)
    {
        this.roundedDates.Add($"{table.Name}.{columns.Destination.Name}");
    }

    private void Open()
    {
        if (this.Connection.State != ConnectionState.Open)
        {
            this.Connection.Open();
            this.OnOpened();
        }
    }

    private DbCommand CreateCommand(string sql)
    {
        var command = this.Connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 0;
        command.Transaction = this.Transaction;
        return command;
    }
}
