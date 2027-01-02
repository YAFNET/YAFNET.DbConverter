// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Forum;

/// <summary>
/// What to do with a database. This file is also a part of the converter, which sends the request as JSON.
/// </summary>
/// <param name="IsUpgrade">Whether an old forum is upgraded, instead of creating a new one in an empty database.</param>
/// <param name="Type">The name of the type of database.</param>
/// <param name="ConnectionString">The connection string of the database.</param>
/// <param name="Prefix">The start of the names of the tables, usually yaf_.</param>
internal sealed record ForumRequest(bool IsUpgrade, string Type, string ConnectionString, string Prefix)
{
    /// <summary>Gets an empty folder for temporary files. The converter deletes it, even if this program is stopped.</summary>
    public string Folder { get; init; } = string.Empty;
}

/// <summary>
/// The version of the YAFNET packages.
/// </summary>
internal static class ForumVersion
{
    public const string Name = "4.2.5";

    /// <summary>The version of the tables.</summary>
    public const int Database = 1012;

    /// <summary>The tables of the oldest version that can be upgraded.</summary>
    public const int OldestDatabase = 50;

    public const string OldestName = "1.9.6";
}
