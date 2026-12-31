// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sql;

using System.Text;

using YAF.DbConverter.Schema;

/// <summary>
/// The SQL of a type of database whose backups are scripts.
/// </summary>
internal abstract class ScriptDialect : SqlDialect
{
    private const int MaxStatementLength = 1024 * 1024;

    public abstract void AppendLiteral(StringBuilder sql, object? value);

    /// <summary>
    /// Gets the statement to set the next number of an identity column.
    /// </summary>
    public abstract string GetNumbering(string table, string column, long next);

    /// <summary>
    /// Gets a statement that does not stop a script if it fails, if that is possible.
    /// </summary>
    public virtual string GetOptional(OptionalStatement statement) => $"{statement.Sql};";

    public abstract string GetScriptStart(string fileName);

    public abstract string GetScriptEnd();

    /// <summary>
    /// Gets a warning if a statement is too long for the usual settings of the server, otherwise null.
    /// </summary>
    public virtual string? GetLengthWarning(long longestStatement) => null;

    /// <summary>
    /// Creates statements for all rows, with many rows in each.
    /// </summary>
    /// <param name="table">The quoted name of the table.</param>
    /// <param name="columns">The columns.</param>
    /// <param name="rows">The rows.</param>
    public IEnumerable<string> CreateInserts(
        string table,
        IReadOnlyList<ColumnDefinition> columns,
        IEnumerable<object?[]> rows)
    {
        var start = $"INSERT INTO {table} ({this.QuoteList(columns.Select(column => column.Name))}) VALUES\n";
        var sql = new StringBuilder(start);
        foreach (var row in rows)
        {
            sql.Append(sql.Length == start.Length ? "(" : ",\n(");
            for (var i = 0; i < row.Length; i++)
            {
                if (i > 0)
                {
                    sql.Append(',');
                }

                this.AppendLiteral(sql, row[i]);
            }

            sql.Append(')');
            if (sql.Length >= MaxStatementLength)
            {
                yield return sql.ToString();
                sql.Clear().Append(start);
            }
        }

        if (sql.Length > start.Length)
        {
            yield return sql.ToString();
        }
    }
}
