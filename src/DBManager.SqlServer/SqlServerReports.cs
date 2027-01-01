using DBManager.Core;
using Microsoft.Data.SqlClient;

namespace DBManager.SqlServer;

/// <summary>Read-only information: dependencies, disk use and slow queries.</summary>
internal sealed class SqlServerReports(SqlServerServer server) : IReportService
{
    private static string TypeName(string type) => type switch
    {
        "U" => "table", "V" => "view", "P" or "PC" => "procedure", "FN" or "FS" or "IF" or "TF" or "FT" => "function",
        "TR" or "TA" => "trigger", "SN" => "synonym", "" => "not found here", _ => "other",
    };

    public async Task<IReadOnlyList<ObjectDependency>> GetDependenciesAsync(DbObjectRef obj, CancellationToken ct)
    {
        var name = ("@name", (object?)server.Provider.Dialect.QualifiedName(obj));
        await using var conn = await server.OpenAsync(obj.Database, ct);
        var list = new List<ObjectDependency>();

        // A reference without a schema, such as EXEC GetProduct, is only resolved when it runs, so match those by name.
        // Constraints are shown as the table they belong to.
        list.AddRange(await SqlServerServer.QueryAsync(conn, """
            SELECT SCHEMA_NAME(ISNULL(t.schema_id, o.schema_id)) + '.' + ISNULL(t.name, o.name), RTRIM(ISNULL(t.type, o.type)),
                   IIF(t.object_id IS NULL, '', 'constraint ' + o.name)
            FROM (SELECT DISTINCT referencing_id FROM sys.sql_expression_dependencies
                  WHERE referencing_class = 1 AND (referenced_id = OBJECT_ID(@name)
                     OR (referenced_id IS NULL AND referenced_class = 1 AND referenced_entity_name = @plain AND referenced_server_name IS NULL
                         AND ISNULL(referenced_database_name, DB_NAME()) = DB_NAME() AND ISNULL(NULLIF(referenced_schema_name, ''), @schema) = @schema))) d
            JOIN sys.objects o ON o.object_id = d.referencing_id
            LEFT JOIN sys.objects t ON t.object_id = o.parent_object_id AND o.type IN ('C','D')
            WHERE o.object_id <> OBJECT_ID(@name) AND ISNULL(t.object_id, 0) <> OBJECT_ID(@name)
            ORDER BY 1, 3
            """, r => new ObjectDependency(true, r.GetString(0), TypeName(r.GetString(1)), r.GetString(2), ByName: true), ct,
            name, ("@plain", obj.Name), ("@schema", obj.Schema)));

        list.AddRange(await SqlServerServer.QueryAsync(conn, """
            SELECT SCHEMA_NAME(t.schema_id) + '.' + t.name, 'foreign key ' + f.name
            FROM sys.foreign_keys f JOIN sys.tables t ON t.object_id = f.parent_object_id
            WHERE f.referenced_object_id = OBJECT_ID(@name) AND f.parent_object_id <> OBJECT_ID(@name) ORDER BY 1, 2
            """, r => new ObjectDependency(true, r.GetString(0), "table", r.GetString(1), ByName: false), ct, name));

        list.AddRange(await SqlServerServer.QueryAsync(conn, """
            SELECT DISTINCT ISNULL(d.referenced_server_name + '.', '') + ISNULL(d.referenced_database_name + '.', '')
                     + ISNULL(ISNULL(NULLIF(d.referenced_schema_name, ''), SCHEMA_NAME(o.schema_id)) + '.', '') + d.referenced_entity_name,
                   ISNULL(RTRIM(o.type), ''), IIF(ISNULL(d.referenced_server_name, d.referenced_database_name) IS NULL, 0, 1)
            FROM sys.sql_expression_dependencies d
            LEFT JOIN sys.objects o ON o.object_id = d.referenced_id AND d.referenced_server_name IS NULL AND ISNULL(d.referenced_database_name, DB_NAME()) = DB_NAME()
            WHERE d.referencing_id = OBJECT_ID(@name) AND d.referencing_class = 1 AND d.referenced_class = 1 AND ISNULL(d.referenced_id, 0) <> OBJECT_ID(@name)
            ORDER BY 1
            """, r => new ObjectDependency(false, r.GetString(0),
                r.GetString(1).Length == 0 && r.GetInt32(2) == 1 ? "in another database" : TypeName(r.GetString(1)), "", ByName: true), ct, name));

        list.AddRange(await SqlServerServer.QueryAsync(conn, """
            SELECT SCHEMA_NAME(t.schema_id) + '.' + t.name, 'foreign key ' + f.name
            FROM sys.foreign_keys f JOIN sys.tables t ON t.object_id = f.referenced_object_id
            WHERE f.parent_object_id = OBJECT_ID(@name) AND f.referenced_object_id <> OBJECT_ID(@name) ORDER BY 1, 2
            """, r => new ObjectDependency(false, r.GetString(0), "table", r.GetString(1), ByName: false), ct, name));
        return list;
    }

