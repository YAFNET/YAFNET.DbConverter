// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.MySql;

using System.Data.Common;

using MySqlConnector;

using YAF.DbConverter.Schema;
using YAF.DbConverter.Sql;

/// <summary>
/// Reads and writes a MySQL or MariaDB database.
/// </summary>
public sealed class MySqlDatabase : SqlDatabase
{
    private readonly MySqlDialect dialect = new();

    private readonly List<string> createdTables = [];

    private readonly List<OptionalStatement> numberings = [];

    private IReadOnlyList<TableDefinition> clearedTables = [];

    public MySqlDatabase(string connectionString)
        : base(
            new MySqlConnection(
                new MySqlConnectionStringBuilder(connectionString)
                {
                    Pooling = false,
                    AllowUserVariables = true,
                    ConvertZeroDateTime = true,
                    GuidFormat = MySqlGuidFormat.None
                }.ConnectionString))
    {
    }

    private protected override SqlDialect Dialect => this.dialect;

    public override string GetIdentity() =>
        this.QueryValue<string>("SELECT CONCAT(@@hostname, '/', @@port, '/', @@datadir, '/', DATABASE())");

    public override DatabaseDefinition ReadDefinition(CancellationToken cancellationToken) =>
        new MySqlDefinitionReader(this, cancellationToken).Read();

    public override void ClearTables(IReadOnlyList<TableDefinition> tables)
    {
        // Triggers can't be disabled, and removing them would end the transaction.
        var trigger = this.Query(
                "SELECT TRIGGER_NAME, EVENT_OBJECT_TABLE FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE()",
                row => (Name: row.GetString(0), Table: row.GetString(1)))
            .FirstOrDefault(
                trigger => tables.Any(table => table.Name.Equals(trigger.Table, StringComparison.OrdinalIgnoreCase)));
        if (trigger.Name != null)
        {
            throw new ConversionException(
                $"Table {trigger.Table} of the destination has the trigger {trigger.Name}. Remove the triggers during the conversion.");
        }

        var engines = this.Query(
            "SELECT TABLE_NAME, ENGINE FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE = 'BASE TABLE' AND ENGINE <> 'InnoDB'",
            row => (Table: row.GetString(0), Name: row.GetString(1))).ToList();
        foreach (var (table, engine) in engines)
        {
            if (tables.Any(other => other.Name == table))
            {
                throw new ConversionException(
                    $"Table {table} of the destination uses the engine {engine}, which can't undo changes. Change it to InnoDB first.");
            }
        }

        this.clearedTables = tables;
        foreach (var table in tables)
        {
            this.Execute($"DELETE FROM {this.QuoteTable(table)}");
        }
    }

    public override void Commit()
    {
        // For new tables the server checks the rows when it creates the foreign keys.
        this.Execute("SET SESSION foreign_key_checks = 1");
        this.FinishTables();
        this.CheckForeignKeys();
        base.Commit();

        // Changing a table ends the transaction, so this has to be last.
        this.createdTables.Clear();
        foreach (var numbering in this.numberings)
        {
            this.TryExecute(numbering);
        }
    }

    protected override void Dispose(bool disposing)
    {
        // MySQL can't undo the creation of tables.
        if (disposing && this.createdTables.Count > 0)
        {
            try
            {
                this.Execute($"DROP TABLE IF EXISTS {string.Join(", ", this.createdTables)}");
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException)
            {
                // The connection is lost, the tables have to stay.
            }
        }

        base.Dispose(disposing);
    }

    private protected override void OnOpened()
    {
        // The rows are not written in the order of the foreign keys, they are checked at the end.
        // Do not wait forever if a running forum uses the tables, but allow the other database to be slow.
        this.Execute(
            """
            SET SESSION sql_mode = 'STRICT_ALL_TABLES,NO_AUTO_VALUE_ON_ZERO,NO_ENGINE_SUBSTITUTION', foreign_key_checks = 0,
                        lock_wait_timeout = 15, innodb_lock_wait_timeout = 15, net_write_timeout = 3600, net_read_timeout = 3600
            """);
    }

