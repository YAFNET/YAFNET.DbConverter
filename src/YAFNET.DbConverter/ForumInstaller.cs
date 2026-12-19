// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.UI;

using System.Diagnostics;
using System.Text;
using System.Text.Json;

using Microsoft.Data.Sqlite;

using Serilog;

using YAF.DbConverter.Forum;

/// <summary>
/// Creates the tables of a new forum if the destination is empty. YAF.NET does this in a program of its own.
/// </summary>
internal sealed class ForumInstaller(DatabaseType type, string location)
{
    private const string Unchanged = "The destination was not changed.";

    private static readonly string Program = Path.Combine(
        AppContext.BaseDirectory,
        "forum",
        OperatingSystem.IsWindows() ? "YAFNET.DbConverter.Forum.exe" : "YAFNET.DbConverter.Forum");

    /// <summary>Gets a text that tells what happened to the destination if the conversion fails.</summary>
    public string DestinationState { get; private set; } = Unchanged;

    /// <summary>
    /// Creates the tables with the prefix and the version of the source. Does nothing if the destination has tables, or
    /// if the source is not a forum.
    /// </summary>
    public async Task InstallIfEmptyAsync(ISourceDatabase source, CancellationToken cancellationToken)
    {
        // A file gets its name when it is complete.
        var temporaryFile = type.IsFile ? $"{Path.GetFullPath(location)}.installing" : null;
        var request = await Task.Run(() => this.CreateRequest(source, temporaryFile, cancellationToken), cancellationToken);
        if (request == null)
        {
            return;
        }

        if (temporaryFile == null)
        {
            this.DestinationState = "The new forum can be incomplete. Delete its tables from the destination before you try again.";
            await this.RunAsync(request, cancellationToken);
        }
        else
        {
            File.Delete(temporaryFile);
            try
            {
                await this.RunAsync(request, cancellationToken);
                File.Move(temporaryFile, location, true);
            }
            finally
            {
                File.Delete(temporaryFile);
            }
        }

        this.DestinationState = "The destination contains a new, empty forum now.";
        Log.Information("A new forum with the database version {Version} was created", request.Version);
    }

    private InstallRequest? CreateRequest(ISourceDatabase source, string? temporaryFile, CancellationToken cancellationToken)
    {
        var forum = YafForum.Find(source.ReadDefinition(cancellationToken));
        if (forum == null || !this.IsEmpty(cancellationToken))
        {
            return null;
        }

        if (temporaryFile != null && !Directory.Exists(Path.GetDirectoryName(temporaryFile)))
        {
            throw new ConversionException($"The folder of {location} does not exist.");
        }

        var connectionString = temporaryFile == null
                                   ? location
                                   : new SqliteConnectionStringBuilder { DataSource = temporaryFile }.ConnectionString;
        return new InstallRequest(type.Name, connectionString, forum.Prefix, forum.ReadVersion(source, cancellationToken));
    }

    private bool IsEmpty(CancellationToken cancellationToken)
    {
        if (type.IsFile && !File.Exists(location))
        {
            return true;
        }

        using var database = type.OpenSource(location);
        return database.ReadDefinition(cancellationToken).Tables.Count == 0;
    }

    private async Task RunAsync(InstallRequest request, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Program)
        {
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var folder = Directory.CreateTempSubdirectory("yaf_converter_").FullName;
        using var process = Process.Start(start)!;
        try
        {
            var message = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var details = process.StandardError.ReadToEndAsync(cancellationToken);

            // Other characters than ASCII are escaped, so the encoding does not matter.
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(request with { Folder = folder }));
            process.StandardInput.Close();
            await process.WaitForExitAsync(cancellationToken);

            switch (process.ExitCode)
            {
                case ExitCodes.Success:
                    return;
                case ExitCodes.WrongVersion:
                    this.DestinationState = Unchanged;
                    throw new ConversionException(await message);
                default:
                    Log.Error("The new forum can't be created: {Details:l}", await details);
                    throw new ConversionException($"The new forum can't be created: {await message}");
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync(CancellationToken.None);
            }

            Directory.Delete(folder, true);
        }
    }
}
