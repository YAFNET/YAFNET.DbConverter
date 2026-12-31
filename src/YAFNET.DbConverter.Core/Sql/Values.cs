// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sql;

using System.Globalization;

using YAF.DbConverter.Schema;

/// <summary>
/// Converts values between the types of columns.
/// </summary>
internal static class Values
{
    private const int MaxDecimalDigits = 28;

    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    private static readonly string[] DateFormats =
    [
        "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss.FFFFFFFK", "yyyy-MM-ddTHH:mm:ss.FFFFFFF",
        "yyyy-MM-ddTHH:mm:ss.FFFFFFFK", "yyyy-MM-dd", "yyyyMMdd", "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm"
    ];

    /// <summary>
    /// Converts a value to the .NET type of a column. Dates with a time zone become UTC if the column has none.
    /// </summary>
    /// <exception cref="FormatException">The value does not fit the type.</exception>
    public static object? Convert(object? value, ColumnType type)
    {
        if (value == null)
        {
            return null;
        }

        return type switch
        {
            ColumnType.Boolean => value as bool? ?? ToDecimal(value) != 0,
            ColumnType.Integer => value is byte or short or int or long ? value : ToInteger(value),
            ColumnType.Decimal => value switch
            {
                decimal => value,
                string text => ParseDecimal(text),
                _ => ToDecimal(value)
            },
            ColumnType.Double => value is double or float ? value : System.Convert.ToDouble(value, Culture),
            ColumnType.String => ToText(value),
            ColumnType.Binary => value as byte[] ?? (value as Guid?)?.ToByteArray() ?? throw Unexpected(value),
            ColumnType.DateTime => ToDateTime(value),
            ColumnType.Date => ToDateTime(value).Date,
            ColumnType.Time => ToTime(value),
            ColumnType.DateTimeOffset => value as DateTimeOffset? ?? ToDateTimeOffset(value),
            ColumnType.Guid => ToGuid(value),
            _ => value
        };
    }

    /// <summary>
    /// Gets the usual text of a value.
    /// </summary>
    public static string ToText(object value) =>
        value switch
        {
            string text => text,
            bool flag => flag ? "1" : "0",
            DateTime date => date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", Culture),
            DateTimeOffset date => date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", Culture),
            TimeSpan time => TimeOnly.FromTimeSpan(time).ToString("HH:mm:ss.FFFFFFF", Culture),
            Guid guid => guid.ToString("D"),
            byte[] => throw Unexpected(value),
            _ => System.Convert.ToString(value, Culture)!
        };

    /// <summary>
    /// Returns a decimal, or the text itself if it has more digits than a decimal can store.
    /// </summary>
    public static object ParseDecimal(string text)
    {
        var digits = text.Contains('.') && !text.Contains('e', StringComparison.OrdinalIgnoreCase)
                         ? text.TrimEnd('0').TrimEnd('.')
                         : text;
        if (digits.Count(char.IsDigit) <= MaxDecimalDigits
            && decimal.TryParse(digits, NumberStyles.Float, Culture, out var number))
        {
            return number;
        }

        return double.TryParse(digits, NumberStyles.Float, Culture, out _) ? digits : throw Unexpected(text);
    }

    /// <summary>
    /// Parses the text of a default value, null if it does not fit the type.
    /// </summary>
    public static object? ParseConstant(string text, ColumnType type)
    {
        try
        {
            return type switch
            {
                ColumnType.Boolean when bool.TryParse(text, out var flag) => flag,
                ColumnType.Binary when text.StartsWith("0x", StringComparison.Ordinal) =>
                    System.Convert.FromHexString(text.AsSpan(2)),
                ColumnType.Binary or ColumnType.Any => null,
                _ => Convert(text, type)
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return null;
        }
    }

    private static FormatException Unexpected(object value) =>
        new(value is byte[] ? "a binary value is not possible here" : $"'{value}' is not possible here");

    private static long ToInteger(object value)
    {
        var number = ToDecimal(value);
        return decimal.Truncate(number) == number ? (long)number : throw Unexpected(value);
    }

    private static decimal ToDecimal(object value) =>
        value switch
        {
            decimal number => number,

            // The text has only the digits that matter, a cast would round to 15.
            double number => decimal.Parse(number.ToString("R", Culture), NumberStyles.Float, Culture),
            float number => decimal.Parse(number.ToString("R", Culture), NumberStyles.Float, Culture),
            string text => decimal.TryParse(text, NumberStyles.Float, Culture, out var number)
                               ? number
                               : throw Unexpected(text),
            bool flag => flag ? 1 : 0,
            sbyte or byte or short or ushort or int or uint or long or ulong => System.Convert.ToDecimal(value, Culture),
            _ => throw Unexpected(value)
        };

    private static DateTime ToDateTime(object value) =>
        value switch
        {
            DateTime date => DateTime.SpecifyKind(date, DateTimeKind.Unspecified),
            DateOnly date => date.ToDateTime(TimeOnly.MinValue),
            DateTimeOffset date => DateTime.SpecifyKind(date.UtcDateTime, DateTimeKind.Unspecified),
            string text => DateTime.TryParseExact(
                               text,
                               DateFormats,
                               Culture,
                               DateTimeStyles.AdjustToUniversal,
                               out var date)
                               ? DateTime.SpecifyKind(date, DateTimeKind.Unspecified)
                               : throw Unexpected(text),
            _ => throw Unexpected(value)
        };

    private static DateTimeOffset ToDateTimeOffset(object value) =>
        value switch
        {
            string text => DateTimeOffset.TryParse(text, Culture, DateTimeStyles.AssumeUniversal, out var date)
                               ? date
                               : throw Unexpected(text),
            _ => new DateTimeOffset(ToDateTime(value), TimeSpan.Zero)
        };

    private static TimeSpan ToTime(object value)
    {
        var time = ParseTime(value);

        // MySQL also uses this type for durations.
        return time >= TimeSpan.Zero && time < TimeSpan.FromDays(1) ? time : throw Unexpected(value);
    }

    private static TimeSpan ParseTime(object value) =>
        value switch
        {
            TimeSpan time => time,
            TimeOnly time => time.ToTimeSpan(),
            DateTime date => date.TimeOfDay,
            string text => TimeSpan.TryParse(text, Culture, out var time) ? time : throw Unexpected(text),
            _ => throw Unexpected(value)
        };

    private static Guid ToGuid(object value) =>
        value switch
        {
            Guid guid => guid,
            byte[] { Length: 16 } bytes => new Guid(bytes),
            string text => Guid.TryParse(text, out var guid) ? guid : throw Unexpected(text),
            _ => throw Unexpected(value)
        };
}
