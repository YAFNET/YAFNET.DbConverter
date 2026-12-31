// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.MySql;

using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;

using YAF.DbConverter.Schema;
using YAF.DbConverter.Sql;

/// <summary>
/// Reads the tables of a MySQL or MariaDB database from information_schema.
/// </summary>
internal sealed partial class MySqlDefinitionReader(MySqlDatabase database, CancellationToken cancellationToken)
{
    private const string TablesSql =
        """
        SELECT TABLE_NAME, CAST(AUTO_INCREMENT AS SIGNED) FROM information_schema.TABLES
        WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE = 'BASE TABLE' ORDER BY TABLE_NAME
        """;

    private const string ColumnsSql =
        """
        SELECT TABLE_NAME, COLUMN_NAME, DATA_TYPE, COLUMN_TYPE, CAST(CHARACTER_MAXIMUM_LENGTH AS SIGNED),
               CAST(NUMERIC_PRECISION AS SIGNED), CAST(NUMERIC_SCALE AS SIGNED), CAST(DATETIME_PRECISION AS SIGNED),
               IS_NULLABLE = 'YES', EXTRA, COALESCE(GENERATION_EXPRESSION, '') <> '', COALESCE(COLLATION_NAME LIKE '%\_ci', 0),
               COLUMN_DEFAULT
        FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() ORDER BY TABLE_NAME, ORDINAL_POSITION
        """;

    private const string IndexesSql =
        """
        SELECT TABLE_NAME, INDEX_NAME, NON_UNIQUE = 0, COLUMN_NAME, COALESCE(COLLATION, 'A') = 'D', SUB_PART IS NOT NULL
        FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND INDEX_TYPE = 'BTREE'
        ORDER BY TABLE_NAME, INDEX_NAME, SEQ_IN_INDEX
        """;

    private const string ForeignKeysSql =
        """
        SELECT k.TABLE_NAME, k.CONSTRAINT_NAME, k.COLUMN_NAME, k.REFERENCED_TABLE_NAME, k.REFERENCED_COLUMN_NAME,
               r.DELETE_RULE, r.UPDATE_RULE
        FROM information_schema.KEY_COLUMN_USAGE k
        JOIN information_schema.REFERENTIAL_CONSTRAINTS r ON r.CONSTRAINT_SCHEMA = k.CONSTRAINT_SCHEMA
             AND r.TABLE_NAME = k.TABLE_NAME AND r.CONSTRAINT_NAME = k.CONSTRAINT_NAME
        WHERE k.TABLE_SCHEMA = DATABASE() AND k.REFERENCED_TABLE_SCHEMA = DATABASE()
        ORDER BY k.TABLE_NAME, k.CONSTRAINT_NAME, k.ORDINAL_POSITION
        """;

    private const string OtherObjectsSql =
        """
        SELECT CONCAT('View ', TABLE_NAME) AS name FROM information_schema.VIEWS WHERE TABLE_SCHEMA = DATABASE()
        UNION ALL SELECT CONCAT('Trigger ', TRIGGER_NAME) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE()
        UNION ALL SELECT CONCAT('Check constraint ', CONSTRAINT_NAME) FROM information_schema.TABLE_CONSTRAINTS
        WHERE TABLE_SCHEMA = DATABASE() AND CONSTRAINT_TYPE = 'CHECK'
        UNION ALL SELECT CONCAT(IF(ROUTINE_TYPE = 'FUNCTION', 'Function ', 'Stored procedure '), ROUTINE_NAME)
        FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = DATABASE()
        ORDER BY name
        """;

    private readonly bool isMariaDb = database.QueryValue<string>("SELECT VERSION()")
        .Contains("MariaDB", StringComparison.OrdinalIgnoreCase);

