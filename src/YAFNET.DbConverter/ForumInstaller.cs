// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.UI;

using System.Globalization;

using Microsoft.Data.Sqlite;

using Serilog;

using YAF.DbConverter.Forum;

/// <summary>
/// Creates the tables of a new forum if the destination is empty.
/// </summary>
internal sealed class ForumInstaller(DatabaseType type, string location)
{
    private static readonly string NewVersion = ForumVersion.Database.ToString(CultureInfo.InvariantCulture);

    /// <summary>Gets a text that tells what happened to the destination if the conversion fails.</summary>
    public string DestinationState { get; private set; } = "The destination was not changed.";

    /// <summary>
    /// Returns a value indicating whether the destination needs a source with the version of a new forum.
    /// </summary>
    public bool NeedsNewVersion(CancellationToken cancellationToken)
    {
        if (this.IsMissing)
        {
            return true;
        }

        using var database = type.OpenSource(location);
        var definition = database.ReadDefinition(cancellationToken);
        return definition.Tables.Count == 0
               || YafForum.Find(definition)?.ReadVersion(database, cancellationToken) == NewVersion;
    }

    /// <summary>
    /// Creates the tables with the prefix of the source. Does nothing if the destination has tables, or if the source
    /// is not a forum.
    /// </summary>
    public async Task InstallIfEmptyAsync(ISourceDatabase source, CancellationToken cancellationToken)
    {
        // A file gets its name when it is complete.
        var temporaryFile = type.IsFile ? $"{Path.GetFullPath(location)}.installing" : null;
        var request = await Task.Run(() => this.CreateRequest(source, temporaryFile, cancellationToken), cancellationToken);
        if (request == null)
        {
            return;
        }

        const string Error = "The new forum can't be created";
        if (temporaryFile == null)
        {
            this.DestinationState = "The new forum can be incomplete. Delete its tables from the destination before you try again.";
            await ForumProgram.RunAsync(request, Error, cancellationToken);
        }
        else
        {
            await DeleteDatabaseAsync(temporaryFile);
            try
            {
                await ForumProgram.RunAsync(request, Error, cancellationToken);
                File.Move(temporaryFile, location, true);
            }
            finally
            {
                await DeleteDatabaseAsync(temporaryFile);
            }
        }

        this.DestinationState = "The destination contains a new, empty forum now.";
        Log.Information("A new forum with the database version {Version:l} was created", NewVersion);
    }

    /// <summary>
    /// The files of the journal are left if the program is stopped. Windows can still lock the files for a moment then.
    /// </summary>
    private static async Task DeleteDatabaseAsync(string path)
    {
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
        {
            var attempts = 50;
            while (File.Exists(path + suffix))
            {
                try
                {
                    File.Delete(path + suffix);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempts > 0)
                {
                    attempts--;
                    await Task.Delay(100, CancellationToken.None);
                }
            }
        }
    }

    private bool IsMissing => type.IsFile && !File.Exists(location);

    private ForumRequest? CreateRequest(ISourceDatabase source, string? temporaryFile, CancellationToken cancellationToken)
    {
        var forum = YafForum.Find(source.ReadDefinition(cancellationToken));
        if (forum == null || !this.IsEmpty(cancellationToken))
        {
            return null;
        }

        var version = forum.ReadVersion(source, cancellationToken);
        if (version != NewVersion)
        {
            throw new ConversionException(
                $"The source forum has the database version {version ?? "unknown"}, but the new one would have {NewVersion}. Update the source forum to YAF.NET {ForumVersion.Name} first, or install the new forum yourself. If you select a backup file or a SQLite database as source, the converter can upgrade it from version {ForumVersion.OldestName} or newer.");
        }

        if (temporaryFile != null && !Directory.Exists(Path.GetDirectoryName(temporaryFile)))
        {
            throw new ConversionException($"The folder of {location} does not exist.");
        }

        var connectionString = temporaryFile == null
                                   ? location
                                   : new SqliteConnectionStringBuilder { DataSource = temporaryFile }.ConnectionString;
        return new ForumRequest(false, type.Name, connectionString, forum.Prefix);
    }

    private bool IsEmpty(CancellationToken cancellationToken)
    {
        if (this.IsMissing)
        {
            return true;
        }

        using var database = type.OpenSource(location);
        return database.ReadDefinition(cancellationToken).Tables.Count == 0;
    }
}
