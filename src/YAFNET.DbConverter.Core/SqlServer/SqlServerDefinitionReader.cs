// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.SqlServer;

using System.Data.Common;

using YAF.DbConverter.Schema;
using YAF.DbConverter.Sql;

/// <summary>
/// Reads the tables of a SQL Server database from its catalog views.
/// </summary>
internal sealed class SqlServerDefinitionReader(SqlServerDatabase database, CancellationToken cancellationToken)
{
    private const string TablesSql =
        """
        SELECT t.object_id, SCHEMA_NAME(t.schema_id), t.name,
               (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = t.object_id AND p.index_id IN (0, 1)),
               (SELECT CONVERT(bigint, i.last_value) FROM sys.identity_columns i
                WHERE i.object_id = t.object_id AND i.system_type_id IN (48, 52, 56, 127))
        FROM sys.tables t
        WHERE t.is_ms_shipped = 0 AND t.name <> 'sysdiagrams'
        ORDER BY SCHEMA_NAME(t.schema_id), t.name
        """;

    // The type of an alias type is the type it is based on.
    private const string ColumnsSql =
        """
        SELECT c.object_id, c.name,
               CASE WHEN ty.is_user_defined = 1 AND ty.is_assembly_type = 0 THEN TYPE_NAME(c.system_type_id) ELSE ty.name END,
               c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity, c.is_computed,
               CONVERT(bit, CASE WHEN c.collation_name LIKE '%[_]CI[_]%' THEN 1 ELSE 0 END), d.definition
        FROM sys.columns c
        JOIN sys.tables t ON t.object_id = c.object_id
        JOIN sys.types ty ON ty.user_type_id = c.user_type_id
        LEFT JOIN sys.default_constraints d ON d.object_id = c.default_object_id
        ORDER BY c.object_id, c.column_id
        """;

    private const string IndexesSql =
        """
        SELECT i.object_id, i.name, i.is_primary_key, i.is_unique, i.filter_definition, c.name, ic.is_descending_key
        FROM sys.indexes i
        JOIN sys.tables t ON t.object_id = i.object_id
        JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
        JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE i.type IN (1, 2) AND i.is_hypothetical = 0 AND i.is_disabled = 0 AND ic.key_ordinal > 0
        ORDER BY i.object_id, i.index_id, ic.key_ordinal
        """;

    private const string ForeignKeysSql =
        """
        SELECT f.parent_object_id, f.name, pc.name, OBJECT_SCHEMA_NAME(f.referenced_object_id),
               OBJECT_NAME(f.referenced_object_id), rc.name, f.delete_referential_action, f.update_referential_action
        FROM sys.foreign_keys f
        JOIN sys.foreign_key_columns fc ON fc.constraint_object_id = f.object_id
        JOIN sys.columns pc ON pc.object_id = fc.parent_object_id AND pc.column_id = fc.parent_column_id
        JOIN sys.columns rc ON rc.object_id = fc.referenced_object_id AND rc.column_id = fc.referenced_column_id
        WHERE f.is_disabled = 0
        ORDER BY f.object_id, fc.constraint_column_id
        """;

    private const string OtherObjectsSql =
        """
        SELECT CASE o.type WHEN 'V' THEN 'View' WHEN 'TR' THEN 'Trigger' WHEN 'C' THEN 'Check constraint'
                           WHEN 'P' THEN 'Stored procedure' ELSE 'Function' END + ' ' + o.name COLLATE DATABASE_DEFAULT
        FROM sys.objects o
        WHERE o.type IN ('V', 'TR', 'C', 'P', 'FN', 'IF', 'TF') AND o.is_ms_shipped = 0
        UNION ALL
        SELECT 'Disabled foreign key ' + name COLLATE DATABASE_DEFAULT FROM sys.foreign_keys WHERE is_disabled = 1
        ORDER BY 1
        """;

    public DatabaseDefinition Read()
    {
        var columns = this.ReadGroups(ColumnsSql, ReadColumn);
        var indexes = this.ReadGroups(
            IndexesSql,
            row => new
            {
                Name = row.GetString(1),
                IsPrimaryKey = row.GetBoolean(2),
                IsUnique = row.GetBoolean(3),
                Filter = row.IsDBNull(4) ? null : row.GetString(4),
                Column = new IndexColumn(row.GetString(5), row.GetBoolean(6))
            });
        var foreignKeys = this.ReadGroups(
            ForeignKeysSql,
            row => new
            {
                Name = row.GetString(1),
                Column = row.GetString(2),
                ForeignSchema = row.GetString(3),
                ForeignTable = row.GetString(4),
                ForeignColumn = row.GetString(5),
                OnDelete = (ForeignKeyAction)row.GetByte(6),
                OnUpdate = (ForeignKeyAction)row.GetByte(7)
            });

        var tables = database.Query(
            TablesSql,
            row =>
            {
                var id = row.GetInt32(0);
                return new TableDefinition(row.GetString(1), row.GetString(2), [.. columns[id]])
                {
                    RowCount = row.IsDBNull(3) ? 0 : row.GetInt64(3),
                    LastIdentity = row.IsDBNull(4) ? null : row.GetInt64(4),
                    PrimaryKey = [.. indexes[id].Where(index => index.IsPrimaryKey).Select(index => index.Column.Name)],
                    Indexes =
                    [
                        .. indexes[id].Where(index => !index.IsPrimaryKey).GroupBy(index => index.Name).Select(group =>
                            IndexFilter.Apply(
                                new IndexDefinition(
                                    group.Key,
                                    [.. group.Select(index => index.Column)],
                                    group.First().IsUnique),
                                group.First().Filter))
                    ],
                    ForeignKeys =
                    [
                        .. foreignKeys[id].GroupBy(key => key.Name).Select(group => new ForeignKeyDefinition(
                            group.Key,
                            [.. group.Select(key => key.Column)],
                            group.First().ForeignSchema,
                            group.First().ForeignTable,
                            [.. group.Select(key => key.ForeignColumn)])
                        {
                            OnDelete = group.First().OnDelete, OnUpdate = group.First().OnUpdate
                        })
                    ]
                };
            },
            cancellationToken).ToList();

        return new DatabaseDefinition(tables)
        {
            OtherObjects = [.. database.Query(OtherObjectsSql, row => row.GetString(0), cancellationToken)]
        };
    }

    private static ColumnDefinition ReadColumn(DbDataReader row)
    {
        var nativeType = row.GetString(2);
        var type = SqlServerTypes.GetColumnType(nativeType);

        return new ColumnDefinition(row.GetString(1), type)
        {
            NativeType = nativeType,
            // Alias types such as sysname are reported with the type they are based on.
            Length = SqlServerTypes.GetLength(nativeType, row.GetInt16(3)),
            Precision = row.GetByte(4),
            Scale = nativeType == "datetime" ? 3 : row.GetByte(5),
            IsNullable = row.GetBoolean(6),
            IsIdentity = row.GetBoolean(7),
            IsComputed = row.GetBoolean(8),
            IgnoresCase = row.GetBoolean(9),
            Default = row.IsDBNull(10) ? null : SqlServerTypes.ParseDefault(row.GetString(10), type)
        };
    }

    /// <summary>
    /// Runs a query whose first column is the id of the table, and groups the rows by it.
    /// </summary>
    private ILookup<int, T> ReadGroups<T>(string sql, Func<DbDataReader, T> read) =>
        database.Query(sql, row => (Id: row.GetInt32(0), Value: read(row)), cancellationToken)
            .ToLookup(row => row.Id, row => row.Value);
}
