// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

using System.Data.Common;
using System.Globalization;
using System.Text.Json;

using Autofac;
using Autofac.Extensions.DependencyInjection;

using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using MySql.Data.MySqlClient;

using Npgsql;

using YAF.Configuration;
using YAF.Core.Context;
using YAF.Core.Extensions;
using YAF.Core.Services;
using YAF.DbConverter.Forum;
using YAF.Types.Interfaces;

// Creates the tables of an empty forum with YAF.NET itself. This is a program of its own, as YAF.NET needs other
// versions of some libraries than the converter, and only supports one forum per process. The request is read from the
// standard input, as everyone can see the arguments of a process, but it contains a password.
await using var output = new StreamWriter(Console.OpenStandardOutput());
await using var errors = new StreamWriter(Console.OpenStandardError());

// YAF.NET writes all statements to the console.
Console.SetOut(TextWriter.Null);

try
{
    var request = JsonSerializer.Deserialize<InstallRequest>(await Console.In.ReadToEndAsync())!;
    var (provider, factory) = GetProvider(request.Type);
    StartServices(request, provider, factory);

    var info = BoardContext.Current.Get<BoardInfo>();
    var version = info.AppVersion.ToString(CultureInfo.InvariantCulture);
    if (request.Version != version)
    {
        await output.WriteAsync(
            $"The source forum has the database version {request.Version ?? "unknown"}, but the new one would have {version}. Update the source forum to YAF.NET {info.AppVersionName} first, or install the new forum yourself.");
        return ExitCodes.WrongVersion;
    }

    BoardContext.Current.Get<InstallService>().InitializeDatabase();
    SqliteConnection.ClearAllPools();
    return ExitCodes.Success;
}
catch (Exception ex)
{
    await output.WriteAsync(ex.GetBaseException().Message);
    await errors.WriteAsync(ex.ToString());
    return ExitCodes.Failure;
}

static (string Name, DbProviderFactory Factory) GetProvider(string type) =>
    type switch
    {
        "SQL Server" => (YAF.Data.SqlServer.SqlServerDbAccess.ProviderTypeName, SqlClientFactory.Instance),
        "PostgreSQL" => (YAF.Data.PostgreSQL.PostgreSQLDbAccess.ProviderTypeName, NpgsqlFactory.Instance),
        "MySQL / MariaDB" => (YAF.Data.MySql.MySqlDbAccess.ProviderTypeName, MySqlClientFactory.Instance),
        "SQLite" => (YAF.Data.Sqlite.SqliteDbAccess.ProviderTypeName, SqliteFactory.Instance),
        _ => throw new ArgumentException($"The type of database {type} is unknown.", nameof(type))
    };

// Like the start of the website, but without a web server.
static void StartServices(InstallRequest request, string provider, DbProviderFactory factory)
{
    const string Owner = "dbo";
    const int Timeout = 99999;

    var webRoot = Directory.CreateDirectory(Path.Combine(request.Folder, "wwwroot")).FullName;
    var builder = WebApplication.CreateBuilder(
        new WebApplicationOptions { ContentRootPath = request.Folder, WebRootPath = webRoot });
    builder.Configuration.AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = request.ConnectionString,
            ["BoardConfiguration:BoardID"] = "1",
            ["BoardConfiguration:CategoryID"] = "0",
            ["BoardConfiguration:ConnectionProviderName"] = provider,
            ["BoardConfiguration:DatabaseObjectQualifier"] = request.Prefix,
            ["BoardConfiguration:DatabaseOwner"] = Owner,
            ["BoardConfiguration:SqlCommandTimeout"] = Timeout.ToString(CultureInfo.InvariantCulture)
        });
    builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());
    builder.Host.ConfigureContainer<ContainerBuilder>(
        (_, container) =>
        {
            container.RegisterYafModules();

            // The modules of all databases are loaded, and the last factory is used.
            container.RegisterInstance(factory).As<DbProviderFactory>().ExternallyOwned();
        });
    builder.Services.AddRazorPages();
    builder.Services.AddYafCore(builder.Configuration, "/");
    builder.Build().RegisterAutofac();

    // YAF.NET uses both, the website copies them in its middleware.
    Config.DatabaseObjectQualifier = request.Prefix;
    Config.DatabaseOwner = Owner;
    Config.SqlCommandTimeout = Timeout;
}
