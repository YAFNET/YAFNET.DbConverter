// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.PostgreSql;

using System.Data.Common;
using System.Text.RegularExpressions;

using Npgsql;

using YAF.DbConverter.Sql;

/// <summary>
/// Reads a script for PostgreSQL, such as the ones of pg_dump.
/// </summary>
internal sealed partial class RestoredPostgreSqlScript(string connectionString, string path, ICollection<string> warnings)
    : RestoredScript(path, false, warnings)
{
    private readonly NpgsqlConnectionStringBuilder settings = new(connectionString) { Pooling = false };

    public override string ConnectionString => this.GetConnectionString(this.DatabaseName);

    protected override string CreateDatabaseSql =>
        $"CREATE DATABASE {this.DatabaseName} ENCODING 'UTF8' TEMPLATE template0";

    /// <summary>Gets the settings. The database is temporary, so it does not matter if rows are lost in a crash.</summary>
    protected override string StartSql => "SET synchronous_commit = off; SET statement_timeout = 0";

    protected override string EndSql => "ANALYZE";

    protected override string GetDropDatabaseSql(DbConnection server) =>
        $"DROP DATABASE IF EXISTS {this.DatabaseName}{(((NpgsqlConnection)server).PostgreSqlVersion.Major >= 13 ? " WITH (FORCE)" : string.Empty)}";

    protected override DbConnection Connect(string? database) =>
        new NpgsqlConnection(this.GetConnectionString(database ?? this.settings.Database ?? "postgres"));

    protected override SqlDatabase OpenDatabase() =>
        new PostgreSqlDatabase(this.ConnectionString);

    private protected override void CheckFormat(ScriptReader reader)
    {
        // This is the default of pgAdmin.
        if (reader.Continues("PGDMP"u8))
        {
            throw new ConversionException(
                $"""
                 The file has the format "custom" of PostgreSQL. Convert it to a script with this command, and select the script:

                 pg_restore --file=yafnet.sql "{this.FilePath}"
                 """);
        }
    }

    private protected override Handling GetHandling(string header)
    {
        if (ConnectCommand().Match(header) is { Success: true } connect)
        {
            this.SelectDatabase(connect.Groups[1].Value.Trim('"'));
            return Handling.Skip;
        }

        if (EncodingCommand().Match(header) is { Success: true } encoding)
        {
            return encoding.Groups[1].Value.ToUpperInvariant() is "UTF8" or "UTF-8" or "UNICODE"
                       ? Handling.Skip
                       : throw new ConversionException(
                             $"The script has the encoding {encoding.Groups[1].Value}. Create it again, with the option --encoding=UTF8 of pg_dump.");
        }

        if (SkippedStatement().IsMatch(header) || SkippedChange().IsMatch(header))
        {
            return Handling.Skip;
        }

        if (OptionalStatement().IsMatch(header))
        {
            return Handling.Try;
        }

        return TableStatement().IsMatch(header) ? Handling.Run : Handling.NotSupported;
    }

    private protected override void Run(
        DbConnection connection,
        ScriptReader reader,
        string statement,
        string header,
        CancellationToken cancellationToken)
    {
        // The header can be too short for all columns.
        if (!header.StartsWith("COPY ", StringComparison.OrdinalIgnoreCase) || !CopyEnd().IsMatch(statement))
        {
            base.Run(connection, reader, statement, header, cancellationToken);
            return;
        }

        using var writer = ((NpgsqlConnection)connection).BeginTextImport(statement);
        foreach (var row in reader.ReadCopyRows())
        {
            cancellationToken.ThrowIfCancellationRequested();
            writer.Write(row);
            writer.Write('\n');
        }
    }

    [GeneratedRegex("""^\\c(?:onnect)? (?:-reuse-previous=on )?("[^"]+"|[^ ]+)""")]
    private static partial Regex ConnectCommand();

    [GeneratedRegex(@"^SET (?:SESSION )?client_encoding (?:=|TO) '?([\w-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex EncodingCommand();

    [GeneratedRegex(@"\sFROM\s+STDIN\b[^""]*$", RegexOptions.IgnoreCase | RegexOptions.RightToLeft)]
    private static partial Regex CopyEnd();

    /// <summary>
    /// Views, triggers, rights, users and databases, and everything that deletes existing objects.
    /// </summary>
    [GeneratedRegex(
        @"^(?:\\|(?:DROP|GRANT|REVOKE|COMMENT|SECURITY|ANALYZE|VACUUM|REFRESH|REINDEX|BEGIN|START TRANSACTION|COMMIT|RESET|SET SESSION AUTHORIZATION|SET ROLE)\b"
        + @"|CREATE (?:OR REPLACE )?(?:(?:TEMP |TEMPORARY |RECURSIVE |MATERIALIZED )*VIEW|(?:CONSTRAINT |EVENT )?TRIGGER|RULE|POLICY|PROCEDURE|AGGREGATE|ROLE|USER|GROUP|DATABASE|TABLESPACE|PUBLICATION|SUBSCRIPTION|SERVER|FOREIGN|STATISTICS|TRANSFORM|LANGUAGE|PROCEDURAL|TRUSTED)\b"
        + @"|ALTER (?!TABLE|SEQUENCE|TYPE|INDEX|DOMAIN)|SELECT (?:pg_catalog\.)?lo)",
        RegexOptions.IgnoreCase)]
    private static partial Regex SkippedStatement();

    [GeneratedRegex(
        """^ALTER .* (?:OWNER TO (?:"[^"]*"|\S+)$|DROP (?:CONSTRAINT|DEFAULT|IDENTITY)|ROW LEVEL SECURITY|REPLICA IDENTITY|(?:ENABLE|DISABLE) (?:ALWAYS |REPLICA )?TRIGGER)""",
        RegexOptions.IgnoreCase)]
    private static partial Regex SkippedChange();

    /// <summary>
    /// Settings other versions may not have, and objects that could already exist or are not needed by the tables.
    /// </summary>
    [GeneratedRegex(
        @"^(?:SET |CREATE (?:SCHEMA|EXTENSION|(?:OR REPLACE )?FUNCTION|CAST|OPERATOR)\b)",
        RegexOptions.IgnoreCase)]
    private static partial Regex OptionalStatement();

    [GeneratedRegex(
        @"^(?:CREATE (?:UNLOGGED )?TABLE|CREATE (?:UNIQUE )?INDEX|CREATE (?:SEQUENCE|TYPE|DOMAIN|COLLATION)|ALTER|INSERT INTO|COPY|DO|SELECT (?:pg_catalog\.)?(?:setval|set_config))\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex TableStatement();

    private string GetConnectionString(string database) =>
        new NpgsqlConnectionStringBuilder(this.settings.ConnectionString) { Database = database }.ConnectionString;
}
