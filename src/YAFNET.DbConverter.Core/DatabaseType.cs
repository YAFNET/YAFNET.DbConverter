// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter;

using Microsoft.Data.SqlClient;

using MySqlConnector;

using Npgsql;

using YAF.DbConverter.MySql;
using YAF.DbConverter.PostgreSql;
using YAF.DbConverter.Sql;
using YAF.DbConverter.Sqlite;
using YAF.DbConverter.SqlServer;

/// <summary>
/// The settings to connect to a server.
/// </summary>
public sealed record ServerConnection(string Server, string User, string Password)
{
    /// <summary>Gets the port, null for the usual one.</summary>
    public uint? Port { get; init; }

    public string? Database { get; init; }

    /// <summary>Gets a value indicating whether the Windows user is used. Only for SQL Server.</summary>
    public bool UsesIntegratedSecurity { get; init; }

    /// <summary>Gets a value indicating whether self-signed certificates are accepted. Only for SQL Server.</summary>
    public bool TrustsServerCertificate { get; init; }
}

/// <summary>
/// A type of database the converter supports.
/// </summary>
public sealed class DatabaseType
{
    private readonly Func<string, SqlDatabase>? open;

    private readonly Func<string, string?, IDestinationDatabase>? createBackup;

    private readonly Func<string, string, ICollection<string>, ISourceDatabase>? restoreBackup;

    private readonly Func<string, ServerConnection>? parse;

    private readonly Func<ServerConnection, string>? format;

    private readonly string? databasesSql;

    private DatabaseType(
        string name,
        string example,
        Func<string, SqlDatabase> open,
        Func<string, ServerConnection>? parse = null,
        Func<ServerConnection, string>? format = null,
        string? databasesSql = null)
    {
        this.Name = name;
        this.Example = example;
        this.open = open;
        this.parse = parse;
        this.format = format;
        this.databasesSql = databasesSql;
    }

    /// <summary>
    /// Creates a type of backup file.
    /// </summary>
    private DatabaseType(
        string name,
        string extension,
        DatabaseType server,
        Func<string, string?, IDestinationDatabase> createBackup,
        Func<string, string, ICollection<string>, ISourceDatabase> restoreBackup)
    {
        this.Name = name;
        this.Example = $"yafnet{extension}";
        this.FileExtensions = [extension];
        this.SourceServer = server;
        this.createBackup = createBackup;
        this.restoreBackup = restoreBackup;
    }

    public static DatabaseType SqlServer { get; } = new(
        "SQL Server",
        "Data Source=server;Initial Catalog=yafnet;Integrated Security=True",
        text => new SqlServerDatabase(text),
        ParseSqlServer,
        FormatSqlServer,
        "SELECT name FROM sys.databases WHERE database_id > 4 AND state = 0 AND HAS_DBACCESS(name) = 1 ORDER BY name")
    {
        ServerExample = "Data Source=server;Integrated Security=True"
    };

    public static DatabaseType PostgreSql { get; } = new(
        "PostgreSQL",
        "Server=server;Port=5432;User Id=postgres;Password=...;Database=yafnet",
        text => new PostgreSqlDatabase(text),
        ParsePostgreSql,
        FormatPostgreSql,
        "SELECT datname::text FROM pg_database WHERE NOT datistemplate AND datallowconn ORDER BY datname")
    {
        ServerExample = "Server=server;Port=5432;User Id=postgres;Password=...", DefaultPort = 5432
    };

    public static DatabaseType MySql { get; } = new(
        "MySQL / MariaDB",
        "Server=server;Port=3306;User Id=root;Password=...;Database=yafnet",
        text => new MySqlDatabase(text),
        ParseMySql,
        FormatMySql,
        "SELECT SCHEMA_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME NOT IN ('information_schema', 'mysql', 'performance_schema', 'sys') ORDER BY SCHEMA_NAME")
    {
        ServerExample = "Server=server;Port=3306;User Id=root;Password=...", DefaultPort = 3306
    };

