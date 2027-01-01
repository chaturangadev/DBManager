using DBManager.Core;
using Microsoft.Data.SqlClient;

namespace DBManager.SqlServer;

/// <summary>Roles, permissions and missing logins for existing database users.</summary>
internal sealed partial class SqlServerAdmin
{
    private static readonly string[] DatabasePermissions =
    [
        "CONNECT", "SELECT", "INSERT", "UPDATE", "DELETE", "EXECUTE", "VIEW DEFINITION", "SHOWPLAN", "VIEW DATABASE STATE",
        "CREATE TABLE", "CREATE VIEW", "CREATE PROCEDURE", "CREATE FUNCTION", "ALTER", "CONTROL",
    ];
    private static readonly string[] SchemaPermissions = ["SELECT", "INSERT", "UPDATE", "DELETE", "EXECUTE", "REFERENCES", "VIEW DEFINITION", "ALTER", "CONTROL"];
    private static readonly string[] TablePermissions = ["SELECT", "INSERT", "UPDATE", "DELETE", "REFERENCES", "VIEW DEFINITION", "ALTER", "CONTROL"];
    private static readonly string[] CodePermissions = ["EXECUTE", "VIEW DEFINITION", "ALTER", "CONTROL"];
    private static readonly string[] TableFunctionPermissions = ["SELECT", "VIEW DEFINITION", "ALTER", "CONTROL"];

    public async Task<IReadOnlyList<string>> GetUserRolesAsync(string database, string user, CancellationToken ct) => await server.QueryAsync(database, """
        SELECT r.name FROM sys.database_role_members m
        JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
        JOIN sys.database_principals u ON u.principal_id = m.member_principal_id
        WHERE u.name = @user ORDER BY r.name
        """, r => r.GetString(0), ct, ("@user", user));

    public Task ChangeRolesAsync(string database, string user, IReadOnlyList<string> add, IReadOnlyList<string> remove, CancellationToken ct)
    {
        var name = _d.Quote(user);
        return RunTogetherAsync(database,
            [.. add.Select(r => $"ALTER ROLE {_d.Quote(r)} ADD MEMBER {name};"), .. remove.Select(r => $"ALTER ROLE {_d.Quote(r)} DROP MEMBER {name};")], ct);
    }

    public async Task<IReadOnlyList<Securable>> GetSecurablesAsync(string database, CancellationToken ct)
    {
        await using var conn = await server.OpenAsync(database, ct);
        var list = new List<Securable> { new(new SecurableRef(SecurableKind.Database, "", database), "Whole database", DatabasePermissions) };
        // Schemas 16384 and up belong to the fixed roles.
        list.AddRange(await SqlServerServer.QueryAsync(conn,
            "SELECT name FROM sys.schemas WHERE schema_id < 16384 AND name NOT IN ('sys','INFORMATION_SCHEMA','guest') ORDER BY name",
            r => new Securable(new SecurableRef(SecurableKind.Schema, "", r.GetString(0)), "Schema", SchemaPermissions), ct));
        list.AddRange(await SqlServerServer.QueryAsync(conn, """
            SELECT SCHEMA_NAME(schema_id), name, RTRIM(type) FROM sys.objects
            WHERE type IN ('U','V','P','PC','FN','FS','IF','TF','FT') AND is_ms_shipped = 0 ORDER BY 1, 2
            """,
            r =>
            {
                var (type, permissions) = r.GetString(2) switch
                {
                    "U" => ("Table", TablePermissions),
                    "V" => ("View", TablePermissions),
                    "P" or "PC" => ("Procedure", CodePermissions),
                    "FN" or "FS" => ("Function", CodePermissions),
                    _ => ("Function", TableFunctionPermissions),
                };
                return new Securable(new SecurableRef(SecurableKind.Object, r.GetString(0), r.GetString(1)), type, permissions);
            }, ct));
        return list;
    }

    public async Task<IReadOnlyList<PermissionItem>> GetPermissionsAsync(string database, string user, CancellationToken ct)
    {
        await using var conn = await server.OpenAsync(database, ct);
        return await ReadPermissionsAsync(conn, database, user, ct);
    }

    private static async Task<List<PermissionItem>> ReadPermissionsAsync(SqlConnection conn, string database, string user, CancellationToken ct)
    {
        var rows = await SqlServerServer.QueryAsync(conn, """
            SELECT CAST(p.class AS int), ISNULL(s.name, ''), ISNULL(o.name, ''), p.permission_name, RTRIM(p.state)
            FROM sys.database_permissions p
            JOIN sys.database_principals u ON u.principal_id = p.grantee_principal_id
            LEFT JOIN sys.objects o ON p.class = 1 AND o.object_id = p.major_id
            LEFT JOIN sys.schemas s ON s.schema_id = IIF(p.class = 3, p.major_id, o.schema_id)
            WHERE u.name = @user AND (p.class IN (0, 3) OR (p.class = 1 AND p.minor_id = 0 AND o.object_id IS NOT NULL))
            """,
            r => new PermissionItem(
                r.GetInt32(0) switch
                {
                    0 => new SecurableRef(SecurableKind.Database, "", database),
                    3 => new SecurableRef(SecurableKind.Schema, "", r.GetString(1)),
                    _ => new SecurableRef(SecurableKind.Object, r.GetString(1), r.GetString(2)),
                },
                r.GetString(3),
                r.GetString(4) switch { "D" => PermissionState.Deny, "W" => PermissionState.AllowAndPassOn, _ => PermissionState.Allow }),
            ct, ("@user", user));
        // Different people can each have set the same permission. Deny always wins, so that is the one to show.
        return rows.GroupBy(p => (p.Target, p.Permission)).Select(g => g.MaxBy(p => p.State)!).ToList();
    }

