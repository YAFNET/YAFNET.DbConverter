// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sql;

/// <summary>
/// Creates names that are valid and unique in a database.
/// </summary>
internal sealed class UniqueNames(SqlDialect dialect)
{
    private readonly HashSet<string> usedNames = new(StringComparer.OrdinalIgnoreCase);

    public string Create(string name)
    {
        var result = this.Shorten(name, string.Empty);
        for (var i = 2; !this.usedNames.Add(result); i++)
        {
            result = this.Shorten(name, $"_{i}");
        }

        return result;
    }

    private string Shorten(string name, string suffix)
    {
        while (dialect.GetNameLength(name + suffix) > dialect.MaxNameLength)
        {
            name = name[..^1];
        }

        return name + suffix;
    }
}
