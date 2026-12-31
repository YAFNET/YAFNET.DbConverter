// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.MySql;

using System.Globalization;
using System.Text;

using YAF.DbConverter.Schema;
using YAF.DbConverter.Sql;

internal sealed class MySqlDialect : ScriptDialect
{
    /// <summary>
    /// The length of text columns that can be in an index completely, 3072 bytes.
    /// </summary>
    private const int MaxKeyLength = 768;

    private const int ShortTextLength = 255;

    /// <summary>
    /// The default setting of MariaDB, the one of MySQL is higher.
    /// </summary>
    private const int UsualMaxPacket = 16 * 1024 * 1024;

    public override int MaxNameLength => 64;

    public override int DateDigits => 6;

    public override string Quote(string name) => $"`{name.Replace("`", "``")}`";

    public override string GetNativeType(ColumnDefinition column, bool isKey) =>
        column.Type switch
        {
            ColumnType.Boolean => "tinyint(1)",
            ColumnType.Integer => column.Length switch
            {
                1 or 2 => "smallint",
                4 => "int",
                _ => "bigint"
            },
            ColumnType.Decimal when column.Precision is > 0 and <= 65 && column.Scale <= 30 =>
                $"decimal({column.Precision},{column.Scale})",
            ColumnType.Decimal => "decimal(65,10)",
            ColumnType.Double => "double",
            ColumnType.String => this.GetTextType(column, isKey),
            ColumnType.Binary when isKey => "varbinary(767)",
            ColumnType.Binary => "longblob",
            ColumnType.DateTime => "datetime(6)",
            ColumnType.Date => "date",
            ColumnType.Time => "time(6)",
            ColumnType.DateTimeOffset => "varchar(40)",
            ColumnType.Guid => "char(36)",
            _ => "longtext CHARACTER SET utf8mb4 COLLATE utf8mb4_bin"
        };

    /// <summary>
    /// The numbered column must be the first of an index.
    /// </summary>
    public override bool CanNumber(TableDefinition table, ColumnDefinition column) =>
        table.PrimaryKey.FirstOrDefault() == column.Name;

    public override string GetIdentityDefinition(string nativeType) => $"{nativeType} NOT NULL AUTO_INCREMENT";

    public override string? GetDefault(DefaultValue value, ColumnDefinition column) =>
        value switch
        {
            DefaultValue.Now => "CURRENT_TIMESTAMP(6)",
            DefaultValue.UtcNow => "(UTC_TIMESTAMP(6))",
            DefaultValue.NewGuid => "(UUID())",
            DefaultValue.Constant { Value: byte[] bytes } => $"(x'{Convert.ToHexString(bytes)}')",
            DefaultValue.Constant { Value: string text } => $"('{text.Replace("\\", "\\\\").Replace("'", "''")}')",
            DefaultValue.Constant constant => $"'{Values.ToText(constant.Value)}'",
            _ => null
        };

    /// <summary>
    /// Only the start of long texts can be in an index.
    /// </summary>
    public override string GetIndexColumn(IndexColumn column, string nativeType) =>
        $"{this.Quote(column.Name)}{(IsLong(nativeType) ? $"({ShortTextLength})" : string.Empty)}{(column.IsDescending ? " DESC" : string.Empty)}";

    public override IndexDefinition Adapt(IndexDefinition index, TableDefinition table)
    {
        // There are no conditions, but rows with null in one of the columns never violate a unique index.
        var hasSameMeaning = index.NotNullColumns.All(name => index.Columns.Any(column => column.Name == name));
        var hasLongColumn = index.Columns.Any(column => IsLong(table.FindColumn(column.Name)!.NativeType));

        return index with { NotNullColumns = [], IsUnique = index.IsUnique && hasSameMeaning && !hasLongColumn };
    }

    public override void AppendLiteral(StringBuilder sql, object? value)
    {
        switch (value)
        {
            case null:
                sql.Append("NULL");
                break;
            case byte[] bytes:
                sql.Append("x'").Append(Convert.ToHexString(bytes)).Append('\'');
                break;
            case double number:
                sql.Append(number.ToString("E16", CultureInfo.InvariantCulture));
                break;
            case bool or byte or short or int or long or decimal:
                sql.Append(Values.ToText(value));
                break;
            default:
                sql.Append('\'');
                foreach (var c in Values.ToText(value))
                {
                    // The last one ends a file for some programs on Windows.
                    _ = c switch
                    {
                        '\\' or '\'' => sql.Append('\\').Append(c),
                        '\0' => sql.Append("\\0"),
                        '\n' => sql.Append("\\n"),
                        '\r' => sql.Append("\\r"),
                        '\x1a' => sql.Append("\\Z"),
                        _ => sql.Append(c)
                    };
                }

                sql.Append('\'');
                break;
        }
    }

    /// <summary>
    /// A value that is too low is corrected by the server.
    /// </summary>
    public override string GetNumbering(string table, string column, long next) =>
        $"ALTER TABLE {this.Quote(table)} AUTO_INCREMENT = {next}";

    public override string GetScriptStart(string fileName) =>
        $"""
         -- Run this script in a new, empty database:
         -- mysql --default-character-set=utf8mb4 --max-allowed-packet=1G -u root -p yafnet < "{fileName}"

         SET NAMES utf8mb4;
         SET @old_sql_mode = @@sql_mode, @old_foreign_key_checks = @@foreign_key_checks;
         SET sql_mode = 'STRICT_ALL_TABLES,NO_AUTO_VALUE_ON_ZERO,NO_ENGINE_SUBSTITUTION', foreign_key_checks = 0;
         """;

    public override string GetScriptEnd() =>
        "SET sql_mode = @old_sql_mode, foreign_key_checks = @old_foreign_key_checks;";

    public override string? GetLengthWarning(long longestStatement) =>
        longestStatement > UsualMaxPacket
            ? $"The script contains large files. The setting max_allowed_packet of the server must be at least {(longestStatement / 1024 / 1024) + 1} MB"
            : null;

    private static bool IsLong(string nativeType) => nativeType.StartsWith("long", StringComparison.Ordinal);

    private string GetTextType(ColumnDefinition column, bool isKey)
    {
        var collation = column.IgnoresCase || this.IsForum ? "utf8mb4_unicode_ci" : "utf8mb4_bin";

        // Longer columns would soon exceed the maximum size of a row, 65535 bytes.
        var maxLength = isKey ? MaxKeyLength : ShortTextLength;
        var type = isKey ? $"varchar({ShortTextLength})" : "longtext";
        if (column.Length > 0 && column.Length <= maxLength)
        {
            type = $"varchar({column.Length})";
        }

        return $"{type} CHARACTER SET utf8mb4 COLLATE {collation}";
    }
}