    public async Task<IReadOnlyList<DatabaseSize>> GetDatabaseSizesAsync(CancellationToken ct) => await server.QueryAsync("master", """
        SELECT d.name, ISNULL(SUM(IIF(f.type <> 1, CAST(f.size AS bigint), 0)), 0) * 8192, ISNULL(SUM(IIF(f.type = 1, CAST(f.size AS bigint), 0)), 0) * 8192
        FROM sys.databases d LEFT JOIN sys.master_files f ON f.database_id = d.database_id
        GROUP BY d.name ORDER BY SUM(CAST(f.size AS bigint)) DESC, d.name
        """, r => new DatabaseSize(r.GetString(0), r.GetInt64(1), r.GetInt64(2)), ct);

    public async Task<DatabaseSpace> GetSpaceAsync(string database, CancellationToken ct) => (await server.QueryAsync(database, """
        SELECT ISNULL(SUM(IIF(type <> 1, CAST(size AS bigint), 0)), 0) * 8192,
               ISNULL(SUM(IIF(type <> 1, CAST(ISNULL(FILEPROPERTY(name, 'SpaceUsed'), size) AS bigint), 0)), 0) * 8192,
               ISNULL(SUM(IIF(type = 1, CAST(size AS bigint), 0)), 0) * 8192,
               ISNULL(SUM(IIF(type = 1, CAST(ISNULL(FILEPROPERTY(name, 'SpaceUsed'), size) AS bigint), 0)), 0) * 8192
        FROM sys.database_files
        """, r => new DatabaseSpace(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3)), ct))[0];

    public async Task<IReadOnlyList<TableSize>> GetTableSizesAsync(string database, CancellationToken ct) => await server.QueryAsync(database, """
        SELECT SCHEMA_NAME(t.schema_id), t.name,
               ISNULL((SELECT SUM(rows) FROM sys.partitions WHERE object_id = t.object_id AND index_id IN (0, 1)), 0),
               ISNULL(SUM(IIF(p.index_id IN (0, 1), a.used_pages, 0)), 0) * 8192,
               ISNULL(SUM(IIF(p.index_id > 1, a.used_pages, 0)), 0) * 8192,
               ISNULL(SUM(a.total_pages - a.used_pages), 0) * 8192
        FROM sys.tables t
        LEFT JOIN sys.partitions p ON p.object_id = t.object_id
        LEFT JOIN sys.allocation_units a ON a.container_id = IIF(a.type = 2, p.partition_id, p.hobt_id)
        WHERE t.is_ms_shipped = 0
        GROUP BY t.object_id, t.schema_id, t.name
        ORDER BY SUM(a.total_pages) DESC, 1, 2
        """, r => new TableSize(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5)), ct);

    public async Task<IReadOnlyList<SlowQuery>> GetSlowQueriesAsync(CancellationToken ct) => await server.QueryAsync("master", """
        SELECT ISNULL(DB_NAME(CAST(x.value AS int)), ''),
               SUBSTRING(t.text, q.statement_start_offset / 2 + 1,
                   (IIF(q.statement_end_offset = -1, DATALENGTH(t.text), q.statement_end_offset) - q.statement_start_offset) / 2 + 1),
               q.execution_count, q.total_elapsed_time / 1000000.0e0, q.total_elapsed_time / 1000.0e0 / q.execution_count,
               CAST(q.total_logical_reads AS float) / q.execution_count, q.last_execution_time
        FROM (SELECT TOP (100) * FROM sys.dm_exec_query_stats WHERE execution_count > 0 ORDER BY total_elapsed_time DESC) q
        CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) t
        OUTER APPLY (SELECT value FROM sys.dm_exec_plan_attributes(q.plan_handle) WHERE attribute = 'dbid') x
        WHERE t.text IS NOT NULL
        ORDER BY q.total_elapsed_time DESC
        """, r => new SlowQuery(r.GetString(0), r.GetString(1).Trim(), r.GetInt64(2), r.GetDouble(3), r.GetDouble(4), r.GetDouble(5), r.GetDateTime(6)), ct);
}
