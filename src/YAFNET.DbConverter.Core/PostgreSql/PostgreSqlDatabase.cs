// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.PostgreSql;

using System.Data.Common;
using System.Globalization;
using System.Text;

using Npgsql;

using YAF.DbConverter.Schema;
using YAF.DbConverter.Sql;

/// <summary>
/// Reads and writes a PostgreSQL database.
/// </summary>
public sealed class PostgreSqlDatabase : SqlDatabase
{
    private readonly List<string> removedKeys = [];

    private readonly List<string> disabledTriggers = [];

    private readonly HashSet<string> textsWithNull = [];

    public PostgreSqlDatabase(string connectionString)
        : base(
            new NpgsqlConnection(
                new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString))
    {
    }

    private protected override SqlDialect Dialect { get; } = new PostgreSqlDialect();

    public override string GetIdentity() =>
        this.QueryValue<string>(
            "SELECT concat(pg_postmaster_start_time(), '/', (SELECT oid FROM pg_database WHERE datname = current_database()), '/', current_database())");

    public override DatabaseDefinition ReadDefinition(CancellationToken cancellationToken) =>
        new PostgreSqlDefinitionReader(this, cancellationToken).Read();

    public override void ClearTables(IReadOnlyList<TableDefinition> tables)
    {
        var names = string.Join(", ", tables.Select(this.QuoteTable));
        var ids = string.Join(", ", tables.Select(table => $"{QuoteText(this.QuoteTable(table))}::regclass"));

        // Only a superuser can disable foreign keys, but the owner of the tables can create them again at the end.
        var keys = this.Query(
            $"""
             SELECT conrelid::regclass::text, quote_ident(conname), pg_get_constraintdef(oid) FROM pg_constraint
             WHERE contype = 'f' AND conparentid = 0 AND (conrelid IN ({ids}) OR confrelid IN ({ids})) ORDER BY oid
             """,
            row => (Table: row.GetString(0), Name: row.GetString(1), Definition: row.GetString(2))).ToList();
        foreach (var (table, name, definition) in keys)
        {
            this.Execute($"ALTER TABLE {table} DROP CONSTRAINT {name}");
            this.removedKeys.Add($"ALTER TABLE {table} ADD CONSTRAINT {name} {definition}");
        }

        // The triggers already ran in the source.
        this.disabledTriggers.AddRange(
            this.Query(
                $"SELECT concat('ALTER TABLE ', tgrelid::regclass, ' % TRIGGER ', quote_ident(tgname)) FROM pg_trigger WHERE NOT tgisinternal AND tgenabled = 'O' AND tgrelid IN ({ids})",
                row => row.GetString(0)));
        foreach (var trigger in this.disabledTriggers)
        {
            this.Execute(trigger.Replace("%", "DISABLE"));
        }

        this.Execute($"TRUNCATE {names}");
    }