    public static DatabaseType Sqlite { get; } = new("SQLite", "yafnet.db", SqliteDatabase.Open)
    {
        FileExtensions = [".db", ".sqlite", ".sqlite3"]
    };

    public static DatabaseType SqlServerBackup { get; } = new(
        "SQL Server backup file",
        ".bak",
        SqlServer,
        (path, server) => new SqlServerBackup(server ?? throw CreateMissingServerException(SqlServer), path),
        (path, server, warnings) => new RestoredSqlServerBackup(server, path, warnings)) { DestinationServer = SqlServer };

    public static DatabaseType PostgreSqlScript { get; } = new(
        "PostgreSQL script",
        ".sql",
        PostgreSql,
        (path, _) => new SqlScript(new PostgreSqlDialect(), path),
        (path, server, warnings) => new RestoredPostgreSqlScript(server, path, warnings));

    public static DatabaseType MySqlScript { get; } = new(
        "MySQL / MariaDB script",
        ".sql",
        MySql,
        (path, _) => new SqlScript(new MySqlDialect(), path),
        (path, server, warnings) => new RestoredMySqlScript(server, path, warnings));

    /// <summary>Gets all types. Each can be the source and the destination.</summary>
    public static IReadOnlyList<DatabaseType> All { get; } =
        [SqlServer, PostgreSql, MySql, Sqlite, SqlServerBackup, PostgreSqlScript, MySqlScript];

    public string Name { get; }

    /// <summary>Gets an example of a connection string or file.</summary>
    public string Example { get; }

    /// <summary>Gets an example of a connection string without a database.</summary>
    public string ServerExample { get; private init; } = string.Empty;

    /// <summary>Gets a value indicating whether the database is a file instead of a connection string.</summary>
    public bool IsFile => this.parse == null;

    /// <summary>
    /// Gets a value indicating whether this is a file that has to be restored before it can be used.
    /// As destination it always gets new tables.
    /// </summary>
    public bool IsBackup => this.createBackup != null;

    /// <summary>Gets the type of the server that is needed to read the backup, null if there is none.</summary>
    public DatabaseType? SourceServer { get; }

    /// <summary>Gets the type of the server that is needed to create the backup, null if there is none.</summary>
    public DatabaseType? DestinationServer { get; private init; }

    /// <summary>Gets the extensions of the files, the usual one first.</summary>
    public IReadOnlyList<string> FileExtensions { get; private init; } = [];

    /// <summary>Gets the usual port, null if there is none to enter.</summary>
    public uint? DefaultPort { get; private init; }

    public override string ToString() => this.Name;

    /// <summary>
    /// Gets a text for messages, without the password.
    /// </summary>
    /// <param name="location">The connection string or file.</param>
    public string GetDisplayName(string location)
    {
        if (this.IsFile)
        {
            return location;
        }

        return this.ParseConnectionString(location) is { } connection
                   ? $"{connection.Database} on {connection.Server}"
                   : "the destination";
    }

    /// <summary>
    /// Opens a database to read it.
    /// </summary>
    /// <param name="location">The connection string or file.</param>
    /// <param name="server">
    /// The connection string if <see cref="SourceServer"/> is needed. The backup is restored there to a temporary
    /// database, which is deleted at the end.
    /// </param>
    /// <param name="warnings">The list for everything the user should know about a backup.</param>
    public ISourceDatabase OpenSource(string location, string? server = null, ICollection<string>? warnings = null)
    {
        if (this.restoreBackup == null)
        {
            return this.Open(location);
        }

        if (server == null)
        {
            throw CreateMissingServerException(this.SourceServer!);
        }

        return CheckConnectionString(() => this.restoreBackup(location, server, warnings ?? []));
    }

