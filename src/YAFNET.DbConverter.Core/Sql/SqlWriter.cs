// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sql;

using System.Data.SqlTypes;

using YAF.DbConverter.Schema;

/// <summary>
/// The common part of all destinations: creating the tables, and converting and checking the rows.
/// </summary>
public abstract class SqlWriter : IDestinationDatabase
{
    private readonly List<string> roundedDates = [];

    private readonly HashSet<string> textsWithNull = [];

    private readonly HashSet<string> emptyNumbers = [];

    private TableBuilder? builder;

    private protected abstract SqlDialect Dialect { get; }

    private protected ICollection<string> Warnings { get; private set; } = [];

    /// <summary>
    /// Gets the statements for the new tables that have to run after the rows were written.
    /// </summary>
    private protected IEnumerable<OptionalStatement> GetFinalStatements() =>
        this.builder == null
            ? []
            : [.. this.builder.IndexStatements, .. this.builder.ForeignKeyStatements, .. this.builder.ViewStatements];

    public abstract string GetIdentity();

    public virtual void Begin(bool isForum, ICollection<string> warnings)
    {
        this.Dialect.IsForum = isForum;
        this.Warnings = warnings;
    }

    public IReadOnlyList<TableDefinition> CreateTables(
        IReadOnlyList<TableDefinition> tables,
        IReadOnlyList<ViewDefinition> views)
    {
        this.builder = new TableBuilder(this.Dialect, tables, views, this.Warnings);
        this.CheckNewTables(this.builder.Tables);

        for (var i = 0; i < tables.Count; i++)
        {
            this.Execute(this.builder.CreateStatements[i]);
            this.OnTableCreated(this.builder.Tables[i]);
        }

        return this.builder.Tables;
    }

    public long WriteRows(
        TableDefinition table,
        IReadOnlyList<ColumnPair> columns,
        IEnumerable<object?[]> rows,
        long? lastIdentity)
    {
        long count = 0;
        var rounded = new bool[columns.Count];

        this.WriteRows(table, [.. columns.Select(pair => pair.Destination)], ConvertRows());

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
                        row[i] = this.ConvertValue(row[i] ?? this.GetMissingNumber(table, columns[i]), columns[i], ref rounded[i]);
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

    public abstract void Commit();

    public void Dispose()
    {
        this.Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        // There is nothing to release here, only in the derived classes.
    }

    private protected abstract void Execute(string sql);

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
    }

    private protected virtual void OnTableCreated(TableDefinition table)
    {
    }

    /// <summary>
    /// Adds warnings for the values that were changed.
    /// </summary>
    private protected void ReportChanges()
    {
        if (this.roundedDates.Count > 0)
        {
            this.Warnings.Add(
                $"The destination stores fewer fractions of a second. Dates were rounded in {this.roundedDates.Count} columns, such as {this.roundedDates[0]}");
        }

        foreach (var column in this.emptyNumbers)
        {
            this.Warnings.Add($"Empty values of {column} were replaced by 0, as the destination does not allow them");
        }

        foreach (var column in this.textsWithNull)
        {
            this.Warnings.Add($"Characters with the code 0 were removed from {column}, as the destination can't store them");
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

        if (!this.Dialect.AllowsNullCharacter && result is string original && original.Contains('\0'))
        {
            this.textsWithNull.Add(column.Name);
            result = original.Replace("\0", string.Empty);
        }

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

    /// <summary>
    /// Gets the number for an empty value of an old forum. New ones do not allow them in some columns, and YAF also
    /// reads them as 0. Null if the value can stay empty, or for other databases.
    /// </summary>
    private object? GetMissingNumber(TableDefinition table, ColumnPair columns)
    {
        if (!this.Dialect.IsForum || columns.Destination.IsNullable
                                  || columns.Source.Type is not (ColumnType.Integer or ColumnType.Boolean))
        {
            return null;
        }

        this.emptyNumbers.Add($"{table.Name}.{columns.Destination.Name}");
        return columns.Source.Type switch
        {
            ColumnType.Boolean => default(bool),
            _ => default(int)
        };
    }

    private protected virtual void AddRounded(TableDefinition table, ColumnPair columns)
    {
        this.roundedDates.Add($"{table.Name}.{columns.Destination.Name}");
    }
}
