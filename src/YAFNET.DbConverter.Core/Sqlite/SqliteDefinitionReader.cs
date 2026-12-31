// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sqlite;

using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;

using YAF.DbConverter.Schema;
using YAF.DbConverter.Sql;

/// <summary>
/// Reads the tables of a SQLite database.
/// </summary>
internal sealed partial class SqliteDefinitionReader(SqliteDatabase database, CancellationToken cancellationToken)
{
    public DatabaseDefinition Read()
    {
        var objects = database.Query(
            "SELECT type, name, sql FROM sqlite_master WHERE name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name",
            row => (Type: row.GetString(0), Name: row.GetString(1), Sql: row.GetString(2)),
            cancellationToken).ToList();

        var hasSequences = database.QueryValue<long>("SELECT count(*) FROM sqlite_master WHERE name = 'sqlite_sequence'") > 0;
        var sequences = hasSequences
                            ? database.Query(
                                    "SELECT name, max(seq) FROM sqlite_sequence GROUP BY name",
                                    row => (Name: row.GetString(0), Value: row.GetInt64(1)))
                                .ToDictionary(row => row.Name, row => row.Value)
                            : [];

        var tables = objects.Where(item => item.Type == "table").Select(item => this.ReadTable(item.Name, item.Sql, sequences))
            .ToList();

        tables = tables.ConvertAll(table => table with { ForeignKeys = this.ReadForeignKeys(table, tables) });

        if (YafForum.Find(new DatabaseDefinition(tables)) is { } forum)
        {
            var numbered = objects.Where(item => item.Sql.Contains("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Name).ToHashSet();
            tables = tables.ConvertAll(
                table => forum.Contains(table) ? SetForumTypes(table, numbered.Contains(table.Name)) : table);
        }

        return new DatabaseDefinition(tables)
        {
            OtherObjects =
            [
                .. objects.Where(item => item.Type is "view" or "trigger")
                    .Select(item => $"{(item.Type == "view" ? "View" : "Trigger")} {item.Name}")
            ]
        };
    }

    private static string QuoteText(string text) => $"'{text.Replace("'", "''")}'";

    /// <summary>
    /// SQLite has fewer types, so other databases would get different ones than YAF uses there.
    /// </summary>
    private static TableDefinition SetForumTypes(TableDefinition table, bool isNumbered)
    {
        return table with { Columns = [.. table.Columns.Select(SetType)] };

        ColumnDefinition SetType(ColumnDefinition column) =>
            column switch
            {
                { NativeType: SqliteTypes.ForumDate } => column with { Type = ColumnType.DateTime, Length = null },
                { Type: ColumnType.Integer } when YafForum.IsBoolean(column.Name) => column with
                {
                    Type = ColumnType.Boolean,
                    Default = column.Default is DefaultValue.Constant constant
                                  ? new DefaultValue.Constant(Values.Convert(constant.Value, ColumnType.Boolean)!)
                                  : column.Default
                },
                { Type: ColumnType.Integer } => column with { Length = 4, IsIdentity = column.IsIdentity && isNumbered },
                _ => column
            };
    }

    private TableDefinition ReadTable(string name, string sql, Dictionary<string, long> sequences)
    {
        var columns = database.Query(
            $"SELECT name, type, \"notnull\", dflt_value, pk, hidden FROM pragma_table_xinfo({QuoteText(name)}) ORDER BY cid",
            row => (Definition: ReadColumn(row, sql), KeyPosition: row.GetInt32(4))).ToList();
        var key = columns.Where(column => column.KeyPosition > 0).OrderBy(column => column.KeyPosition)
            .Select(column => column.Definition).ToList();

        // Such a column is the number of the row, also without AUTOINCREMENT.
        var rowId = key is [{ NativeType: "INTEGER" } single] ? single : null;

        return new TableDefinition(
            string.Empty,
            name,
            [
                .. columns.Select(column => column.Definition == rowId
                    ? rowId with { IsIdentity = true, IsNullable = false }
                    : this.FindGuid(name, column.Definition))
            ])
        {
            PrimaryKey = [.. key.Select(column => column.Name)],
            Indexes = this.ReadIndexes(name),
            RowCount = database.QueryValue<long>($"SELECT count(*) FROM \"{name.Replace("\"", "\"\"")}\""),
            LastIdentity = sequences.TryGetValue(name, out var last) ? last : null
        };
    }

    private static ColumnDefinition ReadColumn(DbDataReader row, string sql)
    {
        var nativeType = row.GetString(1).ToUpperInvariant();
        var type = SqliteTypes.GetColumnType(nativeType);
        var size = Size().Match(nativeType);
        var first = size.Success ? int.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture) : 0;

