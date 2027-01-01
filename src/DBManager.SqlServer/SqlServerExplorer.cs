using DBManager.Core;
using Microsoft.Data.SqlClient;

namespace DBManager.SqlServer;

internal sealed class SqlServerExplorer(SqlServerServer server) : ISchemaExplorer
{
    /// <summary>Formats a type the way it is written in a column definition. Expects aliases c (sys.columns) and t (sys.types).</summary>
    internal const string TypeSql = """
        CASE WHEN t.is_user_defined = 1 THEN QUOTENAME(SCHEMA_NAME(t.schema_id)) + '.' + QUOTENAME(t.name)
             WHEN t.name IN ('varchar','char','varbinary','binary') THEN t.name + '(' + IIF(c.max_length = -1, 'max', CAST(c.max_length AS varchar(10))) + ')'
             WHEN t.name IN ('nvarchar','nchar') THEN t.name + '(' + IIF(c.max_length = -1, 'max', CAST(c.max_length / 2 AS varchar(10))) + ')'
             WHEN t.name IN ('decimal','numeric') THEN t.name + '(' + CAST(c.precision AS varchar(5)) + ',' + CAST(c.scale AS varchar(5)) + ')'
             WHEN t.name IN ('datetime2','datetimeoffset','time') THEN t.name + '(' + CAST(c.scale AS varchar(5)) + ')'
             WHEN t.name = 'float' AND c.precision = 24 THEN 'real'
             WHEN t.name = 'timestamp' THEN 'rowversion'
             ELSE t.name END
        """;

    public async Task<IReadOnlyList<DatabaseInfo>> GetDatabasesAsync(CancellationToken ct) => await server.QueryAsync(null, """
        SELECT name, state_desc, CAST(IIF(state = 0 AND HAS_DBACCESS(name) = 1, 1, 0) AS bit),
               CAST(IIF(name IN ('master','tempdb','model','msdb'), 1, 0) AS bit), HAS_DBACCESS(name)
        FROM sys.databases ORDER BY 4, name
        """,
        r =>
        {
            var state = r.GetString(1);
            if (state == "ONLINE" && !r.GetBoolean(2)) state = "NO ACCESS";
            return new DatabaseInfo(r.GetString(0), state, r.GetBoolean(2), r.GetBoolean(3));
        }, ct);

    public async Task<IReadOnlyList<ExplorerNode>> GetChildrenAsync(ExplorerNode? parent, CancellationToken ct)
    {
        if (parent == null)
            return [Folder("Databases", "databases"), Folder("Logins", "logins")];

        var db = parent.Database;
        var obj = parent.Object;
        return parent.Key switch
        {
            "databases" => await DatabasesAsync(system: false, ct),
            "systemdatabases" => await DatabasesAsync(system: true, ct),
            // 0x01 is sa, whatever it has been renamed to.
            "logins" => await server.QueryAsync(null, """
                SELECT p.name, p.type_desc, p.is_disabled, CAST(IIF(p.sid = 0x01, 1, 0) AS bit),
                       (SELECT ', ' + r.name FROM sys.server_role_members m JOIN sys.server_principals r ON r.principal_id = m.role_principal_id
                        WHERE m.member_principal_id = p.principal_id ORDER BY r.name FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)')
                FROM sys.server_principals p WHERE p.type IN ('S','U','G') AND p.name NOT LIKE '##%' ORDER BY p.name
                """,
                r => new ExplorerNode(NodeKind.Login, r.GetString(0))
                {
                    Detail = r.GetString(1).Replace('_', ' ').ToLowerInvariant() + (r.GetBoolean(2) ? ", disabled" : "") + (r.IsDBNull(4) ? "" : r.GetString(4)),
                    PasswordLogin = r.GetString(1) == "SQL_LOGIN" ? r.GetString(0) : null,
                    IsDisabled = r.GetString(1) == "WINDOWS_GROUP" ? null : r.GetBoolean(2),
                    IsBuiltIn = r.GetBoolean(3),
                }, ct),
            "database" =>
            [
                Folder("Tables", "tables", db), Folder("Views", "views", db),
                Folder("Stored procedures", "procedures", db), Folder("Functions", "functions", db),
                Folder("Users", "users", db),
            ],
            "users" => await server.QueryAsync(db, """
                SELECT p.name, STUFF((SELECT ', ' + r.name FROM sys.database_role_members m JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
                       WHERE m.member_principal_id = p.principal_id ORDER BY r.name FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, ''), l.name,
                       CAST(IIF(p.principal_id = 1, 1, 0) AS bit)
                FROM sys.database_principals p
                LEFT JOIN sys.server_principals l ON l.sid = p.sid AND l.type = 'S'
                WHERE p.type IN ('S','U','G','E','X','C','K') AND p.name NOT IN ('guest','sys','INFORMATION_SCHEMA') ORDER BY p.name
                """,
                r => new ExplorerNode(NodeKind.User, r.GetString(0))
                {
                    Database = db, Detail = r.IsDBNull(1) ? null : r.GetString(1), PasswordLogin = r.IsDBNull(2) ? null : r.GetString(2),
                    IsBuiltIn = r.GetBoolean(3),
                }, ct),
            "tables" => await ObjectsAsync(db, "'U'", NodeKind.Table, "table", true, ct),
            "views" => await ObjectsAsync(db, "'V'", NodeKind.View, "view", true, ct),
            "procedures" => await ObjectsAsync(db, "'P','PC'", NodeKind.Procedure, "procedure", false, ct),
            "functions" => await ObjectsAsync(db, "'FN','IF','TF','FS','FT'", NodeKind.Function, "function", false, ct),
            "table" =>
            [
                Folder("Columns", "columns", db, obj), Folder("Keys and constraints", "constraints", db, obj),
                Folder("Indexes", "indexes", db, obj), Folder("Triggers", "triggers", db, obj),
            ],
            "view" or "columns" => await ColumnsAsync(obj!, ct),
            "constraints" => await ConstraintsAsync(obj!, ct),
            "indexes" => await IndexesAsync(obj!, ct),
            "triggers" => await TriggersAsync(obj!, ct),
            _ => [],
        };
    }

