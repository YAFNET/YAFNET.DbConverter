// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter;

using YAF.DbConverter.Schema;

/// <summary>
/// A YAF.NET forum in a database.
/// </summary>
public sealed class YafForum
{
    private const string RegistryName = "Registry";

    private readonly static string[] KnownTables = ["Board", "Forum", "Topic", "Message", "AccessMask"];

    private readonly TableDefinition registry;

    private YafForum(TableDefinition registry)
    {
        this.registry = registry;
    }

    /// <summary>
    /// Finds the forum by the names of its tables, which have a configurable prefix (usually yaf_).
    /// </summary>
    public static YafForum? Find(DatabaseDefinition database)
    {
        foreach (var table in database.Tables.Where(
                     table => table.Name.EndsWith(RegistryName, StringComparison.OrdinalIgnoreCase)))
        {
            var prefix = table.Name[..^RegistryName.Length];
            if (table.FindColumn("Name") != null && table.FindColumn("Value") != null && Array.TrueForAll(
                    KnownTables,
                    name => database.Tables.Any(
                        other => other.Schema == table.Schema
                                 && other.Name.Equals(prefix + name, StringComparison.OrdinalIgnoreCase))))
            {
                return new YafForum(table);
            }
        }

        return null;
    }

    /// <summary>
    /// Reads the version of the tables, null if it is missing.
    /// </summary>
    public string? ReadVersion(ISourceDatabase database, CancellationToken cancellationToken)
    {
        var columns = new[] { this.registry.FindColumn("Name")!, this.registry.FindColumn("Value")! };

        return database.ReadRows(this.registry, columns, cancellationToken)
            .Where(row => "version".Equals(row[0] as string, StringComparison.OrdinalIgnoreCase))
            .Select(row => row[1]?.ToString())
            .FirstOrDefault();
    }
}
