// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.PostgreSql;

using System.Data.Common;
using System.Text.RegularExpressions;

using YAF.DbConverter.Schema;
using YAF.DbConverter.Sql;

/// <summary>
/// Reads the tables of a PostgreSQL database from its catalog.
/// </summary>
internal sealed partial class PostgreSqlDefinitionReader(
    PostgreSqlDatabase database,
    CancellationToken cancellationToken)
{
    // Extensions own their tables, and partitions are read with the partitioned table.
    private const string Tables =
        """
        SELECT c.oid, n.nspname, c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.relkind IN ('r', 'p') AND NOT c.relispartition
          AND n.nspname <> 'information_schema' AND n.nspname NOT LIKE 'pg\_%'
          AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = c.oid AND d.deptype = 'e')
        """;

    // The type of a domain is the type it is based on.
    private const string ColumnsSql =
        $"""
         SELECT a.attrelid::bigint, a.attname, b.typname, CASE WHEN t.typtype = 'd' THEN t.typtypmod ELSE a.atttypmod END,
                a.attnotnull OR t.typnotnull, a.attidentity <> '', a.attgenerated <> '', pg_get_expr(d.adbin, d.adrelid)
         FROM pg_attribute a
         JOIN ({Tables}) c ON c.oid = a.attrelid
         JOIN pg_type t ON t.oid = a.atttypid
         JOIN pg_type b ON b.oid = CASE WHEN t.typtype = 'd' THEN t.typbasetype ELSE t.oid END
         LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
         WHERE a.attnum > 0 AND NOT a.attisdropped
         ORDER BY a.attrelid, a.attnum
         """;

    private const string IndexesSql =
        $"""
         SELECT i.indrelid::bigint, x.relname, i.indisprimary, i.indisunique, pg_get_expr(i.indpred, i.indrelid), a.attname,
                (i.indoption[k.n - 1] & 1) = 1
         FROM pg_index i
         JOIN ({Tables}) c ON c.oid = i.indrelid
         JOIN pg_class x ON x.oid = i.indexrelid
         JOIN pg_am m ON m.oid = x.relam
         CROSS JOIN LATERAL generate_series(1, i.indnkeyatts) k(n)
         JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[k.n - 1]
         WHERE m.amname = 'btree' AND i.indexprs IS NULL AND i.indisvalid
         ORDER BY i.indrelid, i.indexrelid, k.n
         """;

    private const string ForeignKeysSql =
        $"""
         SELECT f.conrelid::bigint, f.conname, a.attname, n.nspname, p.relname, b.attname, f.confdeltype::text, f.confupdtype::text
         FROM pg_constraint f
         JOIN ({Tables}) c ON c.oid = f.conrelid
         JOIN pg_class p ON p.oid = f.confrelid
         JOIN pg_namespace n ON n.oid = p.relnamespace
         CROSS JOIN LATERAL unnest(f.conkey, f.confkey) WITH ORDINALITY k(col, refcol, n)
         JOIN pg_attribute a ON a.attrelid = f.conrelid AND a.attnum = k.col
         JOIN pg_attribute b ON b.attrelid = f.confrelid AND b.attnum = k.refcol
         WHERE f.contype = 'f' AND f.conparentid = 0
         ORDER BY f.conrelid, f.oid, k.n
         """;

    private const string OtherObjectsSql =
        """
        SELECT concat(CASE relkind WHEN 'v' THEN 'View ' ELSE 'Materialized view ' END, relname) FROM pg_class c
        WHERE relkind IN ('v', 'm') AND relnamespace::regnamespace::text NOT IN ('pg_catalog', 'information_schema')
          AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = c.oid AND d.deptype = 'e')
        UNION ALL SELECT concat('Trigger ', tgname) FROM pg_trigger WHERE NOT tgisinternal
        UNION ALL SELECT concat('Check constraint ', conname) FROM pg_constraint
        WHERE contype = 'c' AND conrelid <> 0 AND connamespace::regnamespace::text NOT IN ('pg_catalog', 'information_schema')
        UNION ALL SELECT concat('Function ', proname) FROM pg_proc p
        WHERE pronamespace::regnamespace::text NOT IN ('pg_catalog', 'information_schema')
          AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = p.oid AND d.deptype = 'e')
        ORDER BY 1
        """;

    public DatabaseDefinition Read()
    {
        var columns = this.ReadGroups(ColumnsSql, ReadColumn);
        var indexes = this.ReadGroups(
            IndexesSql,
            row => new
            {
                Name = row.GetString(1),
                IsPrimaryKey = row.GetBoolean(2),
                IsUnique = row.GetBoolean(3),
                Filter = row.IsDBNull(4) ? null : row.GetString(4),
                Column = new IndexColumn(row.GetString(5), row.GetBoolean(6))
            });
        var foreignKeys = this.ReadGroups(
            ForeignKeysSql,
            row => new
            {
                Name = row.GetString(1),
                Column = row.GetString(2),
                ForeignSchema = row.GetString(3),
                ForeignTable = row.GetString(4),
                ForeignColumn = row.GetString(5),
                OnDelete = ParseAction(row.GetString(6)),
                OnUpdate = ParseAction(row.GetString(7))
            });

        var names = database.Query(
            $"SELECT oid::bigint, nspname, relname FROM ({Tables}) t ORDER BY nspname, relname",
            row => (Id: row.GetInt64(0), Schema: row.GetString(1), Name: row.GetString(2)),
            cancellationToken).ToList();

        var tables = names.ConvertAll(
            table => new TableDefinition(table.Schema, table.Name, [.. columns[table.Id]])
            {
                RowCount = this.CountRows(table.Schema, table.Name),
                LastIdentity = this.ReadLastIdentity(table.Schema, table.Name, columns[table.Id]),
                PrimaryKey =
                    [.. indexes[table.Id].Where(index => index.IsPrimaryKey).Select(index => index.Column.Name)],
                Indexes =
                [
                    .. indexes[table.Id].Where(index => !index.IsPrimaryKey).GroupBy(index => index.Name)
                        .Select(group => IndexFilter.Apply(
                            new IndexDefinition(
                                group.Key,
                                [.. group.Select(index => index.Column)],
                                group.First().IsUnique),
                            group.First().Filter))
                ],
                ForeignKeys =
                [
                    .. foreignKeys[table.Id].GroupBy(key => key.Name).Select(group => new ForeignKeyDefinition(
                        group.Key,
                        [.. group.Select(key => key.Column)],
                        group.First().ForeignSchema,
                        group.First().ForeignTable,
                        [.. group.Select(key => key.ForeignColumn)])
                    {
                        OnDelete = group.First().OnDelete, OnUpdate = group.First().OnUpdate
                    })
                ]
            });

        return new DatabaseDefinition(tables)
        {
            OtherObjects = [.. database.Query(OtherObjectsSql, row => row.GetString(0), cancellationToken)]
        };
    }

    private static ColumnDefinition ReadColumn(DbDataReader row)
    {
        var nativeType = row.GetString(2);
        var type = GetColumnType(nativeType);
        var modifier = row.GetInt32(3);
        var expression = row.IsDBNull(7) ? null : row.GetString(7);
        var isComputed = row.GetBoolean(6);
        var isSerial = expression?.StartsWith("nextval(", StringComparison.Ordinal) == true;

        return new ColumnDefinition(row.GetString(1), type)
        {
            NativeType = nativeType,
            Length = nativeType switch
            {
                "int2" => 2,
                "int4" => 4,
                "int8" => 8,
                "varchar" or "bpchar" when modifier > 4 => modifier - 4,
                _ => null
            },
            Precision = nativeType switch
            {
                "numeric" when modifier > 4 => ((modifier - 4) >> 16) & 0xFFFF,
                "money" => 19,
                _ => 0
            },
            Scale = type switch
            {
                ColumnType.Decimal when nativeType == "money" => 2,
                ColumnType.Decimal => modifier > 4 ? (modifier - 4) & 0x7FF : 0,
                ColumnType.DateTime or ColumnType.DateTimeOffset or ColumnType.Time => modifier >= 0 ? modifier : 6,
                _ => 0
            },
            IsNullable = !row.GetBoolean(4),
            IsIdentity = row.GetBoolean(5) || isSerial,
            IsComputed = isComputed,
            Default = expression == null || isComputed || isSerial ? null : ParseDefault(expression, type)
        };
    }

    private static ColumnType GetColumnType(string nativeType) =>
        nativeType switch
        {
            "bool" => ColumnType.Boolean,
            "int2" or "int4" or "int8" => ColumnType.Integer,
            "numeric" or "money" => ColumnType.Decimal,
            "float4" or "float8" => ColumnType.Double,
            "bytea" => ColumnType.Binary,
            "timestamp" => ColumnType.DateTime,
            "timestamptz" => ColumnType.DateTimeOffset,
            "date" => ColumnType.Date,
            "time" => ColumnType.Time,
            "uuid" => ColumnType.Guid,
            _ => ColumnType.String
        };

    private static DefaultValue? ParseDefault(string expression, ColumnType type)
    {
        // For example 'text'::character varying or (now() AT TIME ZONE 'utc'::text)
        var text = ExpressionParser.StripParentheses(Cast().Replace(expression, string.Empty));

        return text.ToLowerInvariant() switch
        {
            "null" => null,
            "true" or "false" => ExpressionParser.ParseConstant($"'{text}'", expression, type),
            "now()" or "localtimestamp" or "current_timestamp" when type == ColumnType.DateTime => new DefaultValue.Now(),
            "now() at time zone 'utc'" or "current_timestamp at time zone 'utc'" when type == ColumnType.DateTime =>
                new DefaultValue.UtcNow(),
            "gen_random_uuid()" or "uuid_generate_v4()" when type == ColumnType.Guid => new DefaultValue.NewGuid(),
            _ => ExpressionParser.ParseConstant(text, expression, type)
        };
    }

    private static ForeignKeyAction ParseAction(string action) =>
        action switch
        {
            "c" => ForeignKeyAction.Cascade,
            "n" => ForeignKeyAction.SetNull,
            "d" => ForeignKeyAction.SetDefault,
            _ => ForeignKeyAction.NoAction
        };

    private static string Quote(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

    private long CountRows(string schema, string name) =>
        database.Query($"SELECT count(*) FROM {Quote(schema)}.{Quote(name)}", row => row.GetInt64(0), cancellationToken)
            .Single();

    private long? ReadLastIdentity(string schema, string name, IEnumerable<ColumnDefinition> columns)
    {
        var column = columns.FirstOrDefault(column => column.IsIdentity);
        if (column == null)
        {
            return null;
        }

        var table = $"{Quote(schema)}.{Quote(name)}".Replace("'", "''");
        var sequence = database.Query(
            $"SELECT pg_get_serial_sequence('{table}', '{column.Name.Replace("'", "''")}')",
            row => row.IsDBNull(0) ? null : row.GetString(0)).Single();

        return sequence == null
                   ? null
                   : database.QueryValue<long>(
                       $"SELECT CASE WHEN is_called THEN last_value ELSE last_value - 1 END FROM {sequence}");
    }

    private ILookup<long, T> ReadGroups<T>(string sql, Func<DbDataReader, T> read) =>
        database.Query(sql, row => (Id: row.GetInt64(0), Value: read(row)), cancellationToken)
            .ToLookup(row => row.Id, row => row.Value);

    [GeneratedRegex(@"(?<=['\w)])::[a-z][a-z0-9_ ]*(\(\d+(,\d+)?\))?(\[\])?")]
    private static partial Regex Cast();
}
