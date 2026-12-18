// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sqlite;

/// <summary>
/// Creates names for SQLite, where tables and indexes share one namespace for the whole database.
/// </summary>
internal sealed class SqliteNames
{
    private readonly HashSet<string> usedNames = new(StringComparer.OrdinalIgnoreCase);

    public static string Quote(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

    public static string QuoteList(IEnumerable<string> names) => string.Join(", ", names.Select(Quote));

    public string Create(string name)
    {
        // Names with this prefix are reserved.
        var validName = name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase) ? $"_{name}" : name;

        var result = validName;
        for (var i = 2; !this.usedNames.Add(result); i++)
        {
            result = $"{validName}_{i}";
        }

        return result;
    }
}
