// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.UI;

using System.Globalization;
using System.Runtime.InteropServices;

using Serilog;
using Serilog.Core;

/// <summary>
/// The log files, one per day. Never log a connection string, as it can contain a password.
/// </summary>
internal static class LogFile
{
    private const int MaxFiles = 10;

    private const long MaxFileSize = 10 * 1024 * 1024;

    // Without DoNotVerify the path is empty if the folder does not exist yet.
    public static string Folder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "YAFNET.DbConverter",
        "logs");

    /// <summary>
    /// Starts the log. The program also works if the files can't be written.
    /// </summary>
    public static void Open()
    {
        Log.Logger = CreateLogger(Folder);

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                Log.Fatal(e.ExceptionObject as Exception, "The program crashed");
                Log.CloseAndFlush();
            };
        TaskScheduler.UnobservedTaskException += (_, e) => Log.Error(e.Exception, "A background task failed");

        Log.Information(
            "YAFNET.DbConverter {Version} started on {System} with {Runtime}",
            typeof(LogFile).Assembly.GetName().Version?.ToString(3),
            RuntimeInformation.OSDescription,
            RuntimeInformation.FrameworkDescription);
    }

    public static Logger CreateLogger(string folder) =>
        new LoggerConfiguration()
            .WriteTo.File(
                Path.Combine(folder, "converter-.log"),
                formatProvider: CultureInfo.InvariantCulture,
                rollingInterval: RollingInterval.Day,
                rollOnFileSizeLimit: true,
                fileSizeLimitBytes: MaxFileSize,
                retainedFileCountLimit: MaxFiles)
            .CreateLogger();

    /// <summary>
    /// Writes why a conversion failed.
    /// </summary>
    public static void WriteFailure(Exception exception)
    {
        if (exception is ConversionException { IsConfidential: true })
        {
            Log.Error("Conversion failed, a connection string is not valid. The details can contain a password and are not logged");
        }
        else
        {
            Log.Error(exception, "Conversion failed");
        }
    }
}
