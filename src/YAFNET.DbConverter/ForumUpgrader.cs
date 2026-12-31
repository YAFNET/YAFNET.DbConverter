// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.UI;

using System.Globalization;

using Microsoft.Data.Sqlite;

using Serilog;

using YAF.DbConverter.Forum;
using YAF.DbConverter.Schema;

/// <summary>
/// Upgrades a copy of an old forum. The source itself is never changed, so this is only possible for backup files, as
/// they are restored to a temporary database, and for SQLite, as the file can be copied.
/// </summary>
internal sealed class ForumUpgrader(DatabaseType type, string location, ICollection<string> warnings) : IDisposable
{
    /// <summary>The first version with the current names of the uploaded files.</summary>
    private const int NewFileNames = 80;

    private string? folder;

    private ISourceDatabase? copy;

    /// <summary>
    /// Returns a value indicating whether the source is an old forum that can be upgraded.
    /// </summary>
    public bool CanUpgrade(ISourceDatabase source, CancellationToken cancellationToken) =>
        this.FindOldForum(source, cancellationToken) != null;

    /// <summary>
    /// Upgrades a copy of the source. Returns the source itself if this is not needed or not possible. The result must
    /// not be used after this object is disposed.
    /// </summary>
    public async Task<ISourceDatabase> UpgradeAsync(ISourceDatabase source, CancellationToken cancellationToken)
    {
        if (await Task.Run(() => this.FindOldForum(source, cancellationToken), cancellationToken) is not { } forum)
        {
            return source;
        }

        var database = source as ITemporaryDatabase
                       ?? await Task.Run(() => this.CopyFile(source.GetIdentity()), cancellationToken);
        var output = await ForumProgram.RunAsync(
                         new ForumRequest(true, (type.SourceServer ?? type).Name, database.ConnectionString, forum.Prefix),
                         "The copy of the old forum can't be upgraded",
                         cancellationToken);
        Log.Information(
            "A copy of the source was upgraded from the database version {Old} to {New}",
            forum.Version,
            ForumVersion.Database);

        var files = int.Parse(output, CultureInfo.InvariantCulture);
        if (forum.Version < NewFileNames && files > 0)
        {
            warnings.Add(
                $"The upgrade changed the names of {files} uploaded files, but only in the database. Rename the files in the folder uploads from (MessageID).(FileName).yafupload to u(UserID)-(AttachmentID).(FileName).yafupload, with the values of the table {forum.Prefix}Attachment");
        }

        return database;
    }

    public void Dispose()
    {
        this.copy?.Dispose();
        if (this.folder != null)
        {
            Directory.Delete(this.folder, true);
        }
    }

    private (string Prefix, int Version)? FindOldForum(ISourceDatabase source, CancellationToken cancellationToken)
    {
        if (source is not ITemporaryDatabase && type != DatabaseType.Sqlite)
        {
            return null;
        }

        var forum = YafForum.Find(source.ReadDefinition(cancellationToken));
        return int.TryParse(forum?.ReadVersion(source, cancellationToken), CultureInfo.InvariantCulture, out var version)
               && version is >= ForumVersion.OldestDatabase and < ForumVersion.Database
                   ? (forum.Prefix, version)
                   : null;
    }

    private CopiedFile CopyFile(string identity)
    {
        this.folder = Directory.CreateTempSubdirectory("yaf_converter_").FullName;
        var path = Path.Combine(this.folder, "forum.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString;

        // This also copies changes that are still in the log of the database.
        using (var from = new SqliteConnection(
                   new SqliteConnectionStringBuilder
                   {
                       DataSource = location, Mode = SqliteOpenMode.ReadOnly, Pooling = false
                   }.ConnectionString))
        using (var to = new SqliteConnection(connectionString))
        {
            from.Open();
            to.Open();
            from.BackupDatabase(to);
        }

        var database = new CopiedFile(DatabaseType.Sqlite.OpenSource(path), connectionString, identity);
        this.copy = database;
        return database;
    }

    /// <summary>
    /// A copy with the identity of the original, so that this can't be the destination.
    /// </summary>
    private sealed class CopiedFile(ISourceDatabase database, string connectionString, string identity) : ITemporaryDatabase
    {
        public string ConnectionString => connectionString;

        public string GetIdentity() => identity;

        public DatabaseDefinition ReadDefinition(CancellationToken cancellationToken) =>
            database.ReadDefinition(cancellationToken);

        public IEnumerable<object?[]> ReadRows(
            TableDefinition table,
            IReadOnlyList<ColumnDefinition> columns,
            CancellationToken cancellationToken) => database.ReadRows(table, columns, cancellationToken);

        public void Dispose() => database.Dispose();
    }
}