    private static ExplorerNode Folder(string title, string key, string database = "", DbObjectRef? obj = null) =>
        new(NodeKind.Folder, title) { Key = key, Database = database, Object = obj, CanExpand = true };

    private async Task<IReadOnlyList<ExplorerNode>> DatabasesAsync(bool system, CancellationToken ct)
    {
        var nodes = new List<ExplorerNode>();
        if (!system) nodes.Add(Folder("System databases", "systemdatabases"));
        foreach (var d in (await GetDatabasesAsync(ct)).Where(d => d.IsSystem == system))
        {
            nodes.Add(new ExplorerNode(NodeKind.Database, d.Name)
            {
                Key = "database", Database = d.Name, CanExpand = d.IsOnline, IsUnavailable = !d.IsOnline,
                Detail = d.IsOnline ? null : d.State.Replace('_', ' ').ToLowerInvariant(),
            });
        }
        return nodes;
    }

    private async Task<IReadOnlyList<ExplorerNode>> ObjectsAsync(string db, string types, NodeKind kind, string key, bool canExpand, CancellationToken ct) =>
        await server.QueryAsync(db,
            $"SELECT SCHEMA_NAME(schema_id), name FROM sys.objects WHERE type IN ({types}) AND is_ms_shipped = 0 ORDER BY 1, 2",
            r => new ExplorerNode(kind, $"{r.GetString(0)}.{r.GetString(1)}")
            {
                Key = key, Database = db, CanExpand = canExpand, Object = new DbObjectRef(db, r.GetString(0), r.GetString(1), kind),
            }, ct);

    private async Task<IReadOnlyList<ExplorerNode>> ColumnsAsync(DbObjectRef obj, CancellationToken ct) =>
        await server.QueryAsync(obj.Database, $"""
            SELECT c.name, {TypeSql}, c.is_nullable, c.is_identity, c.is_computed,
                   CAST(IIF(EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
                        WHERE i.is_primary_key = 1 AND ic.object_id = c.object_id AND ic.column_id = c.column_id), 1, 0) AS bit)
            FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
            WHERE c.object_id = OBJECT_ID(@name) ORDER BY c.column_id
            """,
            r => new ExplorerNode(NodeKind.Column, r.GetString(0))
            {
                Database = obj.Database, Object = new DbObjectRef(obj.Database, obj.Schema, r.GetString(0), NodeKind.Column),
                Detail = string.Join(", ", new[]
                {
                    r.GetBoolean(5) ? "PK" : null, r.GetString(1), r.GetBoolean(3) ? "identity" : null,
                    r.GetBoolean(4) ? "computed" : null, r.GetBoolean(2) ? "null" : "not null",
                }.Where(s => s != null)),
            }, ct, ("@name", Name(obj)));

