// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sql;

using System.Data.Common;
using System.Text.RegularExpressions;

using YAF.DbConverter.Schema;

/// <summary>
/// Reads a script by running it in a temporary database. Only statements for tables and rows are run, as others
/// could change the real databases of the server, or need users that do not exist there.
/// </summary>
internal abstract partial class RestoredScript(string path, bool isMySql, ICollection<string> warnings)
    : RestoredBackup(path, warnings)
{
    private const int HeaderLength = 500;

    private readonly List<string> skippedObjects = [];

    private readonly HashSet<string> databases = [with(StringComparer.OrdinalIgnoreCase)];

    private bool isCreated;

    private protected enum Handling
    {
        Run,

        /// <summary>Run it, but ignore errors. If it was needed, a later statement fails.</summary>
        Try,

        Skip,

        /// <summary>Ignoring the statement would change the result.</summary>
        NotSupported
    }

    protected abstract string CreateDatabaseSql { get; }

    /// <summary>Gets the settings for the temporary database.</summary>
    protected abstract string StartSql { get; }

    protected abstract string EndSql { get; }

    public override DatabaseDefinition ReadDefinition(CancellationToken cancellationToken)
    {
        var definition = base.ReadDefinition(cancellationToken);
        return definition with
        {
            OtherObjects = [.. definition.OtherObjects.Union(this.skippedObjects, StringComparer.OrdinalIgnoreCase)]
        };
    }

    protected override SqlDatabase Restore(CancellationToken cancellationToken)
    {
        if (!File.Exists(this.FilePath))
        {
            throw new ConversionException($"The file {this.FilePath} does not exist.");
        }

        using var reader = new ScriptReader(this.FilePath, isMySql);
        this.CheckFormat(reader);
        this.CreateDatabase(cancellationToken);

        using (var connection = this.Connect(this.DatabaseName))
        {
            connection.Open();
            Execute(connection, this.StartSql, cancellationToken);
            while (reader.ReadStatement() is { } statement)
            {
                cancellationToken.ThrowIfCancellationRequested();
                this.Run(connection, reader, statement, cancellationToken);
            }

            Execute(connection, this.EndSql, cancellationToken);
        }

        return this.OpenDatabase();
    }

    protected override void DropDatabase()
    {
        if (!this.isCreated)
        {
            return;
        }

        try
        {
            using var server = this.Connect(null);
            server.Open();
            Execute(server, this.GetDropDatabaseSql(server), CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            this.Warnings.Add($"The temporary database {this.DatabaseName} on the server can't be deleted. ({ex.Message})");
        }
    }

    protected abstract string GetDropDatabaseSql(DbConnection server);

    /// <summary>
    /// Creates a connection to a database, or to the server if the name is null.
    /// </summary>
    protected abstract DbConnection Connect(string? database);

    protected abstract SqlDatabase OpenDatabase();

    private protected virtual void CheckFormat(ScriptReader reader)
    {
    }

    /// <summary>
    /// Decides what to do with a statement.
    /// </summary>
    /// <param name="header">The start of the statement, with single spaces and without comments.</param>
    private protected abstract Handling GetHandling(string header);

    private protected virtual void Run(
        DbConnection connection,
        ScriptReader reader,
        string statement,
        string header,
        CancellationToken cancellationToken) => Execute(connection, statement, cancellationToken);

    /// <summary>
    /// Called if the script selects a database, which is ignored if there is only one.
    /// </summary>
    private protected void SelectDatabase(string name)
    {
        this.databases.Add(name);
        if (this.databases.Count > 1)
        {
            throw new ConversionException(
                $"The script contains several databases: {string.Join(", ", this.databases)}. Create a script with only one.");
        }
    }

    private static void Execute(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 0;
        using var registration = cancellationToken.Register(command.Cancel);
        command.ExecuteNonQuery();
    }

    private static string Shorten(string header) => header.Length > 150 ? $"{header[..150]}..." : header;

    [GeneratedRegex(@"/\*M?!\d*|\*/|\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(
        """^CREATE (?:.* )??(VIEW|TRIGGER|FUNCTION|PROCEDURE) (?:IF NOT EXISTS )?(?:(?:"[^"]*"|`[^`]*`|[\w$]+)\.)?(?:"([^"]+)"|`([^`]+)`|([\w$]+))""",
        RegexOptions.IgnoreCase)]
    private static partial Regex OtherObject();

    private void CreateDatabase(CancellationToken cancellationToken)
    {
        using var server = this.Connect(null);
        server.Open();
        try
        {
            Execute(server, this.CreateDatabaseSql, cancellationToken);
            this.isCreated = true;
        }
        catch (DbException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ConversionException($"The temporary database can't be created on the server: {ex.Message}", ex);
        }
    }

    private void Run(DbConnection connection, ScriptReader reader, string statement, CancellationToken cancellationToken)
    {
        var header = string.Join(
            ' ',
            Spaces().Split(statement[..Math.Min(statement.Length, HeaderLength)]).Where(part => part.Length > 0));
        var handling = this.GetHandling(header);
        if (handling == Handling.NotSupported)
        {
            throw new ConversionException($"The script contains a statement that is not supported: {Shorten(header)}");
        }

        if (handling == Handling.Skip)
        {
            this.AddSkippedObject(header);
            return;
        }

        try
        {
            this.Run(connection, reader, statement, header, cancellationToken);
        }
        catch (DbException ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (handling != Handling.Try)
            {
                throw new ConversionException($"The script can't be run on the server: {ex.Message}\n\n{Shorten(header)}", ex);
            }

            this.AddSkippedObject(header);
        }
    }

    private void AddSkippedObject(string header)
    {
        if (OtherObject().Match(header) is { Success: true } match)
        {
            var type = match.Groups[1].Value.ToUpperInvariant() switch
            {
                "VIEW" => "View",
                "TRIGGER" => "Trigger",
                "FUNCTION" => "Function",
                _ => "Stored procedure"
            };
            this.skippedObjects.Add($"{type} {match.Groups[2].Value}{match.Groups[3].Value}{match.Groups[4].Value}");
        }
    }
}