        return new ColumnDefinition(row.GetString(0), type)
        {
            NativeType = nativeType,
            Length = type is ColumnType.String or ColumnType.Binary && first > 0 ? first : null,
            Precision = type == ColumnType.Decimal ? first : 0,
            Scale = type == ColumnType.Decimal && size.Groups[2].Success
                        ? int.Parse(size.Groups[2].Value, CultureInfo.InvariantCulture)
                        : 0,
            IsNullable = row.GetInt32(2) == 0 && row.GetInt32(4) == 0,
            IsComputed = row.GetInt32(5) > 1,
            IgnoresCase = type == ColumnType.String && Regex.IsMatch(
                              sql,
                              $"""["\[`]?{Regex.Escape(row.GetString(0))}["\]`]?\s+\w[^,]*COLLATE\s+["\[`]?NOCASE""",
                              RegexOptions.IgnoreCase | RegexOptions.NonBacktracking),
            Default = row.IsDBNull(3) ? null : ParseDefault(row.GetString(3), type)
        };
    }

    private static DefaultValue? ParseDefault(string expression, ColumnType type)
    {
        var text = ExpressionParser.StripParentheses(expression);

        return text.ToUpperInvariant() switch
        {
            "NULL" => null,
            "CURRENT_TIMESTAMP" when type == ColumnType.DateTime => new DefaultValue.UtcNow(),
            "RANDOMBLOB(16)" when type == ColumnType.Guid => new DefaultValue.NewGuid(),
            "TRUE" => ExpressionParser.ParseConstant("1", expression, type),
            "FALSE" => ExpressionParser.ParseConstant("0", expression, type),
            _ => ExpressionParser.ParseConstant(text, expression, type)
        };
    }

    /// <summary>
    /// YAF and other .NET programs store GUIDs as 16 bytes in a column of the type CHAR(36).
    /// </summary>
    private ColumnDefinition FindGuid(string table, ColumnDefinition column)
    {
        if (column is not { Type: ColumnType.String, Length: 36 })
        {
            return column;
        }

        var name = $"\"{column.Name.Replace("\"", "\"\"")}\"";
        var (All, Guids) = database.Query(
            $"SELECT count(*), count(CASE WHEN typeof({name}) = 'blob' AND length({name}) = 16 THEN 1 END) FROM \"{table.Replace("\"", "\"\"")}\" WHERE {name} IS NOT NULL",
            row => (All: row.GetInt64(0), Guids: row.GetInt64(1))).Single();

        return All > 0 && All == Guids ? column with { Type = ColumnType.Guid } : column;
    }

    private List<IndexDefinition> ReadIndexes(string table)
    {
        var indexes = database.Query(
            $"SELECT l.name, l.\"unique\", l.origin, m.sql FROM pragma_index_list({QuoteText(table)}) l LEFT JOIN sqlite_master m ON m.name = l.name WHERE l.origin <> 'pk' ORDER BY l.seq DESC",
            row => (Name: row.GetString(0), IsUnique: row.GetInt32(1) == 1, Origin: row.GetString(2), Sql: row.IsDBNull(3) ? null : row.GetString(3)))
            .ToList();

        var result = new List<IndexDefinition>();
        foreach (var (name, isUnique, origin, sql) in indexes)
        {
            var columns = database.Query(
                $"SELECT name, \"desc\" FROM pragma_index_xinfo({QuoteText(name)}) WHERE key = 1 ORDER BY seqno",
                row => (Name: row.IsDBNull(0) ? null : row.GetString(0), IsDescending: row.GetInt32(1) == 1)).ToList();

            // An index can also contain expressions, which have no name.
            if (columns.TrueForAll(column => column.Name != null))
            {
                var index = new IndexDefinition(
                    origin == "u" ? $"UC_{table}_{string.Join('_', columns.Select(column => column.Name))}" : name,
                    columns.ConvertAll(column => new IndexColumn(column.Name!, column.IsDescending)),
                    isUnique);
                var filter = sql == null ? null : Where().Match(sql);
                result.Add(IndexFilter.Apply(index, filter is { Success: true } ? filter.Groups[1].Value : null));
            }
        }

        return result;
    }

    private List<ForeignKeyDefinition> ReadForeignKeys(TableDefinition table, List<TableDefinition> tables)
    {
        var rows = database.Query(
            $"SELECT id, \"table\", \"from\", \"to\", on_delete, on_update FROM pragma_foreign_key_list({QuoteText(table.Name)}) ORDER BY id, seq",
            row => new
            {
                Id = row.GetInt32(0),
                Parent = row.GetString(1),
                Column = row.GetString(2),
                ForeignColumn = row.IsDBNull(3) ? null : row.GetString(3),
                OnDelete = row.GetString(4),
                OnUpdate = row.GetString(5)
            }).ToList();

        return
        [
            .. rows.GroupBy(row => row.Id).Select(group =>
            {
                var first = group.First();
                var parent = tables.Find(other => other.Name.Equals(first.Parent, StringComparison.OrdinalIgnoreCase));
                return new ForeignKeyDefinition(
                    $"FK_{table.Name}_{first.Parent}_{first.Column}",
                    [.. group.Select(row => row.Column)],
                    string.Empty,
                    parent?.Name ?? first.Parent,
                    first.ForeignColumn == null && parent != null
                        ? parent.PrimaryKey
                        : [.. group.Select(row => row.ForeignColumn!)])
                {
                    OnDelete = ExpressionParser.ParseAction(first.OnDelete),
                    OnUpdate = ExpressionParser.ParseAction(first.OnUpdate)
                };
            })
        ];
    }

    [GeneratedRegex(@"\(\s*(\d+)\s*(?:,\s*(\d+)\s*)?\)")]
    private static partial Regex Size();

    [GeneratedRegex(@"\)\s*WHERE\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Where();
}
