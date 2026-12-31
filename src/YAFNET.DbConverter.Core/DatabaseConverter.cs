// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter;

using YAF.DbConverter.Schema;

public enum ConversionMode
{
    /// <summary>Replaces the rows of the tables that exist in the destination.</summary>
    ReplaceData,

    /// <summary>Creates the tables in the destination.</summary>
    CreateTables
}

public sealed record ConversionOptions(ConversionMode Mode)
{
    /// <summary>Gets the filter for the tables to convert, null for all.</summary>
    public Func<TableDefinition, bool>? TableFilter { get; init; }
}

public sealed record ConversionProgress(string Message, double Percent);

public sealed record ConversionResult(int Tables, long Rows, IReadOnlyList<string> Warnings);

/// <summary>
/// A problem that the user has to solve before the conversion is possible.
/// </summary>
public sealed class ConversionException(string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    /// <summary>
    /// Gets a value indicating whether the message can contain a part of a connection string, even of its password.
    /// </summary>
    public bool IsConfidential { get; init; }
}

/// <summary>
/// Copies a database to another one.
/// </summary>
public static class DatabaseConverter
{
    private const int RowsPerProgress = 1000;

    public static ConversionResult Convert(
        ISourceDatabase source,
        IDestinationDatabase destination,
        ConversionOptions options,
        Action<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return ConvertTables(source, destination, options, progress, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            // The databases report a cancelled query as an error.
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
    }

    private static ConversionResult ConvertTables(
        ISourceDatabase source,
        IDestinationDatabase destination,
        ConversionOptions options,
        Action<ConversionProgress>? progress,
        CancellationToken cancellationToken)
    {
        var warnings = new List<string>();

        progress?.Invoke(new ConversionProgress("Reading the tables...", 0));
        if (source.GetIdentity() == destination.GetIdentity())
        {
            throw new ConversionException("The source and the destination are the same database.");
        }

        var sourceDefinition = source.ReadDefinition(cancellationToken);
        var tables = sourceDefinition.Tables.Where(table => options.TableFilter?.Invoke(table) ?? true).ToList();
        if (tables.Count == 0)
        {
            throw new ConversionException("There are no tables to convert.");
        }

        var forum = YafForum.Find(sourceDefinition);
        var plan = options.Mode == ConversionMode.ReplaceData
                       ? PlanReplacement(source, destination, forum, tables, warnings, cancellationToken)
                       : null;

        // YAF stores all dates as UTC.
        destination.Begin(forum != null, warnings);

        if (plan == null)
        {
            progress?.Invoke(new ConversionProgress("Creating the tables...", 0));
            var views = forum?.GetViews(tables) ?? [];
            var created = destination.CreateTables(tables, views);
            plan = [.. tables.Zip(created, (from, to) => new TablePair(from, to, PairColumns(from, to)))];
            warnings.AddRange(
                sourceDefinition.OtherObjects
                    .Except(views.Select(view => $"View {view.Name}"), StringComparer.OrdinalIgnoreCase)
                    .Select(name => $"{name} was not converted"));
        }
        else
        {
            progress?.Invoke(new ConversionProgress("Deleting the existing rows...", 0));
            ((IExistingDatabase)destination).ClearTables([.. plan.Select(pair => pair.Destination)]);
        }

        var rows = CopyRows(source, destination, plan, progress, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Invoke(new ConversionProgress("Checking the result...", 100));
        destination.Commit();

        return new ConversionResult(plan.Count, rows, warnings);
    }

    private static long CopyRows(
        ISourceDatabase source,
        IDestinationDatabase destination,
        List<TablePair> plan,
        Action<ConversionProgress>? progress,
        CancellationToken cancellationToken)
    {
        var total = Math.Max(1, plan.Sum(pair => pair.Source.RowCount));
        long done = 0;

        foreach (var (from, to, columns) in plan)
        {
            progress?.Invoke(new ConversionProgress($"Converting {from.DisplayName}...", Percent()));

            var rows = source.ReadRows(from, [.. columns.Select(pair => pair.Source)], cancellationToken);
            destination.WriteRows(to, columns, Count(rows, from), from.LastIdentity);
        }

        return done;

        double Percent() => Math.Min(100, 100.0 * done / total);

        IEnumerable<object?[]> Count(IEnumerable<object?[]> rows, TableDefinition table)
        {
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return row;

                if (++done % RowsPerProgress == 0)
                {
                    progress?.Invoke(new ConversionProgress($"Converting {table.DisplayName}...", Percent()));
                }
            }
        }
    }

    private static List<TablePair> PlanReplacement(
        ISourceDatabase source,
        IDestinationDatabase database,
        YafForum? forum,
        List<TableDefinition> tables,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        if (database is not IExistingDatabase destination)
        {
            throw new ConversionException("A backup file always gets new tables.");
        }

        var definition = destination.ReadDefinition(cancellationToken);
        var duplicate = definition.Tables.CountBy(table => table.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(count => count.Value > 1).Key;
        if (duplicate != null)
        {
            throw new ConversionException($"The destination has several tables named {duplicate}.");
        }

        CheckForumVersions(source, forum, destination, YafForum.Find(definition), cancellationToken);

        var plan = new List<TablePair>();
        foreach (var target in definition.Tables)
        {
            var matches = tables.Where(table => table.Name.Equals(target.Name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            switch (matches.Count)
            {
                case 0:
                    warnings.Add($"Table {target.Name} does not exist in the source, its rows were kept");
                    break;
                case 1:
                    plan.Add(new TablePair(matches[0], target, PairExistingColumns(matches[0], target, warnings)));
                    break;
                default:
                    throw new ConversionException(
                        $"The source has several tables named {target.Name}: {string.Join(", ", matches.Select(table => table.DisplayName))}.");
            }
        }

        if (plan.Count == 0)
        {
            throw new ConversionException(
                "The destination has none of the tables of the source. If it is a forum, the prefix of the tables (DatabaseObjectQualifier) must be the same.");
        }

        warnings.AddRange(
            tables.Where(table => plan.TrueForAll(pair => pair.Source != table)).Select(
                table => $"Table {table.DisplayName} does not exist in the destination and was not converted"));
        return plan;
    }

    private static void CheckForumVersions(
        ISourceDatabase source,
        YafForum? sourceForum,
        ISourceDatabase destination,
        YafForum? destinationForum,
        CancellationToken cancellationToken)
    {
        if (sourceForum == null || destinationForum == null)
        {
            return;
        }

        var from = sourceForum.ReadVersion(source, cancellationToken);
        var to = destinationForum.ReadVersion(destination, cancellationToken);
        if (from != to)
        {
            throw new ConversionException(
                $"The forums have different database versions ({from ?? "unknown"} and {to ?? "unknown"}). Update both to the same version of YAF.NET first.");
        }
    }

    private static List<ColumnPair> PairColumns(TableDefinition from, TableDefinition to) =>
        [.. from.Columns.Zip(to.Columns, (source, target) => new ColumnPair(source, target))];

    private static List<ColumnPair> PairExistingColumns(
        TableDefinition from,
        TableDefinition to,
        List<string> warnings)
    {
        var pairs = new List<ColumnPair>();
        foreach (var column in from.Columns)
        {
            var target = to.FindColumn(column.Name);
            if (target == null)
            {
                warnings.Add($"Column {from.DisplayName}.{column.Name} does not exist in the destination and was not converted");
            }
            else if (!target.IsComputed)
            {
                pairs.Add(new ColumnPair(column, target));
            }
        }

        var missing = to.Columns.FirstOrDefault(
            column => column is { IsNullable: false, IsIdentity: false, IsComputed: false, Default: null }
                      && from.FindColumn(column.Name) == null);
        if (missing != null)
        {
            throw new ConversionException(
                $"Column {to.Name}.{missing.Name} of the destination needs a value, but the source does not have this column.");
        }

        if (pairs.Count == 0)
        {
            throw new ConversionException($"Table {to.Name} has no column in common with the source.");
        }

        return pairs;
    }

    private sealed record TablePair(
        TableDefinition Source,
        TableDefinition Destination,
        IReadOnlyList<ColumnPair> Columns);
}