    public async Task SetPermissionsAsync(string database, string user, IReadOnlyList<PermissionItem> changes, CancellationToken ct)
    {
        // Permission names can't be quoted or passed as parameters, so allow nothing but words.
        if (changes.FirstOrDefault(c => c.Permission.Length == 0 || !c.Permission.All(x => char.IsAsciiLetterUpper(x) || x == ' ')) is { } bad)
            throw new ArgumentException($"{bad.Permission} isn't a valid permission.");

        await using var conn = await server.OpenAsync(database, ct);
        var before = (await ReadPermissionsAsync(conn, database, user, ct)).ToDictionary(p => (p.Target, p.Permission), p => p.State);
        var name = _d.Quote(user);
        var steps = new List<string>();
        foreach (var c in changes)
        {
            var on = c.Target.Kind switch
            {
                SecurableKind.Database => $"DATABASE::{_d.Quote(c.Target.Name)}",
                SecurableKind.Schema => $"SCHEMA::{_d.Quote(c.Target.Name)}",
                _ => $"OBJECT::{_d.Quote(c.Target.Schema)}.{_d.Quote(c.Target.Name)}",
            };
            switch (c.State)
            {
                case PermissionState.Deny:
                    steps.Add($"DENY {c.Permission} ON {on} TO {name} CASCADE;");
                    break;
                case PermissionState.NotSet:
                    steps.Add($"REVOKE {c.Permission} ON {on} FROM {name} CASCADE;");
                    break;
                case PermissionState.AllowAndPassOn:
                    steps.Add($"GRANT {c.Permission} ON {on} TO {name} WITH GRANT OPTION;");
                    break;
                default:
                    // A plain GRANT leaves an existing right to pass it on in place.
                    if (before.GetValueOrDefault((c.Target, c.Permission)) == PermissionState.AllowAndPassOn)
                        steps.Add($"REVOKE GRANT OPTION FOR {c.Permission} ON {on} FROM {name} CASCADE;");
                    steps.Add($"GRANT {c.Permission} ON {on} TO {name};");
                    break;
            }
        }
        if (steps.Count == 0) return;

        // Closing the connection without COMMIT rolls everything back.
        await ExecuteAsync(conn, $"SET XACT_ABORT ON;\r\nBEGIN TRANSACTION;\r\n{string.Join("\r\n", steps)}", ct);
        // REVOKE succeeds without doing anything when someone else gave the permission, so check what is really there.
        var after = (await ReadPermissionsAsync(conn, database, user, ct)).ToDictionary(p => (p.Target, p.Permission), p => p.State);
        if (changes.FirstOrDefault(c => after.GetValueOrDefault((c.Target, c.Permission)) != c.State) is { } failed)
            throw new InvalidOperationException($"{failed.Permission} on {failed.Target.Name} was set by another user, so only they can change it.");
        await ExecuteAsync(conn, "COMMIT TRANSACTION;", ct);
    }

    public async Task<MissingLogins> GetMissingLoginsAsync(string database, CancellationToken ct)
    {
        await using var conn = await server.OpenAsync(database, ct);
        // Type 1 leaves out users made without a login and those that sign in to the database itself.
        var users = await SqlServerServer.QueryAsync(conn, """
            SELECT name FROM sys.database_principals
            WHERE type = 'S' AND authentication_type = 1 AND principal_id > 4 AND SUSER_SNAME(sid) IS NULL ORDER BY name
            """, r => r.GetString(0), ct);
        var logins = await SqlServerServer.QueryAsync(conn, """
            SELECT l.name FROM sys.server_principals l
            WHERE l.type = 'S' AND l.sid <> 0x01 AND l.name NOT LIKE '##%'
              AND NOT EXISTS (SELECT 1 FROM sys.database_principals u WHERE u.sid = l.sid) ORDER BY l.name
            """, r => r.GetString(0), ct);
        return new MissingLogins(users, logins);
    }

    public Task AssignLoginsAsync(string database, IReadOnlyList<(string User, string Login)> changes, CancellationToken ct) =>
        RunTogetherAsync(database, changes.Select(c => $"ALTER USER {_d.Quote(c.User)} WITH LOGIN = {_d.Quote(c.Login)};").ToList(), ct);

    private async Task RunTogetherAsync(string database, IReadOnlyList<string> steps, CancellationToken ct)
    {
        if (steps.Count == 0) return;
        await server.ExecuteAsync(database, $"SET XACT_ABORT ON;\r\nBEGIN TRANSACTION;\r\n{string.Join("\r\n", steps)}\r\nCOMMIT TRANSACTION;", ct);
    }

    private static async Task ExecuteAsync(SqlConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
