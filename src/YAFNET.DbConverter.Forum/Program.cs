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
using YAF.Types.Models;

// Creates the tables of an empty forum, or upgrades an old one, with YAF.NET itself. This is a program of its own, as YAF.NET needs other
// versions of some libraries than the converter, and only supports one forum per process. The request is read from the
// standard input, as everyone can see the arguments of a process, but it contains a password.
await using var output = new StreamWriter(Console.OpenStandardOutput());
await using var errors = new StreamWriter(Console.OpenStandardError());

// YAF.NET writes all statements to the console.
Console.SetOut(TextWriter.Null);

try
{
    var request = JsonSerializer.Deserialize<ForumRequest>(await Console.In.ReadToEndAsync())!;
    var (provider, factory) = GetProvider(request.Type);
    StartServices(request, provider, factory);

    var services = BoardContext.Current;
    if (request.IsUpgrade)
    {
        await services.Get<UpgradeService>().UpgradeAsync();

        // The upgrade of old versions renames the uploaded files, but they are not here.
        var files = await services.GetRepository<Attachment>().CountAsync(attachment => attachment.FileData == null);
        await output.WriteAsync(files.ToString(CultureInfo.InvariantCulture));
    }
    else
    {
        services.Get<InstallService>().InitializeDatabase();
    }

    SqliteConnection.ClearAllPools();
    return 0;
}
catch (Exception ex)
{
    await output.WriteAsync(ex.GetBaseException().Message);
    await errors.WriteAsync(ex.ToString());
    return 1;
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
static void StartServices(ForumRequest request, string provider, DbProviderFactory factory)
{
    const string Owner = "dbo";
    const int Timeout = 99999;

    var webRoot = Directory.CreateDirectory(Path.Combine(request.Folder, "wwwroot")).FullName;
    CopyResources(webRoot);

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

// The upgrade reads them, and silently skips some steps without them.
static void CopyResources(string webRoot)
{
    var folder = Directory.CreateDirectory(Path.Combine(webRoot, "resources")).FullName;
    foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "resources")))
    {
        File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
    }
}
