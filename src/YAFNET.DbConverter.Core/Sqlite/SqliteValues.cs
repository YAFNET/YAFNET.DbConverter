// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sqlite;

using System.Globalization;

using YAF.DbConverter.Schema;

/// <summary>
/// Converts values to the types SQLite can store: long, double, string and byte[].
/// </summary>
internal static class SqliteValues
{
    private const string TimeFormat = "HH:mm:ss.FFFFFFF";

    private const string DateTimeFormat = "yyyy-MM-dd " + TimeFormat;

    /// <summary>
    /// Converts a value.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <param name="type">The type of the column in the source.</param>
    /// <param name="datesAreUtc">Whether dates get the suffix Z, without it YAF reads them as local time.</param>
    /// <param name="isRounded">Set to true if the value can't be stored exactly, unchanged otherwise.</param>
    public static object Convert(object? value, ColumnType type, bool datesAreUtc, ref bool isRounded)
    {
        var culture = CultureInfo.InvariantCulture;

        switch (value)
        {
            case null:
                return DBNull.Value;
            case bool flag:
                return flag ? 1L : 0L;
            case byte or short or int or long:
                return System.Convert.ToInt64(value, culture);
            case float number:
                // The text has the digits the number was entered with, a cast would add more.
                return double.Parse(number.ToString("R", culture), culture);
            case decimal number:
                return ConvertDecimal(number, ref isRounded);
            case string number when type == ColumnType.Decimal:
                isRounded = true;
                return double.Parse(number, culture);
            case DateTime date when type == ColumnType.Date:
                return date.ToString("yyyy-MM-dd", culture);
            case DateTime date:
                return date.ToString(DateTimeFormat, culture) + (datesAreUtc ? "Z" : string.Empty);
            case DateTimeOffset date:
                return date.ToString(DateTimeFormat + "zzz", culture);
            case TimeSpan time:
                return TimeOnly.FromTimeSpan(time).ToString(TimeFormat, culture);
            case Guid guid:
                // The .NET providers for SQLite, and so YAF, store 16 bytes regardless of the type of the column.
                return guid.ToByteArray();
            case double or string or byte[]:
                return value;
            default:
                throw new NotSupportedException($"Values of the type {value.GetType().Name} are not supported.");
        }
    }

    /// <summary>
    /// Gets a default value as SQL expression, null if it is not possible.
    /// </summary>
    public static string? GetDefault(DefaultValue value, ColumnType type, bool datesAreUtc)
    {
        const string Now = "strftime('%Y-%m-%d %H:%M:%f','now'";

        switch (value)
        {
            case DefaultValue.Now or DefaultValue.UtcNow when datesAreUtc:
                return $"({Now})||'Z')";
            case DefaultValue.Now:
                return $"({Now},'localtime'))";
            case DefaultValue.UtcNow:
                return $"({Now}))";
            case DefaultValue.NewGuid:
                return "(randomblob(16))";
            case DefaultValue.Constant constant:
                var isRounded = false;
                return Convert(constant.Value, type, datesAreUtc, ref isRounded) switch
                {
                    string text => $"'{text.Replace("'", "''")}'",
                    byte[] bytes => $"x'{System.Convert.ToHexString(bytes)}'",
                    double number => number.ToString("R", CultureInfo.InvariantCulture),
                    long number => number.ToString(CultureInfo.InvariantCulture),
                    _ => null
                };
            default:
                return null;
        }
    }

    private static object ConvertDecimal(decimal number, ref bool isRounded)
    {
        if (number is >= long.MinValue and <= long.MaxValue && decimal.Truncate(number) == number)
        {
            return (long)number;
        }

        var result = (double)number;
        var text = result.ToString("R", CultureInfo.InvariantCulture);
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var stored) || stored != number)
        {
            isRounded = true;
        }

        return result;
    }
}