    private protected override void OnTableCreated(TableDefinition table)
    {
        this.createdTables.Add(this.QuoteTable(table));
    }

    private protected override string GetReadExpression(ColumnDefinition column)
    {
        var name = this.Dialect.Quote(column.Name);

        return column.NativeType switch
        {
            // Numbers can have more digits than a .NET decimal.
            "decimal" => $"CAST({name} AS CHAR)",

            // The server only returns 6 digits of these.
            "float" => $"{name} + 0E0",
            // MySQL allows the date 0000-00-00, which no other database does.
            "date" or "datetime" or "timestamp" when column.IsNullable =>
                $"IF(CAST({name} AS CHAR) LIKE '0000-00-00%', NULL, {name})",
            "bit" when column.Type == ColumnType.Integer => $"{name} + 0",
            "geometry" or "point" or "linestring" or "polygon" or "multipoint" or "multilinestring" or "multipolygon"
                or "geometrycollection" or "geomcollection" => $"ST_AsText({name})",
            _ => name
        };
    }

    private protected override object? ReadValue(DbDataReader reader, int index, ColumnDefinition column)
    {
        var value = reader.GetValue(index);
        if (column.NativeType == "float")
        {
            return (float)(double)value;
        }

        return Values.Convert(value, column.Type);
    }

    private protected override object? ConvertValue(object? value, ColumnPair columns, ref bool isRounded)
    {
        var column = columns.Destination;

        // YAF uses the type blob for attachments and avatars, which is too small for many of them.
        return value is byte[] bytes && column.NativeType is ("tinyblob" or "blob" or "mediumblob") && bytes.Length > column.Length
                   ? throw new FormatException(
                         $"the value has {bytes.Length} bytes, but the type {column.NativeType} only allows {column.Length}. Change the type of this column to longblob first")
                   : base.ConvertValue(value, columns, ref isRounded);
    }

    private protected override void WriteRows(
        TableDefinition table,
        IReadOnlyList<ColumnDefinition> columns,
        IEnumerable<object?[]> rows)
    {
        foreach (var sql in this.dialect.CreateInserts(this.QuoteTable(table), columns, rows))
        {
            try
            {
                this.Execute(sql);
            }
            catch (MySqlException ex)
            {
                throw new ConversionException($"The rows of table {table.Name} can't be written: {ex.Message}", ex);
            }
        }
    }

    private protected override void SetLastIdentity(TableDefinition table, ColumnDefinition column, long lastIdentity)
    {
        this.numberings.Add(
            new OptionalStatement(
                this.dialect.GetNumbering(table.Name, column.Name, Math.Max(0, lastIdentity) + 1),
                $"numbering of {table.Name}"));
    }

    /// <summary>
    /// MySQL does not check the rows that were written while the check was disabled.
    /// </summary>
    private void CheckForeignKeys()
    {
        foreach (var table in this.clearedTables)
        {
            foreach (var key in table.ForeignKeys)
            {
                var pairs = key.Columns.Zip(
                    key.ForeignColumns,
                    (column, foreign) => $"p.{this.Dialect.Quote(foreign)} = c.{this.Dialect.Quote(column)}");
                var notNull = key.Columns.Select(column => $"c.{this.Dialect.Quote(column)} IS NOT NULL");
                var count = this.QueryValue<long>(
                    $"SELECT count(*) FROM {this.QuoteTable(table)} c WHERE {string.Join(" AND ", notNull)} AND NOT EXISTS (SELECT 1 FROM {this.Dialect.Quote(key.ForeignTable)} p WHERE {string.Join(" AND ", pairs)})");
                if (count > 0)
                {
                    this.Warnings.Add($"{count} rows of {table.Name} refer to rows of {key.ForeignTable} that do not exist");
                }
            }
        }
    }
}
