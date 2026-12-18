// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sqlite;

using YAF.DbConverter.Schema;

/// <summary>
/// Creates the SQL statements for the tables of another database.
/// </summary>
internal sealed class SqliteTableBuilder
{
    private readonly SqliteNames names = new();

    private readonly Dictionary<(string Schema, string Name), TableDefinition> sources;

    private readonly Dictionary<TableDefinition, string> tableNames = new(ReferenceEqualityComparer.Instance);

    private readonly bool datesAreUtc;

    private readonly ICollection<string> warnings;

    public SqliteTableBuilder(
        IReadOnlyList<TableDefinition> tables,
        bool datesAreUtc,
        ICollection<string> warnings)
    {
        this.datesAreUtc = datesAreUtc;
        this.warnings = warnings;
        this.sources = tables.ToDictionary(table => (table.Schema, table.Name));

        this.AssignTableNames(tables);

        this.Tables = tables.Select(this.ConvertTable).ToList();
        this.Statements = tables.Select((table, i) => this.CreateTable(table, this.Tables[i]))
            .Concat(tables.SelectMany(this.CreateIndexes)).ToList();
    }

    /// <summary>
    /// Gets the tables with their names and types in SQLite.
    /// </summary>
    public IReadOnlyList<TableDefinition> Tables { get; }

    public IReadOnlyList<string> Statements { get; }

    /// <summary>
    /// SQLite has no schemas. If several have a table of the same name, only the one of dbo keeps its name.
    /// </summary>
    private void AssignTableNames(IReadOnlyList<TableDefinition> tables)
    {
        var duplicates = tables.CountBy(table => table.Name, StringComparer.OrdinalIgnoreCase)
            .Where(count => count.Value > 1).Select(count => count.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var table in tables.OrderBy(NeedsPrefix))
        {
            this.tableNames[table] = this.names.Create(NeedsPrefix(table) ? $"{table.Schema}_{table.Name}" : table.Name);
        }

        bool NeedsPrefix(TableDefinition table) => duplicates.Contains(table.Name) && table.Schema != "dbo";
    }

    private TableDefinition ConvertTable(TableDefinition table) =>
        table with
        {
            Schema = string.Empty,
            Name = this.tableNames[table],
            Columns = table.Columns.Select(
                column => column with
                {
                    NativeType = SqliteTypes.GetNativeType(column),
                    IsIdentity = IsRowId(table, column),
                    IsComputed = false
                }).ToList()
        };

    /// <summary>
    /// SQLite can only number the rows of a table if the column is the whole primary key.
    /// </summary>
    private static bool IsRowId(TableDefinition table, ColumnDefinition column) =>
        column is { IsIdentity: true, Type: ColumnType.Integer } && table.PrimaryKey is [var key] && key == column.Name;

    private string CreateTable(TableDefinition source, TableDefinition table)
    {
        var parts = source.Columns.Zip(table.Columns, (from, to) => this.CreateColumn(source, from, to)).ToList();

        if (source.PrimaryKey.Count > 0 && !table.Columns.Any(column => column.IsIdentity))
        {
            parts.Add($"PRIMARY KEY ({SqliteNames.QuoteList(source.PrimaryKey)})");
        }

        parts.AddRange(source.ForeignKeys.Select(key => this.CreateForeignKey(source, key)).OfType<string>());

        return $"CREATE TABLE {SqliteNames.Quote(table.Name)} (\n  {string.Join(",\n  ", parts)}\n)";
    }

    private string CreateColumn(TableDefinition source, ColumnDefinition from, ColumnDefinition to)
    {
        var name = SqliteNames.Quote(to.Name);
        if (to.IsIdentity)
        {
            return $"{name} INTEGER PRIMARY KEY AUTOINCREMENT NOT NULL";
        }

        if (from.IsIdentity)
        {
            this.warnings.Add($"New rows of {source.DisplayName} do not get a number in {from.Name}, as it is not the primary key");
        }

        if (from.IsComputed)
        {
            this.warnings.Add($"The calculated column {source.DisplayName}.{from.Name} was converted to fixed values");
        }

        if (from.Default is DefaultValue.Unsupported unsupported)
        {
            this.warnings.Add($"The default value {unsupported.Expression} of {source.DisplayName}.{from.Name} was not converted");
        }

        var sql = $"{name} {to.NativeType}".TrimEnd();
        if (!from.IsNullable)
        {
            sql += " NOT NULL";
        }

        if (SqliteValues.GetDefault(from, this.datesAreUtc) is { } value)
        {
            sql += $" DEFAULT {value}";
        }

        return from.IgnoresCase ? $"{sql} COLLATE NOCASE" : sql;
    }

    private string? CreateForeignKey(TableDefinition source, ForeignKeyDefinition key)
    {
        if (!this.sources.TryGetValue((key.ForeignSchema, key.ForeignTable), out var target))
        {
            this.warnings.Add($"The foreign key {key.Name} of {source.DisplayName} was left out, as {key.ForeignTable} was not converted");
            return null;
        }

        return $"CONSTRAINT {SqliteNames.Quote(key.Name)} FOREIGN KEY ({SqliteNames.QuoteList(key.Columns)})"
               + $" REFERENCES {SqliteNames.Quote(this.tableNames[target])} ({SqliteNames.QuoteList(key.ForeignColumns)})"
               + $"{GetAction("DELETE", key.OnDelete)}{GetAction("UPDATE", key.OnUpdate)}";
    }

    private static string GetAction(string operation, ForeignKeyAction action) =>
        action switch
        {
            ForeignKeyAction.Cascade => $" ON {operation} CASCADE",
            ForeignKeyAction.SetNull => $" ON {operation} SET NULL",
            ForeignKeyAction.SetDefault => $" ON {operation} SET DEFAULT",
            _ => string.Empty
        };

    private IEnumerable<string> CreateIndexes(TableDefinition table)
    {
        foreach (var index in table.Indexes)
        {
            var isUnique = index is { IsUnique: true, UnsupportedFilter: null };
            if (index.IsUnique && !isUnique)
            {
                this.warnings.Add($"The index {index.Name} of {table.DisplayName} is no longer unique, as its condition {index.UnsupportedFilter} was not converted");
            }

            // Indexes of different tables often have the same name.
            var name = this.names.Create($"{this.tableNames[table]}_{index.Name}");
            var columns = index.Columns.Select(
                column => SqliteNames.Quote(column.Name) + (column.IsDescending ? " DESC" : string.Empty));
            var sql = $"CREATE {(isUnique ? "UNIQUE " : string.Empty)}INDEX {SqliteNames.Quote(name)} ON {SqliteNames.Quote(this.tableNames[table])} ({string.Join(", ", columns)})";

            yield return index.NotNullColumns.Count > 0
                             ? $"{sql} WHERE {string.Join(" AND ", index.NotNullColumns.Select(column => $"{SqliteNames.Quote(column)} IS NOT NULL"))}"
                             : sql;
        }
    }
}
