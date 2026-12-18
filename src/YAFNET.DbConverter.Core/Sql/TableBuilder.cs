// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sql;

using System.Text.RegularExpressions;

using YAF.DbConverter.Schema;

/// <summary>
/// A statement for something that is not essential, and a description of it for the case that it fails.
/// </summary>
internal sealed record OptionalStatement(string Sql, string Description);

/// <summary>
/// Creates the SQL statements for the tables of another database.
/// </summary>
internal sealed partial class TableBuilder
{
    private readonly static string[] DefaultSchemas = ["dbo", "public", string.Empty];

    private readonly SqlDialect dialect;

    private readonly UniqueNames names;

    private readonly Dictionary<(string Schema, string Name), TableDefinition> sources;

    private readonly Dictionary<TableDefinition, TableDefinition> targets = new(ReferenceEqualityComparer.Instance);

    private readonly HashSet<(string Schema, string Table, string Column)> keyColumns;

    private readonly HashSet<string> duplicateIndexes;

    private readonly ICollection<string> warnings;

    public TableBuilder(
        SqlDialect dialect,
        IReadOnlyList<TableDefinition> tables,
        IReadOnlyList<ViewDefinition> views,
        ICollection<string> warnings)
    {
        this.dialect = dialect;
        this.names = new UniqueNames(dialect);
        this.warnings = warnings;
        this.sources = tables.ToDictionary(table => (table.Schema, table.Name));
        this.keyColumns = tables.SelectMany(GetKeyColumns).ToHashSet();
        this.duplicateIndexes = tables.SelectMany(table => table.Indexes)
            .CountBy(index => index.Name, StringComparer.OrdinalIgnoreCase).Where(count => count.Value > 1)
            .Select(count => count.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        this.ConvertTables(tables);

        this.Tables = tables.Select(table => this.targets[table]).ToList();
        this.CreateStatements = tables.Select(this.CreateTable).ToList();
        this.IndexStatements = tables.SelectMany(this.CreateIndexes).ToList();
        this.ForeignKeyStatements = dialect.HasInlineForeignKeys ? [] : tables.SelectMany(this.AddForeignKeys).ToList();
        this.ViewStatements = views.Select(this.CreateView).ToList();
    }

    /// <summary>
    /// Gets the tables with their new names and types.
    /// </summary>
    public IReadOnlyList<TableDefinition> Tables { get; }

    public IReadOnlyList<string> CreateStatements { get; }

    public IReadOnlyList<OptionalStatement> IndexStatements { get; }

    public IReadOnlyList<OptionalStatement> ForeignKeyStatements { get; }

    public IReadOnlyList<OptionalStatement> ViewStatements { get; }

    private static IEnumerable<(string Schema, string Table, string Column)> GetKeyColumns(TableDefinition table)
    {
        foreach (var column in table.PrimaryKey.Concat(table.ForeignKeys.SelectMany(key => key.Columns)))
        {
            yield return (table.Schema, table.Name, column);
        }

        foreach (var key in table.ForeignKeys)
        {
            foreach (var column in key.ForeignColumns)
            {
                yield return (key.ForeignSchema, key.ForeignTable, column);
            }
        }
    }

    [GeneratedRegex(@"\[([^\]]+)\]")]
    private static partial Regex QuotedName();

    private static string GetAction(string operation, ForeignKeyAction action) =>
        action switch
        {
            ForeignKeyAction.Cascade => $" ON {operation} CASCADE",
            ForeignKeyAction.SetNull => $" ON {operation} SET NULL",
            ForeignKeyAction.SetDefault => $" ON {operation} SET DEFAULT",
            _ => string.Empty
        };

    /// <summary>
    /// All tables are created in the default schema. If several schemas have a table of the same name, only the one
    /// of the default schema keeps its name.
    /// </summary>
    private void ConvertTables(IReadOnlyList<TableDefinition> tables)
    {
        var duplicates = tables.CountBy(table => table.Name, StringComparer.OrdinalIgnoreCase)
            .Where(count => count.Value > 1).Select(count => count.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var table in tables.OrderBy(NeedsPrefix))
        {
            var name = NeedsPrefix(table) ? $"{table.Schema}_{table.Name}" : table.Name;
            this.targets[table] = table with
            {
                Schema = string.Empty,
                Name = this.names.Create(this.dialect.GetTableName(name)),
                Columns = table.Columns.Select(column => this.ConvertColumn(table, column)).ToList()
            };
        }

        bool NeedsPrefix(TableDefinition table) =>
            duplicates.Contains(table.Name) && !DefaultSchemas.Contains(table.Schema);
    }

    private ColumnDefinition ConvertColumn(TableDefinition table, ColumnDefinition column) =>
        column with
        {
            NativeType = this.dialect.GetNativeType(
                column,
                this.keyColumns.Contains((table.Schema, table.Name, column.Name))),
            IsIdentity = column is { IsIdentity: true, Type: ColumnType.Integer } && this.dialect.CanNumber(table, column),
            IsComputed = false,

            // The database itself reports a text that is too long.
            Length = null,
            Scale = this.dialect.DateDigits
        };

    private string CreateTable(TableDefinition source)
    {
        var table = this.targets[source];
        var parts = source.Columns.Zip(table.Columns, (from, to) => this.CreateColumn(source, from, to)).ToList();

        if (source.PrimaryKey.Count > 0
            && !(this.dialect.IsIdentityPrimaryKey && table.Columns.Any(column => column.IsIdentity)))
        {
            parts.Add($"PRIMARY KEY ({this.dialect.QuoteList(source.PrimaryKey)})");
        }

        if (this.dialect.HasInlineForeignKeys)
        {
            parts.AddRange(source.ForeignKeys.Select(key => this.CreateForeignKey(source, key)).OfType<string>());
        }

        return $"CREATE TABLE {this.dialect.Quote(table.Name)} (\n  {string.Join(",\n  ", parts)}\n)";
    }

    private string CreateColumn(TableDefinition source, ColumnDefinition from, ColumnDefinition to)
    {
        var name = this.dialect.Quote(to.Name);
        if (to.IsIdentity)
        {
            return $"{name} {this.dialect.GetIdentityDefinition(to.NativeType)}";
        }

        if (from.IsIdentity)
        {
            this.warnings.Add($"New rows of {source.DisplayName} do not get a number in {from.Name}, as the destination does not support it for this column");
        }

        if (from.IsComputed)
        {
            this.warnings.Add($"The calculated column {source.DisplayName}.{from.Name} was converted to fixed values");
        }

        var sql = $"{name} {to.NativeType}".TrimEnd();
        if (!from.IsNullable)
        {
            sql += " NOT NULL";
        }

        if (from.Default == null)
        {
            return sql;
        }

        if (from.Default is not DefaultValue.Unsupported
            && this.dialect.GetDefault(from.Default, from) is { } value)
        {
            return $"{sql} DEFAULT {value}";
        }

        var expression = from.Default is DefaultValue.Unsupported unsupported ? unsupported.Expression : $"{from.Default}";
        this.warnings.Add($"The default value {expression} of {source.DisplayName}.{from.Name} was not converted");
        return sql;
    }

    private IEnumerable<OptionalStatement> AddForeignKeys(TableDefinition source) =>
        from key in source.ForeignKeys
        let sql = this.CreateForeignKey(source, key)
        where sql != null
        select new OptionalStatement(
            $"ALTER TABLE {this.dialect.Quote(this.targets[source].Name)} ADD {sql}",
            $"foreign key {key.Name} of {source.DisplayName}");

    private string? CreateForeignKey(TableDefinition source, ForeignKeyDefinition key)
    {
        if (!this.sources.TryGetValue((key.ForeignSchema, key.ForeignTable), out var target))
        {
            this.warnings.Add($"The foreign key {key.Name} of {source.DisplayName} was left out, as {key.ForeignTable} was not converted");
            return null;
        }

        var name = this.dialect.HasInlineForeignKeys ? key.Name : this.names.Create(key.Name);
        return $"CONSTRAINT {this.dialect.Quote(name)} FOREIGN KEY ({this.dialect.QuoteList(key.Columns)})"
               + $" REFERENCES {this.dialect.Quote(this.targets[target].Name)} ({this.dialect.QuoteList(key.ForeignColumns)})"
               + $"{GetAction("DELETE", key.OnDelete)}{GetAction("UPDATE", key.OnUpdate)}";
    }

    private IEnumerable<OptionalStatement> CreateIndexes(TableDefinition source)
    {
        var table = this.targets[source];
        foreach (var original in source.Indexes)
        {
            if (original is { IsUnique: true, UnsupportedFilter: not null })
            {
                this.warnings.Add($"The index {original.Name} of {source.DisplayName} is no longer unique, as its condition {original.UnsupportedFilter} was not converted");
            }

            var plain = original.UnsupportedFilter == null ? original : original with { IsUnique = false };
            var index = this.dialect.Adapt(plain, table);
            if (index == null)
            {
                this.warnings.Add($"The index {original.Name} of {source.DisplayName} was not converted, as its columns are too long");
                continue;
            }

            if (plain.IsUnique && !index.IsUnique)
            {
                this.warnings.Add($"The index {original.Name} of {source.DisplayName} is no longer unique, as the destination does not support it");
            }

            yield return new OptionalStatement(
                this.CreateIndex(index, table),
                $"index {original.Name} of {source.DisplayName}");
        }
    }

    private string CreateIndex(IndexDefinition index, TableDefinition table)
    {
        // YAF looks for its indexes by name when it is updated. Those of different tables often have the same name.
        var name = this.names.Create(
            this.duplicateIndexes.Contains(index.Name) ? $"{table.Name}_{index.Name}" : index.Name);
        var columns = index.Columns.Select(
            column => this.dialect.GetIndexColumn(column, table.FindColumn(column.Name)!.NativeType));
        var sql = $"CREATE {(index.IsUnique ? "UNIQUE " : string.Empty)}INDEX {this.dialect.Quote(name)}"
                  + $" ON {this.dialect.Quote(table.Name)} ({string.Join(", ", columns)})";

        return index.NotNullColumns.Count > 0
                   ? $"{sql} WHERE {string.Join(" AND ", index.NotNullColumns.Select(column => $"{this.dialect.Quote(column)} IS NOT NULL"))}"
                   : sql;
    }

    private OptionalStatement CreateView(ViewDefinition view)
    {
        var sql = QuotedName().Replace(
            view.Sql,
            match => this.dialect.Quote(
                this.sources.TryGetValue((view.Schema, match.Groups[1].Value), out var table)
                    ? this.targets[table].Name
                    : match.Groups[1].Value));

        return new OptionalStatement($"CREATE VIEW {this.dialect.Quote(view.Name)} AS\n{sql}", $"view {view.Name}");
    }
}
