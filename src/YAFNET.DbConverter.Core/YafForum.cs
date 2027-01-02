// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter;

using YAF.DbConverter.Schema;

/// <summary>
/// A YAF.NET forum in a database.
/// </summary>
public sealed class YafForum
{
    private const string RegistryName = "Registry";

    private static readonly string[] KnownTables = ["Board", "Forum", "Topic", "Message", "AccessMask"];

    private static readonly string[] ViewTables = ["User", "Group", "UserGroup", "UserForum", "ForumAccess", "AccessMask"];

    /// <summary>
    /// The rights of an access mask, the first one is the lowest bit.
    /// </summary>
    private static readonly string[] Rights =
    [
        "ReadAccess", "PostAccess", "ReplyAccess", "PriorityAccess", "PollAccess", "VoteAccess", "ModeratorAccess",
        "EditAccess", "DeleteAccess"
    ];

    /// <summary>
    /// The columns with the type bool, which SQLite stores as numbers.
    /// </summary>
    private static readonly HashSet<string> BooleanColumns =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "Accepted", "Activity", "AllDay", "Approved", "AutoWatchTopics", "DailyDigest", "DeleteAccess", "EditAccess",
        "EmailConfirmed", "Featured", "Hide", "IsActive", "IsAdmin", "IsAnonymous", "IsApproved", "IsBoard",
        "IsForumModerator", "IsGuestX", "IsLockedOut", "IsModeratedNewTopicOnly", "IsModerator", "IsModeratorChanged",
        "LockoutEnabled", "ModeratorAccess", "ModeratorsOnly", "Notification", "Persistent", "PhoneNumberConfirmed",
        "PollAccess", "PostAccess", "PriorityAccess", "ReadAccess", "ReplyAccess", "Required", "Resolved", "Seen",
        "ShowInUserInfo", "ShowOnRegisterPage", "TwoFactorEnabled", "UseModule", "UseToolbar", "VoteAccess", "Watch"
    ];

    /// <summary>
    /// The views with the rights of the users. The names of the tables start with a dot here.
    /// </summary>
    private static readonly (string Name, string Sql)[] Views =
    [
        ("vaccess_group",
         $"""
          SELECT e.[BoardID], b.[UserID], c.[ForumID], d.[AccessMaskID], b.[GroupID], {GetRights("d")}, e.[Flags] & 1 AS [AdminGroup]
          FROM [.UserGroup] b
          INNER JOIN [.ForumAccess] c ON c.[GroupID] = b.[GroupID]
          INNER JOIN [.AccessMask] d ON d.[AccessMaskID] = c.[AccessMaskID]
          INNER JOIN [.Group] e ON e.[GroupID] = b.[GroupID]
          """),
        ("vaccess_null",
         $"""
          SELECT a.[UserID], 0 AS [ForumID], 0 AS [GroupID], 0 AS [AccessMaskID], {NoRights}, 0 AS [AdminGroup]
          FROM [.User] a
          """),
        ("vaccess_user",
         $"""
          SELECT b.[UserID], b.[ForumID], c.[AccessMaskID], 0 AS [GroupID], {GetRights("c")}, 0 AS [AdminGroup]
          FROM [.UserForum] b
          INNER JOIN [.AccessMask] c ON c.[AccessMaskID] = b.[AccessMaskID]
          """),
        ("vaccessfull",
         $"""
          SELECT b.[UserID], b.[ForumID], {GetRights("c")}, 0 AS [AdminGroup]
          FROM [.UserForum] b
          INNER JOIN [.AccessMask] c ON c.[AccessMaskID] = b.[AccessMaskID]
          UNION ALL
          SELECT b.[UserID], c.[ForumID], {GetRights("d")}, e.[Flags] & 1 AS [AdminGroup]
          FROM [.UserGroup] b
          INNER JOIN [.ForumAccess] c ON c.[GroupID] = b.[GroupID]
          INNER JOIN [.AccessMask] d ON d.[AccessMaskID] = c.[AccessMaskID]
          INNER JOIN [.Group] e ON e.[GroupID] = b.[GroupID]
          UNION ALL
          SELECT a.[UserID], 0 AS [ForumID], {NoRights}, 0 AS [AdminGroup]
          FROM [.User] a
          """),
        ("vaccess",
         $"""
          SELECT a.[UserID], x.[ForumID], MAX(b.[Flags] & 1) AS [IsAdmin], MAX(b.[Flags] & 2) AS [IsGuest],
                 MAX(b.[Flags] & 8) AS [IsForumModerator],
                 (SELECT COUNT(1) FROM [.UserGroup] v
                  INNER JOIN [.Group] w ON w.[GroupID] = v.[GroupID]
                  INNER JOIN [.ForumAccess] f ON f.[GroupID] = w.[GroupID]
                  INNER JOIN [.AccessMask] m ON m.[AccessMaskID] = f.[AccessMaskID]
                  WHERE v.[UserID] = a.[UserID] AND (m.[Flags] & 64) <> 0) AS [IsModerator],
                 {string.Join(", ", Rights.Select(right => $"MAX(x.[{right}]) AS [{right}]"))}
          FROM [.vaccessfull] x
          INNER JOIN [.UserGroup] a ON a.[UserID] = x.[UserID]
          INNER JOIN [.Group] b ON b.[GroupID] = a.[GroupID]
          GROUP BY a.[UserID], x.[ForumID]
          """)
    ];

    private readonly TableDefinition registry;

    private YafForum(TableDefinition registry, string prefix)
    {
        this.registry = registry;
        this.Prefix = prefix;
    }

    /// <summary>Gets the start of the names of the tables.</summary>
    public string Prefix { get; }

    private static string NoRights => string.Join(", ", Rights.Select(right => $"0 AS [{right}]"));

    /// <summary>
    /// Finds the forum by the names of its tables, which have a configurable prefix (usually yaf_).
    /// </summary>
    public static YafForum? Find(DatabaseDefinition database)
    {
        foreach (var table in database.Tables.Where(
                     table => table.Name.EndsWith(RegistryName, StringComparison.OrdinalIgnoreCase)))
        {
            var prefix = table.Name[..^RegistryName.Length];
            if (table.FindColumn("Name") != null && table.FindColumn("Value") != null && Array.TrueForAll(
                    KnownTables,
                    name => database.Tables.Any(
                        other => other.Schema == table.Schema
                                 && other.Name.Equals(prefix + name, StringComparison.OrdinalIgnoreCase))))
            {
                return new YafForum(table, prefix);
            }
        }

        return null;
    }

    /// <summary>
    /// Returns a value indicating whether a number of a forum is a bool for YAF.
    /// </summary>
    public static bool IsBoolean(string column) => BooleanColumns.Contains(column);

    /// <summary>
    /// Returns a value indicating whether the table belongs to the forum.
    /// </summary>
    public bool Contains(TableDefinition table) =>
        table.Schema == this.registry.Schema && table.Name.StartsWith(this.Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the views of the forum, none if some of their tables are missing.
    /// </summary>
    public IReadOnlyList<ViewDefinition> GetViews(IReadOnlyList<TableDefinition> tables)
    {
        var schema = this.registry.Schema;
        var names = ViewTables.Select(
            name => tables.FirstOrDefault(
                table => table.Schema == schema && table.Name.Equals(this.Prefix + name, StringComparison.OrdinalIgnoreCase))?.Name).ToList();
        if (names.Contains(null))
        {
            return [];
        }

        return
        [
            .. Views.Select(view =>
            {
                var sql = ViewTables.Zip(names).Aggregate(
                    view.Sql.ReplaceLineEndings("\n"),
                    (text, table) => text.Replace($"[.{table.First}]", $"[{table.Second}]"));
                return new ViewDefinition(schema, this.Prefix + view.Name, sql.Replace("[.", $"[{this.Prefix}"));
            })
        ];
    }

    /// <summary>
    /// Reads the version of the tables, null if it is missing.
    /// </summary>
    public string? ReadVersion(ISourceDatabase database, CancellationToken cancellationToken)
    {
        var columns = new[] { this.registry.FindColumn("Name")!, this.registry.FindColumn("Value")! };

        return database.ReadRows(this.registry, columns, cancellationToken)
            .Where(row => "version".Equals(row[0] as string, StringComparison.OrdinalIgnoreCase))
            .Select(row => row[1]?.ToString())
            .FirstOrDefault();
    }

    private static string GetRights(string table) =>
        string.Join(", ", Rights.Select((right, i) => $"{table}.[Flags] & {1 << i} AS [{right}]"));
}
