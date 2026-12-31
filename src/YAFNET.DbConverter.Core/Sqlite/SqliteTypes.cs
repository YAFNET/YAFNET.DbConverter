// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sqlite;

using YAF.DbConverter.Schema;

/// <summary>
/// Translates the types of columns. SQLite itself only derives a preferred storage type from them.
/// </summary>
internal static class SqliteTypes
{
    /// <summary>The type that YAF uses for dates, and for nothing else.</summary>
    public const string ForumDate = "VARCHAR(8000)";

    public static string GetNativeType(ColumnDefinition column) =>
        column.Type switch
        {
            ColumnType.Boolean => "BOOLEAN",
            ColumnType.Integer => "INTEGER",
            ColumnType.Decimal => $"DECIMAL({column.Precision},{column.Scale})",
            ColumnType.Double => "DOUBLE",
            ColumnType.String when column.Length != null => $"NVARCHAR({column.Length})",
            ColumnType.String => "TEXT",
            ColumnType.Binary => "BLOB",
            ColumnType.DateTime => "DATETIME",
            ColumnType.Date => "DATE",
            ColumnType.Time => "TIME",
            ColumnType.DateTimeOffset => "TEXT",
            ColumnType.Guid => "GUID",
            _ => string.Empty
        };

    /// <summary>
    /// Follows the rules of SQLite for the types it does not know.
    /// </summary>
    public static ColumnType GetColumnType(string nativeType)
    {
        var type = nativeType.ToUpperInvariant();

        return type switch
        {
            "" => ColumnType.Any,
            "BOOLEAN" or "BOOL" or "BIT" => ColumnType.Boolean,
            "DATETIME" or "TIMESTAMP" => ColumnType.DateTime,
            "DATE" => ColumnType.Date,
            "TIME" => ColumnType.Time,
            "GUID" or "UUID" or "UNIQUEIDENTIFIER" => ColumnType.Guid,
            _ when type.Contains("INT") => ColumnType.Integer,
            _ when type.Contains("CHAR") || type.Contains("CLOB") || type.Contains("TEXT") => ColumnType.String,
            _ when type.Contains("BLOB") || type.Contains("BINARY") => ColumnType.Binary,
            _ when type.Contains("REAL") || type.Contains("FLOA") || type.Contains("DOUB") => ColumnType.Double,
            _ => ColumnType.Decimal
        };
    }
}
