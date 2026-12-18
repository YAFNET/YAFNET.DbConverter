// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.SqlServer;

using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;

using Microsoft.Data.SqlClient;

using YAF.DbConverter.Schema;
using YAF.DbConverter.Sql;

/// <summary>
/// Reads and writes a SQL Server database.
/// </summary>
public sealed class SqlServerDatabase : SqlDatabase
{
    private const int BatchRows = 5000;

    private const int BatchBytes = 8 * 1024 * 1024;

    private readonly List<DisabledKey> disabledKeys = [];

    private readonly List<(string Table, string Name)> disabledTriggers = [];

    public SqlServerDatabase(string connectionString)
        : base(new SqlConnection(
                new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString))
    {
    }

    private protected override SqlDialect Dialect { get; } = new SqlServerDialect();

    private SqlConnection SqlConnection => (SqlConnection)this.Connection;

    public override string GetIdentity() =>
        this.QueryValue<string>(
            "SELECT CONCAT(CONVERT(nvarchar(200), SERVERPROPERTY('ServerName')), '/', DB_NAME(), '/', service_broker_guid) FROM sys.databases WHERE database_id = DB_ID()");

    public override DatabaseDefinition ReadDefinition(CancellationToken cancellationToken) =>
        new SqlServerDefinitionReader(this, cancellationToken).Read();

    public override void ClearTables(IReadOnlyList<TableDefinition> tables)
    {
        var ids = string.Join(", ", tables.Select(table => $"OBJECT_ID({QuoteText(this.QuoteTable(table))})"));

        // The rows are not written in the order of the foreign keys, and the triggers already ran in the source.
        this.disabledKeys.AddRange(this.ReadForeignKeys(ids));
        this.disabledTriggers.AddRange(
            this.ReadNames("triggers", "parent_id", $"o.is_disabled = 0 AND o.parent_id IN ({ids})"));

        foreach (var (table, name, _) in this.disabledKeys)
        {
            this.Execute($"ALTER TABLE {table} NOCHECK CONSTRAINT {name}");
        }

        foreach (var (table, name) in this.disabledTriggers)
        {
            this.Execute($"DISABLE TRIGGER {name} ON {table}");
        }

        foreach (var table in tables)
        {
            this.Execute($"DELETE FROM {this.QuoteTable(table)}");
        }
    }

    public override void Commit()
    {
        foreach (var (table, name) in this.disabledTriggers)
        {
            this.Execute($"ENABLE TRIGGER {name} ON {table}");
        }

        foreach (var (table, name, violations) in this.disabledKeys)
        {
            // A failed check would end the transaction, so the rows are counted first.
            var count = this.QueryValue<long>(violations);
            this.Execute($"ALTER TABLE {table} WITH {(count == 0 ? "CHECK" : "NOCHECK")} CHECK CONSTRAINT {name}");
            if (count > 0)
            {
                this.Warnings.Add($"{count} rows of {table} refer to rows that do not exist (foreign key {name})");
            }
        }

        base.Commit();

        // An error here would also undo the new tables, if they were not committed.
        this.CreateIndexesAndForeignKeys();
    }

    private protected override void OnOpened()
    {
        // Do not wait forever if a running forum uses the tables.
        this.Execute("SET LOCK_TIMEOUT 15000");
    }

    private protected override string GetReadExpression(ColumnDefinition column)
    {
        var name = this.Dialect.Quote(column.Name);

        // The client can't read the types implemented in .NET, and gets the others as text.
        return column.NativeType switch
        {
            "geography" or "geometry" or "hierarchyid" => $"{name}.ToString()",
            _ when column.Type == ColumnType.String && !SqlServerTypes.IsText(column.NativeType) =>
                $"CONVERT(nvarchar(max), {name})",
            _ => name
        };
    }

