// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Forum;

/// <summary>
/// The forum to create. This file is also a part of the converter, which sends the request as JSON.
/// </summary>
/// <param name="Type">The name of the type of database.</param>
/// <param name="ConnectionString">The connection string of an empty database.</param>
/// <param name="Prefix">The start of the names of the tables, usually yaf_.</param>
/// <param name="Version">The version the tables must have, so that the rows of the source fit.</param>
internal sealed record InstallRequest(string Type, string ConnectionString, string Prefix, string? Version)
{
    /// <summary>Gets an empty folder for temporary files. The converter deletes it, even if this program is stopped.</summary>
    public string Folder { get; init; } = string.Empty;
}

internal static class ExitCodes
{
    public const int Success = 0;

    /// <summary>The database may have been changed.</summary>
    public const int Failure = 1;

    /// <summary>Nothing was changed.</summary>
    public const int WrongVersion = 2;
}
