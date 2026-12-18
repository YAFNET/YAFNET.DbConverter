// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.SqlServer;

using System.Globalization;
using System.Text.RegularExpressions;

using YAF.DbConverter.Schema;

/// <summary>
/// Translates the types and expressions of SQL Server.
/// </summary>
internal static partial class SqlServerTypes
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
    /// Gets the maximum length from max_length of sys.columns, which is in bytes.
    /// </summary>
    public static int? GetLength(string nativeType, short maxLength) =>
        nativeType switch
        {
            _ when maxLength < 0 => null,
            "nchar" or "nvarchar" => maxLength / 2,
            "char" or "varchar" or "binary" or "varbinary" => maxLength,
            _ => null
        };

    public static DefaultValue ParseDefault(string expression, ColumnType type)
    {
        var text = StripParentheses(expression);

        switch (text.ToLowerInvariant())
        {
            case "getdate()" or "sysdatetime()" when type == ColumnType.DateTime:
                return new DefaultValue.Now();
            case "getutcdate()" or "sysutcdatetime()" when type == ColumnType.DateTime:
                return new DefaultValue.UtcNow();
            case "newid()" or "newsequentialid()" when type == ColumnType.Guid:
                return new DefaultValue.NewGuid();
        }

        if (StringLiteral().Match(text) is { Success: true } match)
        {
            text = match.Groups[1].Value.Replace("''", "'");
        }
        else if (!NumberLiteral().IsMatch(text) && !BinaryLiteral().IsMatch(text))
        {
            return new DefaultValue.Unsupported(expression);
        }

        return ParseConstant(text, type) is { } value
                   ? new DefaultValue.Constant(value)
                   : new DefaultValue.Unsupported(expression);
    }

    /// <summary>
    /// Adds the filter of an index. Only "is not null" is understood, as it is needed for nullable unique columns.
    /// </summary>
    public static IndexDefinition AddFilter(IndexDefinition index, string? filter)
    {
        if (filter == null)
        {
            return index;
        }

        var conditions = StripParentheses(filter).Split(" AND ").Select(part => NotNullCondition().Match(part)).ToList();

        return conditions.TrueForAll(match => match.Success)
                   ? index with
                     {
                         NotNullColumns = conditions.Select(match => match.Groups[1].Value.Replace("]]", "]")).ToList()
                     }
                   : index with { UnsupportedFilter = filter };
    }

    private static object? ParseConstant(string text, ColumnType type)
    {
        var culture = CultureInfo.InvariantCulture;

        switch (type)
        {
            case ColumnType.Boolean:
                return decimal.TryParse(text, NumberStyles.Float, culture, out var bit) ? bit != 0 : null;
            case ColumnType.Integer:
                return decimal.TryParse(text, NumberStyles.Float, culture, out var number)
                       && number is >= long.MinValue and <= long.MaxValue
                           ? (long)number
                           : null;
            case ColumnType.Decimal:
                return decimal.TryParse(text, NumberStyles.Float, culture, out var value) ? value : null;
            case ColumnType.Double:
                return double.TryParse(text, NumberStyles.Float, culture, out var real) ? real : null;
            case ColumnType.String:
                return text;
            case ColumnType.Binary when BinaryLiteral().IsMatch(text) && text.Length % 2 == 0:
                return Convert.FromHexString(text.AsSpan(2));
            case ColumnType.Guid:
                return Guid.TryParse(text, out var guid) ? guid : null;
            case ColumnType.DateTime or ColumnType.Date:
                return DateTime.TryParseExact(
                           text,
                           ["yyyyMMdd", "yyyy-MM-dd", "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-ddTHH:mm:ss.FFFFFFF"],
                           culture,
                           DateTimeStyles.None,
                           out var date)
                           ? date
                           : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// Removes the parentheses around an expression, as SQL Server stores for example ((1)).
    /// </summary>
    private static string StripParentheses(string expression)
    {
        var text = expression.Trim();
        while (text.StartsWith('(') && FindEnd(text) == text.Length - 1)
        {
            text = text[1..^1].Trim();
        }

        return text;
    }

    /// <summary>
    /// Finds the parenthesis that closes the first one.
    /// </summary>
    private static int FindEnd(string text)
    {
        var depth = 0;
        var end = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (end != '\0')
            {
                end = c == end ? '\0' : end;
            }
            else if (c is '\'' or '[')
            {
                end = c == '[' ? ']' : c;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && --depth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    [GeneratedRegex(@"^N?'((?:[^']|'')*)'$", RegexOptions.Singleline)]
    private static partial Regex StringLiteral();

    [GeneratedRegex(@"^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?$")]
    private static partial Regex NumberLiteral();

    [GeneratedRegex("^0x[0-9a-fA-F]*$")]
    private static partial Regex BinaryLiteral();

    [GeneratedRegex(@"^\(*\[((?:[^\]]|\]\])+)\] IS NOT NULL\)*$")]
    private static partial Regex NotNullCondition();
}
