// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter;

/// <summary>
/// The files of databases and backups.
/// </summary>
internal static class FilePaths
{
    /// <summary>
    /// Gets the full path of a file to write.
    /// </summary>
    public static string GetNewFile(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return Directory.Exists(Path.GetDirectoryName(fullPath))
                   ? fullPath
                   : throw new ConversionException($"The folder of {path} does not exist.");
    }

    /// <summary>
    /// Gets the file that is written first, so that a failure does not destroy an existing one.
    /// </summary>
    public static string GetTemporaryFile(string fullPath) => $"{fullPath}.converting";

    /// <summary>
    /// Gets a text that is the same for all ways to write the path.
    /// </summary>
    public static string GetIdentity(string fullPath) =>
        OperatingSystem.IsWindows() ? fullPath.ToUpperInvariant() : fullPath;
}
