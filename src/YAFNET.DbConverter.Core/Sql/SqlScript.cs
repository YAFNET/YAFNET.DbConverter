// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sql;

using System.Text;

using YAF.DbConverter.Schema;

/// <summary>
/// Writes a script that creates the tables and rows in an empty database.
/// </summary>
internal sealed class SqlScript : SqlWriter
{
    private readonly ScriptDialect dialect;

    private readonly string path;

    private readonly string temporaryPath;

    private StreamWriter? writer;

    private long longestStatement;

    private long lastNumber;

    public SqlScript(ScriptDialect dialect, string path)
    {
        this.dialect = dialect;
        this.path = FilePaths.GetNewFile(path);
        this.temporaryPath = FilePaths.GetTemporaryFile(this.path);
    }

    private protected override SqlDialect Dialect => this.dialect;

    public override string GetIdentity() => FilePaths.GetIdentity(this.path);

    public override void Begin(bool isForum, ICollection<string> warnings)
    {
        base.Begin(isForum, warnings);

        this.writer = new StreamWriter(this.temporaryPath, false, new UTF8Encoding(false), 1 << 16) { NewLine = "\n" };
        this.writer.WriteLine("-- Created by YAFNET.DbConverter");
        this.WriteText(this.dialect.GetScriptStart(Path.GetFileName(this.path)));
    }

    public override void Commit()
    {
        foreach (var statement in this.GetFinalStatements())
        {
            this.WriteText(this.dialect.GetOptional(statement));
        }

        this.WriteText(this.dialect.GetScriptEnd());
        this.writer!.Dispose();
        File.Move(this.temporaryPath, this.path, true);

        this.ReportChanges();
        if (this.dialect.GetLengthWarning(this.longestStatement) is { } warning)
        {
            this.Warnings.Add(warning);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && this.writer != null)
        {
            this.writer.Dispose();
            File.Delete(this.temporaryPath);
        }

        base.Dispose(disposing);
    }

    private protected override void Execute(string sql)
    {
        this.longestStatement = Math.Max(this.longestStatement, sql.Length);
        this.writer!.Write(sql);
        this.writer.WriteLine(';');
        this.writer.WriteLine();
    }

    private protected override void WriteRows(
        TableDefinition table,
        IReadOnlyList<ColumnDefinition> columns,
        IEnumerable<object?[]> rows)
    {
        var number = columns.Select((column, i) => column.IsIdentity ? i : -1).Max();
        this.lastNumber = 0;

        foreach (var sql in this.dialect.CreateInserts(this.dialect.Quote(table.Name), columns, FindLastNumber()))
        {
            this.Execute(sql);
        }

        IEnumerable<object?[]> FindLastNumber()
        {
            foreach (var row in rows)
            {
                if (number >= 0)
                {
                    this.lastNumber = Math.Max(this.lastNumber, Convert.ToInt64(row[number]));
                }

                yield return row;
            }
        }
    }

    private protected override void SetLastIdentity(TableDefinition table, ColumnDefinition column, long lastIdentity)
    {
        var last = Math.Max(this.lastNumber, lastIdentity);
        if (last > 0)
        {
            this.Execute(this.dialect.GetNumbering(table.Name, column.Name, last + 1));
        }
    }

    /// <summary>
    /// Writes text of the program itself, which has the line breaks of the system it was built on.
    /// </summary>
    private void WriteText(string text)
    {
        this.writer!.WriteLine(text.ReplaceLineEndings("\n"));
        this.writer.WriteLine();
    }
}
