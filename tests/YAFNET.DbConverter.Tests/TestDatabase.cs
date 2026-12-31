// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Tests;

using System.Data.Common;
using System.Globalization;

using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;

using MySqlConnector;

using Npgsql;

using Xunit;

public enum Server
{
    SqlServer,
    PostgreSql,
    MySql,
    MariaDb,
    Sqlite
}

/// <summary>
/// A temporary empty database. The servers are set with environment variables such as POSTGRESQL_TEST_CONNECTION,
/// tests for the others are skipped.
/// </summary>
public sealed class TestDatabase : IDisposable
{
    private readonly Server server;

    private readonly string serverConnection = string.Empty;

    public TestDatabase(Server server)
    {
        this.server = server;
        this.Type = GetDatabaseType(server);

        if (server == Server.Sqlite)
        {
            this.Location = Path.Combine(Path.GetTempPath(), $"{this.Name}.db");
            return;
        }

        var variable = server switch
        {
            Server.SqlServer => "MSSQL_TEST_CONNECTION",
            Server.PostgreSql => "POSTGRESQL_TEST_CONNECTION",
            Server.MySql => "MYSQL_TEST_CONNECTION",
            _ => "MARIADB_TEST_CONNECTION"
        };
        this.serverConnection = Environment.GetEnvironmentVariable(variable) ?? string.Empty;
        Assert.SkipWhen(this.serverConnection.Length == 0, $"{variable} is not set");

        Execute(server, this.serverConnection, $"CREATE DATABASE {this.Name}");
        this.Location = $"{this.serverConnection};{(server == Server.SqlServer ? "Initial Catalog" : "Database")}={this.Name}";
    }

    public string Name { get; } = $"converter_{Guid.NewGuid():N}";

    public DatabaseType Type { get; }

    public string Location { get; }

    public static DatabaseType GetDatabaseType(Server server) =>
        server switch
        {
            Server.SqlServer => DatabaseType.SqlServer,
            Server.PostgreSql => DatabaseType.PostgreSql,
            Server.Sqlite => DatabaseType.Sqlite,
            _ => DatabaseType.MySql
        };

    public static DbConnection Connect(Server server, string location)
    {
        DbConnection connection = server switch
        {
            Server.SqlServer => new SqlConnection($"{location};Pooling=False"),
            Server.PostgreSql => new NpgsqlConnection($"{location};Pooling=False"),
            Server.Sqlite => new SqliteConnection($"Data Source={location};Pooling=False"),
            _ => new MySqlConnection($"{location};Pooling=False;Allow User Variables=True")
        };
        connection.Open();
        return connection;
    }

    /// <summary>
    /// Converts this database to another one.
    /// </summary>
    public ConversionResult ConvertTo(TestDatabase destination, ConversionMode mode)
    {
        using var from = this.Type.OpenSource(this.Location);
        using var to = destination.Type.OpenDestination(destination.Location, mode);
        return DatabaseConverter.Convert(
            from,
            to,
            new ConversionOptions(mode),
            cancellationToken: TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Runs a statement. Names can be written with double quotes for all databases.
    /// </summary>
    public void Execute(string sql)
    {
        Execute(this.server, this.Location, sql);
    }

    /// <summary>
    /// Runs a script like the program of the server does. The one of MySQL sends each statement on its own.
    /// </summary>
    public void ExecuteScript(string sql)
    {
        using var connection = Connect(this.server, this.Location);
        using var command = connection.CreateCommand();
        foreach (var part in this.server is Server.MySql or Server.MariaDb ? sql.Trim().Split(";\n\n") : [sql])
        {
            command.CommandText = part;
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Reads all rows, with the values separated by a vertical line.
    /// </summary>
    public string Query(string sql)
    {
        using var connection = Connect(this.server, this.Location);
        using var command = connection.CreateCommand();
        command.CommandText = Translate(this.server, sql);
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(
                string.Join(
                    '|',
                    Enumerable.Range(0, reader.FieldCount)
                        .Select(i => reader.IsDBNull(i) ? "NULL" : string.Create(CultureInfo.InvariantCulture, $"{reader.GetValue(i)}"))));
        }

        return string.Join('\n', rows);
    }

    public void Dispose()
    {
        if (this.server == Server.Sqlite)
        {
            File.Delete(this.Location);
        }
        else if (this.Location != null)
        {
            Execute(
                this.server,
                this.serverConnection,
                this.server switch
                {
                    Server.SqlServer => $"DROP DATABASE {this.Name}",
                    Server.PostgreSql => $"DROP DATABASE {this.Name} WITH (FORCE)",
                    _ => $"DROP DATABASE {this.Name}"
                });
        }
    }

    private static string Translate(Server server, string sql) =>
        server is Server.MySql or Server.MariaDb ? sql.Replace('"', '`') : sql;

    private static void Execute(Server server, string location, string sql)
    {
        using var connection = Connect(server, location);
        using var command = connection.CreateCommand();
        command.CommandText = Translate(server, sql);
        command.ExecuteNonQuery();
    }
}
