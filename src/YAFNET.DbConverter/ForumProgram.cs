// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.UI;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Serilog;

using YAF.DbConverter.Forum;

/// <summary>
/// Runs the program that creates and upgrades forums with the packages of YAF.NET.
/// </summary>
internal static partial class ForumProgram
{
    private static readonly string FileName = Path.Combine(
        AppContext.BaseDirectory,
        "forum",
        OperatingSystem.IsWindows() ? "YAFNET.DbConverter.Forum.exe" : "YAFNET.DbConverter.Forum");

    /// <summary>
    /// Runs the program, and returns its output.
    /// </summary>
    /// <param name="error">The start of the message if it fails.</param>
    public static async Task<string> RunAsync(ForumRequest request, string error, CancellationToken cancellationToken)
    {
        // YAF.NET does not quote the prefix in its scripts, and a backup file can come from anywhere.
        if (!PrefixPattern().IsMatch(request.Prefix))
        {
            throw new ConversionException($"{error}: the prefix {request.Prefix} of the tables contains special characters.");
        }

        var folder = Directory.CreateTempSubdirectory("yaf_converter_").FullName;
        using var process = Process.Start(
            new ProcessStartInfo(FileName)
            {
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            })!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var details = process.StandardError.ReadToEndAsync(cancellationToken);

            // Other characters than ASCII are escaped, so the encoding does not matter.
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(request with { Folder = folder }));
            process.StandardInput.Close();
            await process.WaitForExitAsync(cancellationToken);
            if (process.ExitCode == 0)
            {
                return await output;
            }

            Log.Error("{Error:l}: {Details:l}", error, await details);
            throw new ConversionException($"{error}: {await output}");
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

    [GeneratedRegex(@"^\w*\z")]
    private static partial Regex PrefixPattern();
}