    public override void Commit()
    {
        this.CreateIndexesAndForeignKeys();

        foreach (var trigger in this.disabledTriggers)
        {
            this.Execute(trigger.Replace("%", "ENABLE"));
        }

        foreach (var key in this.removedKeys)
        {
            this.Execute("SAVEPOINT foreign_key");
            try
            {
                this.Execute(key);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
            {
                this.Execute("ROLLBACK TO SAVEPOINT foreign_key");
                this.Execute($"{key} NOT VALID");
                this.Warnings.Add($"Some rows of {ex.TableName} refer to rows that do not exist (foreign key {ex.ConstraintName})");
            }
        }

        foreach (var column in this.textsWithNull)
        {
            this.Warnings.Add($"Characters with the code 0 were removed from {column}, as PostgreSQL can't store them");
        }

        base.Commit();
    }

    private protected override void OnOpened()
    {
        // Do not wait forever if a running forum uses the tables.
        this.Execute("SET lock_timeout = '15s'; SET statement_timeout = 0");
    }

    private protected override void TryExecute(OptionalStatement statement)
    {
        // An error would make the whole transaction unusable.
        this.Execute("SAVEPOINT optional");
        try
        {
            this.Execute(statement.Sql);
            this.Execute("RELEASE SAVEPOINT optional");
        }
        catch (PostgresException ex)
        {
            this.Execute("ROLLBACK TO SAVEPOINT optional");
            this.Warnings.Add($"The {statement.Description} was not converted: {ex.MessageText}");
        }
    }

    private protected override string GetReadExpression(ColumnDefinition column)
    {
        var name = this.Dialect.Quote(column.Name);

        return column.Type switch
        {
            // Numbers can have more digits than a .NET decimal.
            ColumnType.Decimal when column.NativeType == "money" => $"{name}::numeric::text",
            ColumnType.Decimal => $"{name}::text",
            ColumnType.String when column.NativeType is not ("varchar" or "text" or "bpchar") => $"{name}::text",
            _ => name
        };
    }

    private protected override object? ReadValue(DbDataReader reader, int index, ColumnDefinition column) =>
        column.Type switch
        {
            ColumnType.Decimal => Values.ParseDecimal(reader.GetString(index)),
            ColumnType.DateTimeOffset => reader.GetFieldValue<DateTimeOffset>(index),
            ColumnType.DateTime or ColumnType.Date => reader.GetFieldValue<DateTime>(index),
            ColumnType.Time => reader.GetFieldValue<TimeSpan>(index),
            _ => reader.GetValue(index)
        };

    private protected override object? ConvertValue(object? value, ColumnPair columns, ref bool isRounded)
    {
        var result = base.ConvertValue(value, columns, ref isRounded);
        if (result is string text && text.Contains('\0'))
        {
            this.textsWithNull.Add(columns.Destination.Name);
            return text.Replace("\0", string.Empty);
        }

        return result;
    }

    private protected override void WriteRows(
        TableDefinition table,
        IReadOnlyList<ColumnDefinition> columns,
        IEnumerable<object?[]> rows)
    {
        try
        {
            using var writer = ((NpgsqlConnection)this.Connection).BeginTextImport(
                $"COPY {this.QuoteTable(table)} ({this.Dialect.QuoteList(columns.Select(column => column.Name))}) FROM STDIN");
            var line = new StringBuilder();
            foreach (var row in rows)
            {
                line.Clear();
                for (var i = 0; i < row.Length; i++)
                {
                    if (i > 0)
                    {
                        line.Append('\t');
                    }

                    AppendValue(line, row[i]);
                }

                writer.Write(line.Append('\n'));
            }
        }
        catch (PostgresException ex)
        {
            throw new ConversionException($"The rows of table {table.Name} can't be written: {ex.MessageText} ({ex.Where})", ex);
        }
    }

    private protected override void SetLastIdentity(TableDefinition table, ColumnDefinition column, long lastIdentity)
    {
        var name = this.QuoteTable(table);
        var sequence = this.Query(
            $"SELECT pg_get_serial_sequence({QuoteText(name)}, {QuoteText(column.Name)})",
            row => row.IsDBNull(0) ? null : row.GetString(0)).Single();
        if (sequence != null)
        {
            var last = this.QueryValue<long>($"SELECT coalesce(max({this.Dialect.Quote(column.Name)}), 0)::bigint FROM {name}");
            this.Execute($"ALTER SEQUENCE {sequence} RESTART WITH {Math.Max(0, Math.Max(last, lastIdentity)) + 1}");
        }
    }

    /// <summary>
    /// Writes a value in the text format of COPY.
    /// </summary>
    private static void AppendValue(StringBuilder line, object? value)
    {
        switch (value)
        {
            case null:
                line.Append("\\N");
                break;
            case bool flag:
                line.Append(flag ? 't' : 'f');
                break;
            case byte[] bytes:
                line.Append("\\\\x").Append(Convert.ToHexString(bytes));
                break;
            case double number:
                line.Append(number.ToString("R", CultureInfo.InvariantCulture));
                break;
            default:
                foreach (var c in Values.ToText(value))
                {
                    _ = c switch
                    {
                        '\\' => line.Append("\\\\"),
                        '\t' => line.Append("\\t"),
                        '\n' => line.Append("\\n"),
                        '\r' => line.Append("\\r"),
                        _ => line.Append(c)
                    };
                }

                break;
        }
    }
}
