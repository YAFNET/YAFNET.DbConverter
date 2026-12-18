// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Tests;

using System.Globalization;

using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;

using Xunit;

using YAF.DbConverter.Sqlite;
using YAF.DbConverter.SqlServer;

/// <summary>
/// Converts a real forum and compares every value, without the code of the converter.
/// YAF_TEST_SOURCE is the connection string of a forum on SQL Server, and YAF_TEST_DESTINATION the SQLite file of
/// a newly installed forum. The file is copied and not changed. Without them the test is skipped.
/// </summary>
public class ForumTests
{
    [Fact]
    public void All_values_of_a_forum_are_kept()
    {
        var source = Environment.GetEnvironmentVariable("YAF_TEST_SOURCE");
        var template = Environment.GetEnvironmentVariable("YAF_TEST_DESTINATION");
        Assert.SkipWhen(source == null || template == null, "YAF_TEST_SOURCE or YAF_TEST_DESTINATION is not set");

        var path = Path.Combine(Path.GetTempPath(), $"forum_{Guid.NewGuid():N}.db");
        try
        {
            using (var original = new SqliteConnection($"Data Source={template};Pooling=False"))
            using (var copy = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                original.Open();
                copy.Open();
                original.BackupDatabase(copy);
            }

            ConversionResult result;
            using (var from = new SqlServerDatabase(source!))
            using (var to = SqliteDatabase.Open(path))
            {
                result = DatabaseConverter.Convert(
                    from,
                    to,
                    new ConversionOptions(ConversionMode.ReplaceData),
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            Assert.Empty(result.Warnings);
            Assert.True(result.Tables > 70);
            Compare(source!, path, result);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void Compare(string source, string path, ConversionResult result)
    {
        using var server = new SqlConnection(source);
        server.Open();
        using var file = new SqliteConnection($"Data Source={path};Pooling=False");
        file.Open();

        var tables = new List<string>();
        using (var command = new SqlCommand("SELECT name FROM sys.tables", server))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                tables.Add(reader.GetString(0));
            }
        }

        Assert.Equal(tables.Count, result.Tables);

        long rows = 0;
        foreach (var table in tables)
        {
            using var sourceCommand = new SqlCommand($"SELECT * FROM [{table}]", server);
            using var expected = sourceCommand.ExecuteReader();
            var columns = Enumerable.Range(0, expected.FieldCount).Select(expected.GetName).ToList();
            var expectedRows = new List<string>();
            while (expected.Read())
            {
                expectedRows.Add(
                    string.Join('|', columns.Select((_, i) => expected.IsDBNull(i) ? "NULL" : Format(expected.GetValue(i)))));
            }

            using var command = file.CreateCommand();
            command.CommandText = $"SELECT {string.Join(", ", columns.Select(column => $"[{column}]"))} FROM [{table}]";
            using var actual = command.ExecuteReader();
            var actualRows = new List<string>();
            while (actual.Read())
            {
                // Read the values with the same types as the forum does.
                actualRows.Add(
                    string.Join('|', columns.Select((_, i) => actual.IsDBNull(i) ? "NULL" : Format(Read(actual, i, expected.GetFieldType(i))))));
            }

            expectedRows.Sort(StringComparer.Ordinal);
            actualRows.Sort(StringComparer.Ordinal);
            Assert.True(expectedRows.SequenceEqual(actualRows), $"The rows of {table} are different");
            rows += actualRows.Count;
        }

        Assert.Equal(rows, result.Rows);
    }

    private static object Read(SqliteDataReader reader, int index, Type type) =>
        type == typeof(DateTime) ? reader.GetDateTime(index)
        : type == typeof(Guid) ? reader.GetGuid(index)
        : type == typeof(bool) ? reader.GetBoolean(index)
        : reader.GetValue(index);

    private static string Format(object value) =>
        value switch
        {
            DateTime date => date.Ticks.ToString(CultureInfo.InvariantCulture),
            byte[] bytes => Convert.ToHexString(bytes),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)!
        };
}
