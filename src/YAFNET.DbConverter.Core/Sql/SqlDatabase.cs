// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sql;

using System.Data;
using System.Data.Common;

using YAF.DbConverter.Schema;

/// <summary>
/// The common part of all databases that are connected.
/// </summary>
public abstract class SqlDatabase : SqlWriter, IExistingDatabase
{
    private protected SqlDatabase(DbConnection connection)
    {
        this.Connection = connection;
    }

    private protected DbConnection Connection { get; }

    private protected DbTransaction? Transaction { get; private set; }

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

    public override void Begin(bool isForum, ICollection<string> warnings)
    {
        base.Begin(isForum, warnings);
        this.Open();
        this.Transaction = this.Connection.BeginTransaction();
    }

    public abstract void ClearTables(IReadOnlyList<TableDefinition> tables);

    public override void Commit()
    {
        this.ReportChanges();
        this.Transaction!.Commit();
        this.Transaction = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            this.Transaction?.Dispose();
            this.Connection.Dispose();
        }

        base.Dispose(disposing);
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

    private protected override void Execute(string sql)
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
    /// Creates everything of the new tables that is faster or only possible after the rows were written.
    /// </summary>
    private protected void FinishTables()
    {
        foreach (var statement in this.GetFinalStatements())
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

    /// <summary>
    /// Gets the expression to read a column, in a type the client knows.
    /// </summary>
    private protected virtual string GetReadExpression(ColumnDefinition column) => this.Dialect.Quote(column.Name);

    /// <summary>
    /// Reads a value with the .NET type described at <see cref="ColumnType"/>.
    /// </summary>
    private protected virtual object? ReadValue(DbDataReader reader, int index, ColumnDefinition column) =>
        reader.GetValue(index);

    /// <summary>
    /// Throws an exception if one of the new tables already exists.
    /// </summary>
    private protected override void CheckNewTables(IReadOnlyList<TableDefinition> tables)
    {
        var existing = this.ReadDefinition(CancellationToken.None).Tables.Select(table => table.Name)
            .Intersect(tables.Select(table => table.Name), StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (existing != null)
        {
            throw new ConversionException(
                $"The destination already has a table named {existing}. Use an empty database to create the tables.");
        }
    }

    private void Open()
    {
        if (this.Connection.State != ConnectionState.Open)
        {
            this.Connection.Open();
            this.OnOpened();
        }
    }

    private protected DbCommand CreateCommand(string sql)
    {
        var command = this.Connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 0;
        command.Transaction = this.Transaction;
        return command;
    }
}