    public DatabaseDefinition Read()
    {
        if (!this.isMariaDb)
        {
            // MySQL would otherwise return a number of the last day.
            database.Run("SET SESSION information_schema_stats_expiry = 0");
        }

        var columns = this.ReadGroups(ColumnsSql, this.ReadColumn);
        var indexes = this.ReadGroups(
            IndexesSql,
            row => new
            {
                Name = row.GetString(1),
                IsUnique = row.GetInt64(2) == 1,
                Column = row.IsDBNull(3) ? null : row.GetString(3),
                IsDescending = row.GetInt64(4) == 1,
                IsPrefix = row.GetInt64(5) == 1
            });
        var foreignKeys = this.ReadGroups(
            ForeignKeysSql,
            row => new
            {
                Name = row.GetString(1),
                Column = row.GetString(2),
                ForeignTable = row.GetString(3),
                ForeignColumn = row.GetString(4),
                OnDelete = ExpressionParser.ParseAction(row.GetString(5)),
                OnUpdate = ExpressionParser.ParseAction(row.GetString(6))
            });

        var names = database.Query(
            TablesSql,
            row => (Name: row.GetString(0), Next: row.IsDBNull(1) ? (long?)null : row.GetInt64(1)),
            cancellationToken).ToList();

        var tables = names.ConvertAll(
            table => new TableDefinition(
                string.Empty,
                table.Name,
                [.. columns[table.Name].Select(column => this.FindGuid(table.Name, column))])
            {
                RowCount = database.Query(
                    $"SELECT count(*) FROM {Quote(table.Name)}",
                    row => row.GetInt64(0),
                    cancellationToken).Single(),
                LastIdentity = table.Next - 1,
                PrimaryKey =
                    [.. indexes[table.Name].Where(index => index.Name == "PRIMARY").Select(index => index.Column!)],
                Indexes =
                [
                    .. indexes[table.Name].Where(index => index.Name != "PRIMARY").GroupBy(index => index.Name)
                        // MySQL creates these itself for a foreign key.
                        .Where(group => foreignKeys[table.Name].All(key => key.Name != group.Key))
                        .Where(group => group.All(index => index.Column != null)).Select(group => new IndexDefinition(
                            group.Key,
                            [.. group.Select(index => new IndexColumn(index.Column!, index.IsDescending))],
                            group.First().IsUnique)
                        {
                            UnsupportedFilter = group.First().IsUnique && group.Any(index => index.IsPrefix)
                                ? "for the start of the text"
                                : null
                        })
                ],
                ForeignKeys =
                [
                    .. foreignKeys[table.Name].GroupBy(key => key.Name).Select(group => new ForeignKeyDefinition(
                        group.Key,
                        [.. group.Select(key => key.Column)],
                        string.Empty,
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

    private static string Quote(string name) => $"`{name.Replace("`", "``")}`";

    private static ColumnType GetColumnType(string dataType, string columnType) =>
        dataType switch
        {
            "tinyint" when columnType.StartsWith("tinyint(1)", StringComparison.Ordinal) => ColumnType.Boolean,
            "bit" when columnType == "bit(1)" => ColumnType.Boolean,
            "bigint" when columnType.Contains("unsigned") => ColumnType.Decimal,
            "tinyint" or "smallint" or "mediumint" or "int" or "bigint" or "year" or "bit" => ColumnType.Integer,
            "decimal" => ColumnType.Decimal,
            "float" or "double" => ColumnType.Double,
            "binary" or "varbinary" or "tinyblob" or "blob" or "mediumblob" or "longblob" => ColumnType.Binary,
            "datetime" or "timestamp" => ColumnType.DateTime,
            "date" => ColumnType.Date,
            "time" => ColumnType.Time,
            "uuid" => ColumnType.Guid,
            _ => ColumnType.String
        };

    private static int? GetInteger(DbDataReader row, int index) =>
        row.IsDBNull(index) ? null : (int)Math.Min(int.MaxValue, row.GetInt64(index));

    /// <summary>
    /// Replaces the escape sequences of a text with the notation other databases use.
    /// </summary>
    private static string Unescape(string text) =>
        EscapedCharacter().Replace(
            text,
            match => match.Groups[1].Value switch
            {
                "n" => "\n",
                "r" => "\r",
                "t" => "\t",
                "0" => "\0",
                "'" => "''",
                var other => other
            });

    private ColumnDefinition ReadColumn(DbDataReader row)
    {
        var dataType = row.GetString(2);
        var columnType = row.GetString(3);
        var type = GetColumnType(dataType, columnType);
        var length = GetInteger(row, 4);
        var extra = row.GetString(9);

        return new ColumnDefinition(row.GetString(1), type)
        {
            NativeType = dataType,
            Length = type switch
            {
                ColumnType.Integer => dataType switch
                {
                    "tinyint" or "year" => 2,
                    "smallint" => columnType.Contains("unsigned") ? 4 : 2,
                    "mediumint" => 4,
                    "int" => columnType.Contains("unsigned") ? 8 : 4,
                    _ => 8
                },

                // The length of these types is in bytes, the server checks it.
                ColumnType.String when dataType is "char" or "varchar" => length,
                ColumnType.Binary => length == int.MaxValue ? null : length,
                _ => null
            },
            Precision = type == ColumnType.Decimal ? GetInteger(row, 5) ?? 0 : 0,
            Scale = type == ColumnType.Decimal ? GetInteger(row, 6) ?? 0 : GetInteger(row, 7) ?? 0,
            IsNullable = row.GetInt64(8) == 1,
            IsIdentity = extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase),
            IsComputed = row.GetInt64(10) == 1,
            IgnoresCase = row.GetInt64(11) == 1,
            Default = row.IsDBNull(12) || row.GetInt64(10) == 1
                          ? null
                          : this.ParseDefault(
                              row.GetString(12),
                              type,
                              this.isMariaDb || extra.Contains("DEFAULT_GENERATED", StringComparison.OrdinalIgnoreCase))
        };
    }

    /// <summary>
    /// Parses a default value. MySQL returns constants without quotes, MariaDB always returns an expression.
    /// </summary>
    private DefaultValue? ParseDefault(string expression, ColumnType type, bool isExpression)
    {
        if (!isExpression)
        {
            return ExpressionParser.ParseConstant($"'{expression.Replace("'", "''")}'", expression, type);
        }

        // MySQL escapes the whole expression, for example _utf8mb4\'text\'.
        var text = this.isMariaDb ? expression : EscapedCharacter().Replace(expression, match => match.Groups[1].Value);
        text = Introducer().Replace(text, string.Empty);
        text = text.StartsWith('\'') ? Unescape(text) : ExpressionParser.StripParentheses(text);
        var function = text.ToLowerInvariant().Split('(')[0];

        return function switch
        {
            "null" => null,
            "current_timestamp" or "now" when type == ColumnType.DateTime => new DefaultValue.Now(),
            "utc_timestamp" when type == ColumnType.DateTime => new DefaultValue.UtcNow(),
            "uuid" when type is ColumnType.Guid or ColumnType.String => new DefaultValue.NewGuid(),
            _ => ExpressionParser.ParseConstant(text, expression, type)
        };
    }

    /// <summary>
    /// MySQL has no type for GUIDs, char(36) is used instead.
    /// </summary>
    private ColumnDefinition FindGuid(string table, ColumnDefinition column)
    {
        if (column is not { NativeType: "char", Length: 36 })
        {
            return column.Type != ColumnType.Guid && column.Default is DefaultValue.NewGuid
                       ? column with { Default = new DefaultValue.Unsupported("uuid()") }
                       : column;
        }

        var name = Quote(column.Name);
        var others = database.QueryValue<long>(
            string.Create(
                CultureInfo.InvariantCulture,
                $"SELECT count(*) FROM {Quote(table)} WHERE {name} NOT REGEXP '^[0-9A-Fa-f]{{8}}-([0-9A-Fa-f]{{4}}-){{3}}[0-9A-Fa-f]{{12}}$'"));

        return others == 0 ? column with { Type = ColumnType.Guid } : column;
    }

    private ILookup<string, T> ReadGroups<T>(string sql, Func<DbDataReader, T> read) =>
        database.Query(sql, row => (Name: row.GetString(0), Value: read(row)), cancellationToken)
            .ToLookup(row => row.Name, row => row.Value);

    [GeneratedRegex(@"\\(.)", RegexOptions.Singleline)]
    private static partial Regex EscapedCharacter();

    [GeneratedRegex("^_[a-z0-9]+(?=')")]
    private static partial Regex Introducer();
}
