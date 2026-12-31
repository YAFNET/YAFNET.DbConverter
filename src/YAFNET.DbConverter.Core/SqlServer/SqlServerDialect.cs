// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.SqlServer;

using System.Globalization;

using YAF.DbConverter.Schema;
using YAF.DbConverter.Sql;

internal sealed class SqlServerDialect : SqlDialect
{
    private const int MaxKeyLength = 450;

    public override int MaxNameLength => 128;

    public override string Quote(string name) => $"[{name.Replace("]", "]]")}]";

    public override string GetNativeType(ColumnDefinition column, bool isKey) =>
        column.Type switch
        {
            ColumnType.Boolean => "bit",
            ColumnType.Integer => column.Length switch
            {
                1 => "tinyint",
                2 => "smallint",
                4 => "int",
                _ => "bigint"
            },
            ColumnType.Decimal when column.Precision is > 0 and <= 38 && column.Scale <= column.Precision =>
                $"decimal({column.Precision},{column.Scale})",
            ColumnType.Decimal => "decimal(38,10)",
            ColumnType.Double => "float",
            ColumnType.String => this.GetTextType(column, isKey),
            ColumnType.Binary when isKey => "varbinary(900)",
            ColumnType.Binary => column.Length is > 0 and <= 8000 ? $"varbinary({column.Length})" : "varbinary(max)",
            ColumnType.DateTime => this.IsForum ? "datetime" : "datetime2",
            ColumnType.Date => "date",
            ColumnType.Time => "time",
            ColumnType.DateTimeOffset => "datetimeoffset",
            ColumnType.Guid => "uniqueidentifier",
            _ => "sql_variant"
        };

    public override string GetIdentityDefinition(string nativeType) => $"{nativeType} IDENTITY(1,1) NOT NULL";

    public override string? GetDefault(DefaultValue value, ColumnDefinition column) =>
        value switch
        {
            DefaultValue.Now => "sysdatetime()",
            DefaultValue.UtcNow => "sysutcdatetime()",
            DefaultValue.NewGuid => "newid()",
            DefaultValue.Constant { Value: byte[] bytes } => $"0x{Convert.ToHexString(bytes)}",
            DefaultValue.Constant { Value: double or decimal or long or int or short or byte or bool } constant =>
                string.Create(CultureInfo.InvariantCulture, $"{Values.ToText(constant.Value)}"),
            DefaultValue.Constant constant => $"N'{Values.ToText(constant.Value).Replace("'", "''")}'",
            _ => null
        };

    public override IndexDefinition? Adapt(IndexDefinition index, TableDefinition table)
    {
        var columns = index.Columns.Select(column => table.FindColumn(column.Name)!).ToList();
        if (columns.Exists(column => column.NativeType.Contains("(max)")))
        {
            return null;
        }

        // SQL Server allows only one null in a unique index, all other databases any number of them.
        var nullable = columns.Where(column => column.IsNullable).Select(column => column.Name)
            .Except(index.NotNullColumns);
        return index.IsUnique ? index with { NotNullColumns = [.. index.NotNullColumns, .. nullable] } : index;
    }

    private string GetTextType(ColumnDefinition column, bool isKey)
    {
        var length = isKey ? $"{MaxKeyLength}" : "max";
        if (column.Length is > 0 and <= 4000)
        {
            length = $"{column.Length}";
        }

        return column.IgnoresCase || this.IsForum ? $"nvarchar({length})" : $"nvarchar({length}) COLLATE Latin1_General_100_CS_AS";
    }
}