    private protected override object? ReadValue(DbDataReader reader, int index, ColumnDefinition column)
    {
        if (column.NativeType is not ("decimal" or "numeric"))
        {
            return reader.GetValue(index);
        }

        var number = ((SqlDataReader)reader).GetSqlDecimal(index);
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

    private protected override int GetLength(string text) => text.Length;

    private protected override void WriteRows(
        TableDefinition table,
        IReadOnlyList<ColumnDefinition> columns,
        IEnumerable<object?[]> rows)
    {
        using var copy = new SqlBulkCopy(
            this.SqlConnection,
            SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.CheckConstraints,
            (SqlTransaction?)this.Transaction);
        copy.DestinationTableName = this.QuoteTable(table);
        copy.BulkCopyTimeout = 0;

        using var batch = new DataTable();
        foreach (var column in columns)
        {
            batch.Columns.Add(column.Name, typeof(object));
            copy.ColumnMappings.Add(batch.Columns.Count - 1, column.Name);
        }

        long bytes = 0;
        foreach (var row in rows)
        {
            batch.Rows.Add(row.Select(value => value ?? DBNull.Value).ToArray());
            bytes += row.Sum(value => value is string text ? 2L * text.Length : (value as byte[])?.Length ?? 8);

            if (batch.Rows.Count >= BatchRows || bytes >= BatchBytes)
            {
                Write();
            }
        }

        Write();

        void Write()
        {
            try
            {
                copy.WriteToServer(batch);
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                throw new ConversionException($"The rows of table {table.Name} can't be written: {ex.Message}", ex);
            }

            batch.Clear();
            bytes = 0;
        }
    }

    private protected override object? ConvertValue(object? value, ColumnPair columns, ref bool isRounded)
    {
        var wasRounded = isRounded;
        var result = base.ConvertValue(value, columns, ref isRounded);

        if (result is DateTime date && columns.Destination.NativeType == "datetime")
        {
            // This type has steps of 1/300 second.
            isRounded = wasRounded || new SqlDateTime(date).Value != date;
            return result;
        }

        // Numbers with more digits than a .NET decimal are passed as text.
        return columns.Destination.Type == ColumnType.Decimal && result is string number
                   ? SqlDecimal.Parse(number)
                   : result;
    }

    private protected override void SetLastIdentity(TableDefinition table, ColumnDefinition column, long lastIdentity)
    {
        var name = this.QuoteTable(table);
        var last = this.QueryValue<long>(
            $"SELECT CONVERT(bigint, COALESCE(MAX({this.Dialect.Quote(column.Name)}), 0)) FROM {name}");
        var value = Math.Max(last, lastIdentity);

        // A table that never had a row starts with the given value, any other with the one after it.
        var isUnused = this.QueryValue<bool>(
            $"SELECT CONVERT(bit, CASE WHEN last_value IS NULL THEN 1 ELSE 0 END) FROM sys.identity_columns WHERE object_id = OBJECT_ID({QuoteText(name)})");
        if (!isUnused)
        {
            this.Execute($"DBCC CHECKIDENT ({QuoteText(name)}, RESEED, {value}) WITH NO_INFOMSGS");
        }
        else if (value > 0)
        {
            this.Execute($"DBCC CHECKIDENT ({QuoteText(name)}, RESEED, {value + 1}) WITH NO_INFOMSGS");
        }
    }

    private IEnumerable<DisabledKey> ReadForeignKeys(string ids)
    {
        var columns = this.Query(
            $"""
             SELECT f.object_id, QUOTENAME(OBJECT_SCHEMA_NAME(f.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(f.parent_object_id)),
                    QUOTENAME(OBJECT_SCHEMA_NAME(f.referenced_object_id)) + '.' + QUOTENAME(OBJECT_NAME(f.referenced_object_id)),
                    QUOTENAME(f.name), QUOTENAME(COL_NAME(c.parent_object_id, c.parent_column_id)),
                    QUOTENAME(COL_NAME(c.referenced_object_id, c.referenced_column_id))
             FROM sys.foreign_keys f JOIN sys.foreign_key_columns c ON c.constraint_object_id = f.object_id
             WHERE f.is_disabled = 0 AND (f.parent_object_id IN ({ids}) OR f.referenced_object_id IN ({ids}))
             ORDER BY f.object_id
             """,
            row => new
            {
                Id = row.GetInt32(0),
                Table = row.GetString(1),
                Parent = row.GetString(2),
                Name = row.GetString(3),
                Column = row.GetString(4),
                ParentColumn = row.GetString(5)
            }).ToList();

        return columns.GroupBy(column => column.Id).Select(
            key =>
            {
                var first = key.First();
                var notNull = string.Join(" AND ", key.Select(column => $"c.{column.Column} IS NOT NULL"));
                var pairs = string.Join(" AND ", key.Select(column => $"p.{column.ParentColumn} = c.{column.Column}"));
                return new DisabledKey(
                    first.Table,
                    first.Name,
                    $"SELECT COUNT_BIG(*) FROM {first.Table} c WHERE {notNull} AND NOT EXISTS (SELECT 1 FROM {first.Parent} p WHERE {pairs})");
            });
    }

    private List<(string Table, string Name)> ReadNames(string view, string tableColumn, string condition) =>
        this.Query(
            $"SELECT QUOTENAME(OBJECT_SCHEMA_NAME(o.{tableColumn})) + '.' + QUOTENAME(OBJECT_NAME(o.{tableColumn})), QUOTENAME(o.name) FROM sys.{view} o WHERE {condition}",
            row => (row.GetString(0), row.GetString(1))).ToList();

    /// <summary>
    /// A foreign key that is off during the conversion, and a query for the number of rows that violate it.
    /// </summary>
    private sealed record DisabledKey(string Table, string Name, string Violations);
}