    /// <summary>
    /// Opens a database to write it.
    /// </summary>
    /// <param name="location">The connection string or file.</param>
    /// <param name="mode">A file is created for new tables. On a server the database must already exist.</param>
    /// <param name="server">The connection string if <see cref="DestinationServer"/> is needed.</param>
    public IDestinationDatabase OpenDestination(string location, ConversionMode mode, string? server = null)
    {
        if (this.createBackup != null)
        {
            return CheckConnectionString(() => this.createBackup(location, server));
        }

        return this.IsFile && mode == ConversionMode.CreateTables
                   ? SqliteDatabase.Create(location)
                   : this.Open(location);
    }

    /// <summary>
    /// Reads the names of the databases of a server.
    /// </summary>
    public IReadOnlyList<string> ReadDatabaseNames(ServerConnection connection)
    {
        // PostgreSQL always connects to a database, this one exists by default.
        var database = this == PostgreSql ? "postgres" : null;
        using var server = this.Open(this.CreateConnectionString(connection with { Database = database }));
        return [.. server.Query(this.databasesSql!, row => row.GetString(0))];
    }

    public string CreateConnectionString(ServerConnection connection) => this.format!(connection);

    /// <summary>
    /// Parses a connection string, null if it is not valid.
    /// </summary>
    public ServerConnection? ParseConnectionString(string connectionString)
    {
        try
        {
            return this.parse!(connectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private static ServerConnection ParseSqlServer(string text)
    {
        var builder = new SqlConnectionStringBuilder(text);
        return new ServerConnection(builder.DataSource, builder.UserID, builder.Password)
        {
            Database = builder.InitialCatalog,
            UsesIntegratedSecurity = builder.IntegratedSecurity,
            TrustsServerCertificate = builder.TrustServerCertificate
        };
    }

    private static string FormatSqlServer(ServerConnection connection)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = connection.Port == null ? connection.Server : $"{connection.Server},{connection.Port}",
            IntegratedSecurity = connection.UsesIntegratedSecurity,
            TrustServerCertificate = connection.TrustsServerCertificate
        };
        if (!connection.UsesIntegratedSecurity)
        {
            builder.UserID = connection.User;
            builder.Password = connection.Password;
        }

        if (connection.Database != null)
        {
            builder.InitialCatalog = connection.Database;
        }

        return builder.ConnectionString;
    }

    private static ServerConnection ParsePostgreSql(string text)
    {
        var builder = new NpgsqlConnectionStringBuilder(text);
        return new ServerConnection(builder.Host ?? string.Empty, builder.Username ?? string.Empty, builder.Password ?? string.Empty)
        {
            Port = (uint)builder.Port, Database = builder.Database
        };
    }

    private static string FormatPostgreSql(ServerConnection connection) =>
        new NpgsqlConnectionStringBuilder
        {
            Host = connection.Server,
            Port = (int)(connection.Port ?? 5432),
            Username = connection.User,
            Password = connection.Password,
            Database = connection.Database
        }.ConnectionString;

    private static ServerConnection ParseMySql(string text)
    {
        var builder = new MySqlConnectionStringBuilder(text);
        return new ServerConnection(builder.Server, builder.UserID, builder.Password)
        {
            Port = builder.Port, Database = builder.Database
        };
    }

    private static string FormatMySql(ServerConnection connection) =>
        new MySqlConnectionStringBuilder
        {
            Server = connection.Server,
            Port = connection.Port ?? 3306,
            UserID = connection.User,
            Password = connection.Password,
            Database = connection.Database ?? string.Empty
        }.ConnectionString;

    private static ConversionException CreateMissingServerException(DatabaseType server) =>
        new($"The connection string of a server is missing ({server.Name}).");

    private SqlDatabase Open(string location) => CheckConnectionString(() => this.open!(location));

    private static T CheckConnectionString<T>(Func<T> open)
    {
        try
        {
            return open();
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException)
        {
            // With an unquoted semicolon in the password, the message contains the rest of it.
            throw new ConversionException($"The connection string is not valid: {ex.Message}", ex) { IsConfidential = true };
        }
    }
}
