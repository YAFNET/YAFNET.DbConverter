// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Schema;

/// <summary>
/// The type of a column, independent of the database. The comment is the .NET type of its values.
/// </summary>
public enum ColumnType
{
    Boolean,        // bool
    Integer,        // byte, short, int or long
    Decimal,        // decimal, or a string if the number is too large for it
    Double,         // float or double
    String,         // string
    Binary,         // byte[]
    DateTime,       // DateTime
    Date,           // DateTime
    Time,           // TimeSpan
    DateTimeOffset, // DateTimeOffset
    Guid,           // Guid
    Any             // any of the types above
}

/// <summary>
/// The default value of a column.
/// </summary>
public abstract record DefaultValue
{
    /// <summary>A fixed value, with the .NET type of the column.</summary>
    public sealed record Constant(object Value) : DefaultValue;

    /// <summary>The current local time.</summary>
    public sealed record Now : DefaultValue;

    /// <summary>The current UTC time.</summary>
    public sealed record UtcNow : DefaultValue;

    /// <summary>A new GUID.</summary>
    public sealed record NewGuid : DefaultValue;

    /// <summary>An expression that has no equivalent in other databases.</summary>
    public sealed record Unsupported(string Expression) : DefaultValue;
}

public sealed record ColumnDefinition(string Name, ColumnType Type)
{
    /// <summary>Gets the type as the database calls it.</summary>
    public string NativeType { get; init; } = string.Empty;

    /// <summary>
    /// Gets the maximum number of characters or bytes, null if it is unlimited. For integers it is the size in bytes,
    /// where 1 means values from 0 to 255.
    /// </summary>
    public int? Length { get; init; }

    public int Precision { get; init; }

    /// <summary>Gets the number of digits after the decimal point, for dates those of the seconds.</summary>
    public int Scale { get; init; }

    public bool IsNullable { get; init; } = true;

    public bool IsIdentity { get; init; }

    /// <summary>Gets a value indicating whether the database calculates the value.</summary>
    public bool IsComputed { get; init; }

    /// <summary>Gets a value indicating whether texts are compared without regard to upper and lower case.</summary>
    public bool IgnoresCase { get; init; }

    public DefaultValue? Default { get; init; }
}

public sealed record IndexColumn(string Name, bool IsDescending = false);

public sealed record IndexDefinition(string Name, IReadOnlyList<IndexColumn> Columns, bool IsUnique)
{
    /// <summary>Gets the columns that must not be null for a row to be in the index.</summary>
    public IReadOnlyList<string> NotNullColumns { get; init; } = [];

    /// <summary>Gets a condition of the index that has no equivalent in other databases.</summary>
    public string? UnsupportedFilter { get; init; }
}

public enum ForeignKeyAction
{
    NoAction,
    Cascade,
    SetNull,
    SetDefault
}

public sealed record ForeignKeyDefinition(
    string Name,
    IReadOnlyList<string> Columns,
    string ForeignSchema,
    string ForeignTable,
    IReadOnlyList<string> ForeignColumns)
{
    public ForeignKeyAction OnDelete { get; init; }

    public ForeignKeyAction OnUpdate { get; init; }
}

public sealed record TableDefinition(string Schema, string Name, IReadOnlyList<ColumnDefinition> Columns)
{
    public IReadOnlyList<string> PrimaryKey { get; init; } = [];

    public IReadOnlyList<IndexDefinition> Indexes { get; init; } = [];

    public IReadOnlyList<ForeignKeyDefinition> ForeignKeys { get; init; } = [];

    /// <summary>Gets the approximate number of rows, which is only used to show the progress.</summary>
    public long RowCount { get; init; }

    /// <summary>Gets the last value of the identity column, null if there was none yet.</summary>
    public long? LastIdentity { get; init; }

    /// <summary>Gets the name for messages.</summary>
    public string DisplayName => this.Schema is "" or "dbo" or "public" ? this.Name : $"{this.Schema}.{this.Name}";

    public ColumnDefinition? FindColumn(string name) =>
        this.Columns.FirstOrDefault(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// A view. Its tables belong to the given schema.
/// </summary>
/// <param name="Sql">The query, with the names of tables and columns in square brackets.</param>
public sealed record ViewDefinition(string Schema, string Name, string Sql);

public sealed record DatabaseDefinition(IReadOnlyList<TableDefinition> Tables)
{
    /// <summary>Gets the objects other than tables, such as "View Orders", that can't be converted.</summary>
    public IReadOnlyList<string> OtherObjects { get; init; } = [];
}
