// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sql;

using System.Text.RegularExpressions;

using YAF.DbConverter.Schema;

/// <summary>
/// Understands the simple expressions that are used as default values.
/// </summary>
internal static partial class ExpressionParser
{
    /// <summary>
    /// Parses a number, binary value or text in single quotes.
    /// </summary>
    /// <param name="text">The expression without parentheses around it.</param>
    /// <param name="expression">The whole expression, for messages.</param>
    /// <param name="type">The type of the column.</param>
    public static DefaultValue ParseConstant(string text, string expression, ColumnType type)
    {
        if (StringLiteral().Match(text) is { Success: true } match)
        {
            text = match.Groups[1].Value.Replace("''", "'");
        }
        else if (!Literal().IsMatch(text))
        {
            return new DefaultValue.Unsupported(expression);
        }

        return Values.ParseConstant(text, type) is { } value
                   ? new DefaultValue.Constant(value)
                   : new DefaultValue.Unsupported(expression);
    }

    public static ForeignKeyAction ParseAction(string action) =>
        action.ToUpperInvariant() switch
        {
            "CASCADE" => ForeignKeyAction.Cascade,
            "SET NULL" => ForeignKeyAction.SetNull,
            "SET DEFAULT" => ForeignKeyAction.SetDefault,
            _ => ForeignKeyAction.NoAction
        };

    /// <summary>
    /// Removes the parentheses around an expression, as SQL Server stores for example ((1)).
    /// </summary>
    public static string StripParentheses(string expression)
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

    [GeneratedRegex(@"^([+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?|0x[0-9a-fA-F]*)$")]
    private static partial Regex Literal();
}
