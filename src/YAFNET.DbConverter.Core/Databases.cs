// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter;

using YAF.DbConverter.Schema;

/// <summary>
/// A database whose content can be read.
/// </summary>
public interface IDatabase : IDisposable
{
    /// <summary>
    /// Gets a text that is the same for all connections to this database, and different for any other database.
    /// </summary>
    string GetIdentity();
}

public interface ISourceDatabase : IDatabase
{
    DatabaseDefinition ReadDefinition(CancellationToken cancellationToken);

    /// <summary>
    /// Reads all rows of a table. The values have the .NET types described at <see cref="ColumnType"/>, or are null.
    /// The returned array is reused for the next row.
    /// </summary>
    IEnumerable<object?[]> ReadRows(
        TableDefinition table,
        IReadOnlyList<ColumnDefinition> columns,
        CancellationToken cancellationToken);
}

/// <summary>
/// A source that is only a copy, so that it can be changed.
/// </summary>
public interface ITemporaryDatabase : ISourceDatabase
{
    /// <summary>Gets the connection string of the copy. It exists after the first use of the source.</summary>
    string ConnectionString { get; }
}

/// <summary>
/// A column of the source, and the column of the destination that gets its values.
/// </summary>
public sealed record ColumnPair(ColumnDefinition Source, ColumnDefinition Destination);

/// <summary>
/// A database that can be written. Without <see cref="Commit"/> all changes are undone.
/// </summary>
public interface IDestinationDatabase : IDatabase
{
    /// <summary>
    /// Starts writing.
    /// </summary>
    /// <param name="isForum">Whether this is a YAF forum, so that dates without a time zone are UTC.</param>
    /// <param name="warnings">The list for everything that can't be converted exactly.</param>
    void Begin(bool isForum, ICollection<string> warnings);

    /// <summary>
    /// Creates the tables, and returns them as they are named in this database, in the same order.
    /// </summary>
    IReadOnlyList<TableDefinition> CreateTables(
        IReadOnlyList<TableDefinition> tables,
        IReadOnlyList<ViewDefinition> views);

    /// <summary>
    /// Writes the rows and returns their number.
    /// </summary>
    long WriteRows(
        TableDefinition table,
        IReadOnlyList<ColumnPair> columns,
        IEnumerable<object?[]> rows,
        long? lastIdentity);

    /// <summary>
    /// Checks the foreign keys and makes all changes permanent.
    /// </summary>
    void Commit();
}

/// <summary>
/// A destination that already has tables, whose rows can be replaced.
/// </summary>
public interface IExistingDatabase : IDestinationDatabase, ISourceDatabase
{
    /// <summary>
    /// Deletes all rows of the tables.
    /// </summary>
    void ClearTables(IReadOnlyList<TableDefinition> tables);
}
