// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.SqlServer;

using YAF.DbConverter.Schema;
using YAF.DbConverter.Sql;

/// <summary>
/// Translates the types and expressions of SQL Server.
/// </summary>
internal static class SqlServerTypes
{
    public static ColumnType GetColumnType(string nativeType) =>
        nativeType switch
        {
            "bit" => ColumnType.Boolean,
            "tinyint" or "smallint" or "int" or "bigint" => ColumnType.Integer,
            "decimal" or "numeric" or "money" or "smallmoney" => ColumnType.Decimal,
            "real" or "float" => ColumnType.Double,
            "binary" or "varbinary" or "image" or "timestamp" => ColumnType.Binary,
            "datetime" or "datetime2" or "smalldatetime" => ColumnType.DateTime,
            "date" => ColumnType.Date,
            "time" => ColumnType.Time,
            "datetimeoffset" => ColumnType.DateTimeOffset,
            "uniqueidentifier" => ColumnType.Guid,
            "sql_variant" => ColumnType.Any,
            _ => ColumnType.String
        };

    public static bool IsText(string nativeType) =>
        nativeType is "char" or "varchar" or "text" or "nchar" or "nvarchar" or "ntext";

    /// <summary>
    /// Gets the length from max_length of sys.columns, which is in bytes.
    /// </summary>
    public static int? GetLength(string nativeType, short maxLength) =>
        nativeType switch
        {
            _ when maxLength < 0 => null,
            "nchar" or "nvarchar" => maxLength / 2,
            "char" or "varchar" or "binary" or "varbinary" => maxLength,
            "tinyint" or "smallint" or "int" or "bigint" => maxLength,
            _ => null
        };

    public static DefaultValue? ParseDefault(string expression, ColumnType type)
    {
        var text = ExpressionParser.StripParentheses(expression);

        return text.ToLowerInvariant() switch
        {
            "null" => null,
            "getdate()" or "sysdatetime()" when type == ColumnType.DateTime => new DefaultValue.Now(),
            "getutcdate()" or "sysutcdatetime()" when type == ColumnType.DateTime => new DefaultValue.UtcNow(),
            "newid()" or "newsequentialid()" when type == ColumnType.Guid => new DefaultValue.NewGuid(),
            _ => ExpressionParser.ParseConstant(text, expression, type)
        };
    }
}
