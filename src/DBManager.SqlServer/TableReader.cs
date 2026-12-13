using DBManager.Core;
using Microsoft.Data.SqlClient;

namespace DBManager.SqlServer;

/// <summary>Reads a table's definition from the system catalog. Used by both the designer and the scripter.</summary>
internal static class TableReader
{
    public static async Task<TableModel> LoadAsync(SqlServerServer server, DbObjectRef table, CancellationToken ct)
    {
        await using var conn = await server.OpenAsync(table.Database, ct);
        var id = (await SqlServerServer.QueryAsync(conn, "SELECT ISNULL(OBJECT_ID(@n, 'U'), 0)", r => r.GetInt32(0), ct,
            ("@n", server.Provider.Dialect.QualifiedName(table))))[0];
        if (id == 0) throw new InvalidOperationException($"Table {table.Schema}.{table.Name} no longer exists, or you don't have access to it.");

        var model = new TableModel { Database = table.Database, Schema = table.Schema, Name = table.Name };
        var arg = ("@id", (object?)id);

        // SELECT * because older server versions lack some of these columns.
        var flags = (await SqlServerServer.QueryAsync(conn, "SELECT * FROM sys.tables WHERE object_id = @id", r => new
        {
            Temporal = Int(r, "temporal_type") != 0,
            Memory = Int(r, "is_memory_optimized") != 0,
            Graph = Int(r, "is_node") != 0 || Int(r, "is_edge") != 0,
            Ledger = Int(r, "ledger_type") != 0,
            External = Int(r, "is_external") != 0,
            Cdc = Int(r, "is_tracked_by_cdc") != 0,
        }, ct, arg))[0];
        if (flags.Temporal) model.Unsupported.Add("system versioning (temporal table)");
        if (flags.Memory) model.Unsupported.Add("memory-optimized storage");
        if (flags.Graph) model.Unsupported.Add("graph node or edge");
        if (flags.Ledger) model.Unsupported.Add("ledger");
        if (flags.External) model.Unsupported.Add("external table");
        if (flags.Cdc) model.Unsupported.Add("change data capture");

        var columnFlags = await SqlServerServer.QueryAsync(conn, "SELECT * FROM sys.columns WHERE object_id = @id", r => new
        {
            Masked = Int(r, "is_masked") != 0,
            Encrypted = r.GetOrdinalOrNull("encryption_type") is { } e && !r.IsDBNull(e),
            FileStream = Int(r, "is_filestream") != 0,
            ColumnSet = Int(r, "is_column_set") != 0,
        }, ct, arg);
        if (columnFlags.Any(c => c.Masked)) model.Unsupported.Add("dynamic data masking");
        if (columnFlags.Any(c => c.Encrypted)) model.Unsupported.Add("Always Encrypted columns");
        if (columnFlags.Any(c => c.FileStream)) model.Unsupported.Add("FILESTREAM columns");
        if (columnFlags.Any(c => c.ColumnSet)) model.Unsupported.Add("sparse column set");

        model.Columns = await SqlServerServer.QueryAsync(conn, $"""
            SELECT c.name, {SqlServerExplorer.TypeSql}, c.is_nullable, c.is_identity,
                   CAST(ic.seed_value AS nvarchar(50)), CAST(ic.increment_value AS nvarchar(50)),
                   d.name, d.definition, cc.definition, ISNULL(cc.is_persisted, 0), c.is_rowguidcol, c.is_sparse,
                   IIF(c.collation_name <> CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS sysname) AND t.is_user_defined = 0, c.collation_name, NULL)
            FROM sys.columns c
            JOIN sys.types t ON t.user_type_id = c.user_type_id
            LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
            LEFT JOIN sys.default_constraints d ON d.object_id = c.default_object_id
            LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
            WHERE c.object_id = @id ORDER BY c.column_id
            """,
            r => new ColumnModel
            {
                OriginalName = r.GetString(0), Name = r.GetString(0), DataType = r.GetString(1), IsNullable = r.GetBoolean(2),
                IsIdentity = r.GetBoolean(3), IdentitySeed = Text(r, 4) ?? "1", IdentityIncrement = Text(r, 5) ?? "1",
                DefaultName = Text(r, 6), DefaultExpression = Text(r, 7), ComputedExpression = Text(r, 8),
                IsPersisted = r.GetBoolean(9), IsRowGuid = r.GetBoolean(10), IsSparse = r.GetBoolean(11), Collation = Text(r, 12),
            }, ct, arg);

        var indexRows = await SqlServerServer.QueryAsync(conn, """
            SELECT i.index_id, i.name, i.type, i.is_primary_key, i.is_unique_constraint, i.is_unique, i.is_disabled, i.filter_definition,
                   c.name, ic.is_descending_key, ic.is_included_column, i.ignore_dup_key, i.fill_factor, i.type_desc
            FROM sys.indexes i
            LEFT JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND (ic.key_ordinal > 0 OR ic.is_included_column = 1)
            LEFT JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE i.object_id = @id AND i.index_id > 0 AND i.is_hypothetical = 0
            ORDER BY i.index_id, ic.key_ordinal, ic.index_column_id
            """,
            r => new
            {
                Id = r.GetInt32(0), Name = r.GetString(1), Type = r.GetByte(2), Pk = r.GetBoolean(3), Uq = r.GetBoolean(4), Unique = r.GetBoolean(5),
                Disabled = r.GetBoolean(6), Filter = Text(r, 7), Column = Text(r, 8), Desc = !r.IsDBNull(9) && r.GetBoolean(9),
                Included = !r.IsDBNull(10) && r.GetBoolean(10), IgnoreDup = r.GetBoolean(11), Fill = r.GetByte(12), TypeName = r.GetString(13),
            }, ct, arg);
        foreach (var group in indexRows.GroupBy(r => r.Id))
        {
            var first = group.First();
            if (first.Type is not (1 or 2))
            {
                model.Unsupported.Add($"{first.TypeName.ToLowerInvariant()} index {first.Name}");
                continue;
            }
            if (first.IgnoreDup) model.Unsupported.Add($"IGNORE_DUP_KEY on {first.Name}");
            if (first.Fill is not (0 or 100)) model.Unsupported.Add($"fill factor {first.Fill} on {first.Name}");
            model.Indexes.Add(new IndexModel
            {
                OriginalName = first.Name, Name = first.Name,
                Kind = first.Pk ? IndexKind.PrimaryKey : first.Uq ? IndexKind.UniqueConstraint : IndexKind.Index,
                IsUnique = first.Unique, IsClustered = first.Type == 1, IsDisabled = first.Disabled, Filter = first.Filter,
                Columns = group.Where(c => c is { Included: false, Column: not null }).Select(c => new IndexColumn(c.Column!, c.Desc)).ToList(),
                Includes = group.Where(c => c is { Included: true, Column: not null }).Select(c => c.Column!).ToList(),
            });
        }

        var fkRows = await SqlServerServer.QueryAsync(conn, """
            SELECT f.object_id, f.name, pc.name, SCHEMA_NAME(rt.schema_id), rt.name, rc.name,
                   f.delete_referential_action_desc, f.update_referential_action_desc, f.is_disabled
            FROM sys.foreign_keys f
            JOIN sys.foreign_key_columns k ON k.constraint_object_id = f.object_id
            JOIN sys.columns pc ON pc.object_id = k.parent_object_id AND pc.column_id = k.parent_column_id
            JOIN sys.tables rt ON rt.object_id = k.referenced_object_id
            JOIN sys.columns rc ON rc.object_id = k.referenced_object_id AND rc.column_id = k.referenced_column_id
            WHERE f.parent_object_id = @id ORDER BY f.name, k.constraint_column_id
            """,
            r => new
            {
                Id = r.GetInt32(0), Name = r.GetString(1), Column = r.GetString(2), Schema = r.GetString(3), Table = r.GetString(4), Ref = r.GetString(5),
                Del = r.GetString(6).Replace('_', ' '), Upd = r.GetString(7).Replace('_', ' '), Disabled = r.GetBoolean(8),
            }, ct, arg);
        foreach (var group in fkRows.GroupBy(r => r.Id))
        {
            var first = group.First();
            model.ForeignKeys.Add(new ForeignKeyModel
            {
                OriginalName = first.Name, Name = first.Name, ReferencedSchema = first.Schema, ReferencedTable = first.Table,
                OnDelete = first.Del, OnUpdate = first.Upd, IsDisabled = first.Disabled,
                Columns = group.Select(c => c.Column).ToList(), ReferencedColumns = group.Select(c => c.Ref).ToList(),
            });
        }

        model.Checks = await SqlServerServer.QueryAsync(conn,
            "SELECT name, definition, is_disabled FROM sys.check_constraints WHERE parent_object_id = @id ORDER BY name",
            r => new CheckModel(r.GetString(0), r.GetString(1), r.GetBoolean(2)), ct, arg);

        var extras = (await SqlServerServer.QueryAsync(conn, """
            SELECT (SELECT COUNT(*) FROM sys.triggers WHERE parent_id = @id),
                   (SELECT COUNT(*) FROM sys.extended_properties WHERE class = 1 AND major_id = @id),
                   (SELECT COUNT(*) FROM sys.indexes i JOIN sys.partition_schemes s ON s.data_space_id = i.data_space_id WHERE i.object_id = @id),
                   (SELECT COUNT(*) FROM sys.partitions WHERE object_id = @id AND data_compression > 0)
            """, r => (Triggers: r.GetInt32(0), Properties: r.GetInt32(1), Partitioned: r.GetInt32(2), Compressed: r.GetInt32(3)), ct, arg))[0];
        if (extras.Triggers > 0) model.Unsupported.Add($"{extras.Triggers} trigger(s); script them from the Triggers folder");
        if (extras.Properties > 0) model.Unsupported.Add("descriptions and other extended properties");
        if (extras.Partitioned > 0) model.Unsupported.Add("partitioning");
        if (extras.Compressed > 0) model.Unsupported.Add("data compression");
        return model;
    }

    private static string? Text(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static int? GetOrdinalOrNull(this SqlDataReader r, string name)
    {
        for (var i = 0; i < r.FieldCount; i++)
            if (r.GetName(i).Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
        return null;
    }

    private static int Int(SqlDataReader r, string name) =>
        r.GetOrdinalOrNull(name) is { } i && !r.IsDBNull(i) ? Convert.ToInt32(r.GetValue(i)) : 0;
}
