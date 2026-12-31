// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.MySql;

using System.Data.Common;
using System.Text.RegularExpressions;

using MySqlConnector;

using YAF.DbConverter.Sql;

/// <summary>
/// Reads a script for MySQL or MariaDB, such as the ones of mysqldump and phpMyAdmin.
/// </summary>
internal sealed partial class RestoredMySqlScript(string connectionString, string path, ICollection<string> warnings)
    : RestoredScript(path, true, warnings)
{
    private const string Name = @"(?>`(?:[^`]|``)*`|[\w$]+)";

    /// <summary>A name, with the one of the database before it if there is one.</summary>
    private const string FullName = $@"(?<database>{Name} ?\. ?)?{Name}";

    private readonly MySqlConnectionStringBuilder settings = new(connectionString)
    {
        Pooling = false, AllowUserVariables = true
    };

    public override string ConnectionString => this.GetConnectionString(this.DatabaseName);

    protected override string CreateDatabaseSql => $"CREATE DATABASE {this.DatabaseName} CHARACTER SET utf8mb4";

    /// <summary>Gets the settings for scripts that do not set them. They could contain dates like 0000-00-00.</summary>
    protected override string StartSql =>
        "SET SESSION sql_mode = 'NO_AUTO_VALUE_ON_ZERO', foreign_key_checks = 0, unique_checks = 0, autocommit = 0, net_read_timeout = 3600";

    protected override string EndSql => "COMMIT";

    protected override string GetDropDatabaseSql(DbConnection server) => $"DROP DATABASE IF EXISTS {this.DatabaseName}";

    protected override DbConnection Connect(string? database) =>
        new MySqlConnection(this.GetConnectionString(database ?? string.Empty));

    protected override SqlDatabase OpenDatabase() => new MySqlDatabase(this.ConnectionString);

    private protected override Handling GetHandling(string header)
    {
        if (UseCommand().Match(header) is { Success: true } use)
        {
            this.SelectDatabase(use.Groups[1].Value.Trim('`'));
            return Handling.Skip;
        }

        if (header.StartsWith("SET ", StringComparison.OrdinalIgnoreCase))
        {
            return GetSetHandling(header);
        }

        if (TableStatement().Match(header) is { Success: true } statement)
        {
            return statement.Groups["database"].Success
                       ? throw new ConversionException(
                             $"The script contains the name of a database before the one of a table: {statement.Value}. Create it without the names of databases.")
                       : Handling.Run;
        }

        return header.Length == 0 || SkippedStatement().IsMatch(header) ? Handling.Skip : Handling.NotSupported;
    }

    private static Handling GetSetHandling(string header)
    {
        var characterSet = NamesCommand().Match(header).Groups[1].Value;
        if (characterSet.Length > 0 && !characterSet.StartsWith("utf8", StringComparison.OrdinalIgnoreCase)
                                    && !characterSet.Equals("binary", StringComparison.OrdinalIgnoreCase))
        {
            throw new ConversionException(
                $"The script uses the character set {characterSet}. Create it again, with the option --default-character-set=utf8mb4 of mysqldump.");
        }

        // The client already uses UTF-8, and the settings of the server must not be changed.
        return SkippedSetting().IsMatch(header) ? Handling.Skip : Handling.Try;
    }

    [GeneratedRegex("^USE (.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex UseCommand();

    [GeneratedRegex(@"^SET NAMES '?(\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex NamesCommand();

    [GeneratedRegex(
        "NAMES|CHARACTER|COLLATION|GLOBAL|PERSIST|PASSWORD|SQL_LOG_BIN|GTID|ROLE|AUTOCOMMIT",
        RegexOptions.IgnoreCase)]
    private static partial Regex SkippedSetting();

    [GeneratedRegex(
        "^(?:(?:CREATE TABLE|CREATE OR REPLACE TABLE|ALTER TABLE|DROP TABLE|INSERT|REPLACE)(?: (?:IF NOT EXISTS|IF EXISTS|IGNORE|INTO|DELAYED|LOW_PRIORITY|HIGH_PRIORITY)\\b)* "
        + $"{FullName}(?! ?[.,])|CREATE (?:UNIQUE |FULLTEXT |SPATIAL )?INDEX .*? ON {FullName})",
        RegexOptions.IgnoreCase)]
    private static partial Regex TableStatement();

    /// <summary>
    /// All views, triggers, procedures, users and databases, and statements that have no effect on the rows.
    /// </summary>
    [GeneratedRegex(
        @"^(?:(?:CREATE|ALTER|DROP) (?!TABLE|INDEX|UNIQUE|FULLTEXT|SPATIAL|TEMPORARY)|(?:GRANT|REVOKE|LOCK|UNLOCK|FLUSH|ANALYZE|OPTIMIZE|START TRANSACTION|BEGIN|COMMIT|SELECT|SHOW|PREPARE|EXECUTE|DEALLOCATE)\b|\\-)",
        RegexOptions.IgnoreCase)]
    private static partial Regex SkippedStatement();

    private string GetConnectionString(string database) =>
        new MySqlConnectionStringBuilder(this.settings.ConnectionString) { Database = database }.ConnectionString;
}
