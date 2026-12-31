// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sql;

using System.Text.RegularExpressions;

using YAF.DbConverter.Schema;

/// <summary>
/// Understands the conditions of indexes. Only "is not null" is supported, as it is needed for nullable unique columns.
/// </summary>
internal static partial class IndexFilter
{
    public static IndexDefinition Apply(IndexDefinition index, string? filter)
    {
        if (filter == null)
        {
            return index;
        }

        var conditions = And().Split(filter.Trim()).Select(part => NotNullCondition().Match(part)).ToList();

        return conditions.TrueForAll(match => match.Success)
                   ? index with { NotNullColumns = [.. conditions.Select(match => GetName(match.Groups[1].Value))] }
                   : index with { UnsupportedFilter = filter };
    }

    private static string GetName(string text) =>
        text[0] switch
        {
            '[' => text[1..^1].Replace("]]", "]"),
            '"' => text[1..^1].Replace("\"\"", "\""),
            _ => text
        };

    [GeneratedRegex(@"\s+AND\s+", RegexOptions.IgnoreCase)]
    private static partial Regex And();

    [GeneratedRegex(
        """^[\s(]*(\[(?:[^\]]|\]\])+\]|"(?:[^"]|"")+"|\w+)\s+IS\s+NOT\s+NULL[\s)]*$""",
        RegexOptions.IgnoreCase)]
    private static partial Regex NotNullCondition();
}
