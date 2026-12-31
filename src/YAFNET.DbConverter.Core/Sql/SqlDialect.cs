// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sql;

using YAF.DbConverter.Schema;

/// <summary>
/// The SQL of a type of database.
/// </summary>
internal abstract class SqlDialect
{
    /// <summary>
    /// Gets or sets a value indicating whether the database is a YAF forum. Its dates are UTC, and new tables get the
    /// types that YAF uses itself.
    /// </summary>
    public bool IsForum { get; set; }

    /// <summary>Gets the maximum length of names.</summary>
    public abstract int MaxNameLength { get; }

    /// <summary>Gets the number of digits for fractions of a second in new columns.</summary>
    public virtual int DateDigits => 7;

    /// <summary>
    /// Gets a value indicating whether foreign keys are part of CREATE TABLE. Otherwise they are added after the rows.
    /// </summary>
    public virtual bool HasInlineForeignKeys => false;

    /// <summary>
    /// Gets a value indicating whether <see cref="GetIdentityDefinition"/> already declares the primary key.
    /// </summary>
    public virtual bool IsIdentityPrimaryKey => false;

    /// <summary>Gets a value indicating whether texts can contain the character with the code 0.</summary>
    public virtual bool AllowsNullCharacter => true;

    /// <summary>
    /// Gets the length of a name as the database counts it.
    /// </summary>
    public virtual int GetNameLength(string name) => name.Length;

    public abstract string Quote(string name);

    public string QuoteList(IEnumerable<string> names) => string.Join(", ", names.Select(this.Quote));

    /// <summary>
    /// Gets a valid name for a table.
    /// </summary>
    public virtual string GetTableName(string name) => name;

    /// <summary>
    /// Gets the type of a column.
    /// </summary>
    /// <param name="column">The column of the source.</param>
    /// <param name="isKey">Whether the column is in a primary or foreign key, which limits the length.</param>
    public abstract string GetNativeType(ColumnDefinition column, bool isKey);

    /// <summary>
    /// Returns a value indicating whether the database can number the rows with this column.
    /// </summary>
    public virtual bool CanNumber(TableDefinition table, ColumnDefinition column) => true;

    /// <summary>
    /// Gets the definition of a column that numbers the rows, without its name.
    /// </summary>
    public abstract string GetIdentityDefinition(string nativeType);

    /// <summary>
    /// Gets a default value as SQL expression, null if it is not possible.
    /// </summary>
    public abstract string? GetDefault(DefaultValue value, ColumnDefinition column);

    /// <summary>
    /// Gets a column of an index.
    /// </summary>
    public virtual string GetIndexColumn(IndexColumn column, string nativeType) =>
        this.Quote(column.Name) + (column.IsDescending ? " DESC" : string.Empty);

    /// <summary>
    /// Changes an index to what the database supports. Returns null if it is not possible.
    /// </summary>
    public virtual IndexDefinition? Adapt(IndexDefinition index, TableDefinition table) => index;
}
