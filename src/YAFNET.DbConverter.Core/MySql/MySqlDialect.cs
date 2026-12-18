// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.MySql;

using YAF.DbConverter.Schema;
using YAF.DbConverter.Sql;

internal sealed class MySqlDialect : SqlDialect
{
    /// <summary>
    /// The length of text columns that can be in an index completely, 3072 bytes.
    /// </summary>
    private const int MaxKeyLength = 768;

    private const int ShortTextLength = 255;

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
            ColumnType.String => GetTextType(column, isKey),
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

    public override string? GetDefault(DefaultValue value, ColumnDefinition column, bool datesAreUtc) =>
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

    private static bool IsLong(string nativeType) => nativeType.StartsWith("long", StringComparison.Ordinal);

    private static string GetTextType(ColumnDefinition column, bool isKey)
    {
        var collation = column.IgnoresCase ? "utf8mb4_unicode_ci" : "utf8mb4_bin";

        // Longer columns would soon exceed the maximum size of a row, 65535 bytes.
        var maxLength = isKey ? MaxKeyLength : ShortTextLength;
        var type = column.Length > 0 && column.Length <= maxLength ? $"varchar({column.Length})"
                   : isKey ? $"varchar({ShortTextLength})" : "longtext";

        return $"{type} CHARACTER SET utf8mb4 COLLATE {collation}";
    }
}
