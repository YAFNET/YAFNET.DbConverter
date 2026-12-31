// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Tests;

using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;

using Xunit;

using YAF.DbConverter.Sqlite;
using YAF.DbConverter.SqlServer;

/// <summary>
/// A temporary SQL Server database, and a SQLite file to convert it to.
/// The server is set with the environment variable MSSQL_TEST_CONNECTION, without it these tests are skipped.
/// </summary>
public sealed class TestServer : IDisposable
{
    private readonly string name = $"converter_{Guid.NewGuid():N}";

    private readonly string server;

    public TestServer(params string[] statements)
    {
        this.server = Environment.GetEnvironmentVariable("MSSQL_TEST_CONNECTION") ?? string.Empty;
        Assert.SkipWhen(this.server.Length == 0, "MSSQL_TEST_CONNECTION is not set");

        Execute(this.server, $"CREATE DATABASE [{this.name}]");
        this.ConnectionString = new SqlConnectionStringBuilder(this.server)
        {
            InitialCatalog = this.name, Pooling = false
        }.ConnectionString;
        foreach (var statement in statements)
        {
            Execute(this.ConnectionString, statement);
        }
    }

    public string ConnectionString { get; } = string.Empty;

    public string Path { get; } =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"converter_{Guid.NewGuid():N}.db");

    public ConversionResult CreateTables(ConversionOptions? options = null)
    {
        using var source = new SqlServerDatabase(this.ConnectionString);
        using var destination = SqliteDatabase.Create(this.Path);
        return DatabaseConverter.Convert(
            source,
            destination,
            options ?? new ConversionOptions(ConversionMode.CreateTables),
            cancellationToken: TestContext.Current.CancellationToken);
    }

    public ConversionResult ReplaceData(Action<ConversionProgress>? progress = null, CancellationToken token = default)
    {
        using var source = new SqlServerDatabase(this.ConnectionString);
        using var destination = SqliteDatabase.Open(this.Path);
        return DatabaseConverter.Convert(
            source,
            destination,
            new ConversionOptions(ConversionMode.ReplaceData),
            progress,
            token);
    }

    /// <summary>
    /// Runs statements in the SQLite database, and returns the first value of the last one.
    /// </summary>
    public object? Query(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={this.Path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = command.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    public void Dispose()
    {
        File.Delete(this.Path);
        if (this.ConnectionString.Length > 0)
        {
            Execute(this.server, $"ALTER DATABASE [{this.name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{this.name}]");
        }
    }

    private static void Execute(string connectionString, string sql)
    {
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        using var command = new SqlCommand(sql, connection);
        command.ExecuteNonQuery();
    }
}
