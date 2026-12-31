// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sql;

using YAF.DbConverter.Schema;

/// <summary>
/// Reads a backup file. Only a server can do this, so it is restored to a temporary database there.
/// </summary>
internal abstract class RestoredBackup : ITemporaryDatabase
{
    private SqlDatabase? database;

    /// <param name="path">The backup file.</param>
    /// <param name="warnings">The list for everything the user should know about the file.</param>
    protected RestoredBackup(string path, ICollection<string> warnings)
    {
        // The file can also be one that only exists on the server.
        this.FilePath = File.Exists(path) ? Path.GetFullPath(path) : path;
        this.Warnings = warnings;
    }

    public abstract string ConnectionString { get; }

    protected string FilePath { get; }

    protected ICollection<string> Warnings { get; }

    /// <summary>Gets the name of the temporary database.</summary>
    protected string DatabaseName { get; } = $"yafnet_converter_{Guid.NewGuid():N}";

    public string GetIdentity() => FilePaths.GetIdentity(this.FilePath);

    public virtual DatabaseDefinition ReadDefinition(CancellationToken cancellationToken)
    {
        try
        {
            this.database ??= this.Restore(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            // The servers report a cancelled restore as an error.
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }

        return this.database.ReadDefinition(cancellationToken);
    }

    public IEnumerable<object?[]> ReadRows(
        TableDefinition table,
        IReadOnlyList<ColumnDefinition> columns,
        CancellationToken cancellationToken) => this.database!.ReadRows(table, columns, cancellationToken);

    public void Dispose()
    {
        this.Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            this.database?.Dispose();
            this.DropDatabase();
        }
    }

    protected abstract SqlDatabase Restore(CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the temporary database, if it was created. Adds a warning if this is not possible.
    /// </summary>
    protected abstract void DropDatabase();
}