    private async Task<IReadOnlyList<ExplorerNode>> ConstraintsAsync(DbObjectRef obj, CancellationToken ct) =>
        await server.QueryAsync(obj.Database, """
            SELECT name, CASE type WHEN 'PK' THEN 'primary key' WHEN 'UQ' THEN 'unique' WHEN 'F' THEN 'foreign key' WHEN 'C' THEN 'check' ELSE 'default' END, type
            FROM sys.objects WHERE parent_object_id = OBJECT_ID(@name) AND type IN ('PK','UQ','F','C','D')
            ORDER BY CASE type WHEN 'PK' THEN 0 WHEN 'UQ' THEN 1 WHEN 'F' THEN 2 WHEN 'C' THEN 3 ELSE 4 END, name
            """,
            r => new ExplorerNode(r.GetString(2).Trim() is "PK" or "UQ" or "F" ? NodeKind.Key : NodeKind.Constraint, r.GetString(0))
            {
                Database = obj.Database, Detail = r.GetString(1),
            }, ct, ("@name", Name(obj)));

    private async Task<IReadOnlyList<ExplorerNode>> IndexesAsync(DbObjectRef obj, CancellationToken ct) =>
        await server.QueryAsync(obj.Database,
            "SELECT name, type_desc, is_unique, is_disabled FROM sys.indexes WHERE object_id = OBJECT_ID(@name) AND index_id > 0 AND is_hypothetical = 0 ORDER BY index_id",
            r => new ExplorerNode(NodeKind.Index, r.GetString(0))
            {
                Database = obj.Database,
                Detail = (r.GetBoolean(2) ? "unique, " : "") + r.GetString(1).ToLowerInvariant() + (r.GetBoolean(3) ? ", disabled" : ""),
            }, ct, ("@name", Name(obj)));

    private async Task<IReadOnlyList<ExplorerNode>> TriggersAsync(DbObjectRef obj, CancellationToken ct) =>
        await server.QueryAsync(obj.Database, "SELECT name, is_disabled FROM sys.triggers WHERE parent_id = OBJECT_ID(@name) ORDER BY name",
            r => new ExplorerNode(NodeKind.Trigger, r.GetString(0))
            {
                Database = obj.Database, Object = new DbObjectRef(obj.Database, obj.Schema, r.GetString(0), NodeKind.Trigger),
                Detail = r.GetBoolean(1) ? "disabled" : null,
            }, ct, ("@name", Name(obj)));

    private string Name(DbObjectRef obj) => server.Provider.Dialect.QualifiedName(obj);

    public async Task<IReadOnlyList<SchemaObject>> GetSchemaAsync(string database, CancellationToken ct)
    {
        var rows = await server.QueryAsync(database, $"""
            SELECT SCHEMA_NAME(o.schema_id), o.name, RTRIM(o.type), c.name, {TypeSql}
            FROM sys.objects o
            LEFT JOIN sys.columns c ON c.object_id = o.object_id AND o.type IN ('U','V')
            LEFT JOIN sys.types t ON t.user_type_id = c.user_type_id
            WHERE o.type IN ('U','V','P','FN','IF','TF') AND o.is_ms_shipped = 0
            ORDER BY 1, 2, c.column_id
            """,
            (SqlDataReader r) => (Schema: r.GetString(0), Name: r.GetString(1), Type: r.GetString(2),
                Column: r.IsDBNull(3) ? null : r.GetString(3), DataType: r.IsDBNull(4) ? "" : r.GetString(4)), ct);

        return rows.GroupBy(r => (r.Schema, r.Name, r.Type)).Select(g => new SchemaObject(g.Key.Schema, g.Key.Name,
            g.Key.Type switch { "U" => NodeKind.Table, "V" => NodeKind.View, "P" => NodeKind.Procedure, _ => NodeKind.Function },
            g.Where(r => r.Column != null).Select(r => new SchemaColumn(r.Column!, r.DataType)).ToList())).ToList();
    }
}
