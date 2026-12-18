// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Tests;

using System.Data.Common;
using System.Globalization;

using Xunit;

/// <summary>
/// Converts a real forum in all directions and compares every value, without the code of the converter.
/// YAF_TEST_SOURCE is the connection string of a forum on SQL Server, which is only read. YAF_TEST_SQLSERVER,
/// YAF_TEST_POSTGRESQL, YAF_TEST_MYSQL, YAF_TEST_MARIADB and YAF_TEST_SQLITE are other forums of the same version,
/// whose data is replaced. Tests without a forum are skipped.
/// </summary>
public class ForumTests
{
    public static TheoryData<Server, Server> Directions
    {
        get
        {
            var data = new TheoryData<Server, Server>();
            foreach (var first in Enum.GetValues<Server>())
            {
                foreach (var second in Enum.GetValues<Server>())
                {
                    data.Add(first, second);
                }
            }

            return data;
        }
    }

    /// <summary>
    /// Converts the source to the first type and from there to the second, or only once if they are the same.
    /// </summary>
    [Theory]
    [MemberData(nameof(Directions))]
    public void All_values_of_a_forum_are_kept(Server first, Server second)
    {
        var source = GetLocation("YAF_TEST_SOURCE");
        var middle = GetLocation($"YAF_TEST_{first.ToString().ToUpperInvariant()}");
        var destination = GetLocation($"YAF_TEST_{second.ToString().ToUpperInvariant()}");

        var result = Convert(Server.SqlServer, source, first, middle);
        if (first != second)
        {
            result = Convert(first, middle, second, destination);
        }

        // YAF uses the type datetime without fractions of a second on MySQL, and SQL Server has steps of 1/300 second.
        var tolerance = new[] { first, second }.Any(server => server is Server.MySql or Server.MariaDb)
                            ? TimeSpan.FromSeconds(1)
                            : TimeSpan.FromMilliseconds(5);
        Compare(source, second, destination, tolerance, result);
    }

    private static string GetLocation(string variable)
    {
        var location = Environment.GetEnvironmentVariable(variable);
        Assert.SkipWhen(location == null, $"{variable} is not set");
        return location!;
    }

    private static ConversionResult Convert(Server source, string sourceLocation, Server destination, string destinationLocation)
    {
        using var from = TestDatabase.GetDatabaseType(source).OpenSource(sourceLocation);
        using var to = TestDatabase.GetDatabaseType(destination).OpenDestination(destinationLocation, ConversionMode.ReplaceData);
        var result = DatabaseConverter.Convert(
            from,
            to,
            new ConversionOptions(ConversionMode.ReplaceData),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.All(result.Warnings, warning => Assert.Contains("Dates were rounded", warning));
        return result;
    }

    private static void Compare(
        string source,
        Server server,
        string destination,
        TimeSpan tolerance,
        ConversionResult result)
    {
        using var expected = TestDatabase.Connect(Server.SqlServer, source);
        using var actual = TestDatabase.Connect(server, destination);

        var tables = Query(expected, "SELECT name FROM sys.tables", row => row.GetString(0));
        Assert.True(tables.Count > 70);
        Assert.Equal(tables.Count, result.Tables);

        long count = 0;
        foreach (var table in tables)
        {
            var columns = Query(
                expected,
                $"SELECT c.name, t.name FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id WHERE c.object_id = OBJECT_ID('{table}')",
                row => (Name: row.GetString(0), Type: row.GetString(1)));
            var names = string.Join(", ", columns.Select(column => $"\"{column.Name}\""));
            var sql = $"SELECT {names} FROM \"{table}\"";

            var expectedRows = Read(expected, sql);
            var actualRows = Read(actual, server is Server.MySql or Server.MariaDb ? sql.Replace('"', '`') : sql);
            count += actualRows.Count;

            Assert.Equal(expectedRows.Count, actualRows.Count);
            foreach (var (one, other) in expectedRows.Zip(actualRows))
            {
                Assert.True(one.Values == other.Values, $"{table}: {one.Values} is {other.Values}");
                Assert.True(
                    one.Dates.Zip(other.Dates).All(
                        dates => dates.First == dates.Second || (dates.First - dates.Second)?.Duration() <= tolerance),
                    $"{table}: the dates of {one.Values} are different");
            }

            List<(string Values, DateTime?[] Dates)> Read(DbConnection connection, string query)
            {
                var rows = Query(
                    connection,
                    query,
                    row => (
                        Values: string.Join('|', columns.Select((column, i) => column.Type.Contains("date") ? "date" : row.IsDBNull(i) ? "NULL" : Format(row, i, column.Type))),
                        Dates: columns.Select((column, i) => column.Type.Contains("date") && !row.IsDBNull(i) ? row.GetDateTime(i) : (DateTime?)null).ToArray()));
                return rows.OrderBy(row => row.Values, StringComparer.Ordinal).ThenBy(row => row.Dates.Max()).ToList();
            }
        }

        Assert.Equal(count, result.Rows);
    }

    private static string Format(DbDataReader row, int index, string type) =>
        type switch
        {
            "bit" => System.Convert.ToBoolean(row.GetValue(index), CultureInfo.InvariantCulture).ToString(),
            "uniqueidentifier" => row.GetGuid(index).ToString(),
            _ => row.GetValue(index) switch
            {
                byte[] bytes => System.Convert.ToHexString(bytes),
                var value => System.Convert.ToString(value, CultureInfo.InvariantCulture)!
            }
        };

    private static List<T> Query<T>(DbConnection connection, string sql, Func<DbDataReader, T> read)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
        {
            rows.Add(read(reader));
        }

        return rows;
    }
}
