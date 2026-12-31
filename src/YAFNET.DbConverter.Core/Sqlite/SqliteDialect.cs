// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sqlite;

using YAF.DbConverter.Schema;
using YAF.DbConverter.Sql;

internal sealed class SqliteDialect : SqlDialect
{
    public override int MaxNameLength => 1000;

    public override bool HasInlineForeignKeys => true;

    public override bool IsIdentityPrimaryKey => true;

    public override string Quote(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

    /// <summary>
    /// Names that start with sqlite_ are reserved.
    /// </summary>
    public override string GetTableName(string name) =>
        name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase) ? $"_{name}" : name;

    public override string GetNativeType(ColumnDefinition column, bool isKey)
    {
        if (this.IsForum)
        {
            return GetForumType(column);
        }

        var type = SqliteTypes.GetNativeType(column);
        return column is { IgnoresCase: true, Type: ColumnType.String } ? $"{type} COLLATE NOCASE" : type;
    }

    /// <summary>
    /// SQLite can only number the rows of a table if the column is the whole primary key.
    /// </summary>
    public override bool CanNumber(TableDefinition table, ColumnDefinition column) =>
        table.PrimaryKey is [var key] && key == column.Name;

    public override string GetIdentityDefinition(string nativeType) => "INTEGER PRIMARY KEY AUTOINCREMENT NOT NULL";

    public override string? GetDefault(DefaultValue value, ColumnDefinition column) =>
        SqliteValues.GetDefault(value, column.Type, this.IsForum);

    private static string GetForumType(ColumnDefinition column) =>
        column.Type switch
        {
            ColumnType.Boolean => "INTEGER",
            ColumnType.DateTime => SqliteTypes.ForumDate,
            ColumnType.Guid => "CHAR(36)",
            _ => SqliteTypes.GetNativeType(column)
        };
}
