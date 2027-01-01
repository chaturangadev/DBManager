using DBManager.Core;

namespace DBManager.SqlServer;

/// <summary>Server roles, and enabling or disabling logins.</summary>
internal sealed partial class SqlServerAdmin
{
    public async Task SetLoginEnabledAsync(string login, bool enabled, CancellationToken ct)
    {
        // Every action signs in again, so disabling the login in use would end this connection for good.
        if (!enabled && (await server.QueryAsync("master", "SELECT IIF(SUSER_SID() = SUSER_SID(@login), 1, 0)", r => r.GetInt32(0) == 1, ct, ("@login", login)))[0])
            throw new InvalidOperationException("You're signed in with this login. Connect with a different one to disable it.");
        await server.ExecuteAsync("master", $"ALTER LOGIN {_d.Quote(login)} {(enabled ? "ENABLE" : "DISABLE")}", ct);
    }

    public async Task<IReadOnlyList<RoleInfo>> GetServerRolesAsync(CancellationToken ct) => await server.QueryAsync("master",
        "SELECT name FROM sys.server_principals WHERE type = 'R' AND name <> 'public' ORDER BY IIF(name LIKE '##%', 1, 0), is_fixed_role DESC, name",
        r => new RoleInfo(r.GetString(0), r.GetString(0) switch
        {
            "sysadmin" => "full control of the whole server",
            "securityadmin" => "manage logins and permissions, which can lead to full control",
            "serveradmin" => "change server settings and shut the server down",
            "setupadmin" => "manage linked servers",
            "processadmin" => "end other people's sessions",
            "diskadmin" => "manage backup devices",
            "dbcreator" => "create, change, restore and delete databases",
            "bulkadmin" => "import files with BULK INSERT",
            "##MS_DatabaseConnector##" => "open every database",
            "##MS_DatabaseManager##" => "create and delete databases",
            "##MS_LoginManager##" => "create and delete logins",
            "##MS_DefinitionReader##" => "see the code and structure of everything",
            "##MS_SecurityDefinitionReader##" => "see how security is set up",
            "##MS_PerformanceDefinitionReader##" => "see how performance features are set up",
            "##MS_ServerStateReader##" => "see server activity and performance",
            "##MS_ServerStateManager##" => "see server activity, and clear caches and statistics",
            "##MS_ServerPerformanceStateReader##" => "see server performance",
            "##MS_ServerSecurityStateReader##" => "see security activity",
            _ => "",
        }), ct);

    public async Task<IReadOnlyList<string>> GetLoginRolesAsync(string login, CancellationToken ct) => await server.QueryAsync("master", """
        SELECT r.name FROM sys.server_role_members m
        JOIN sys.server_principals r ON r.principal_id = m.role_principal_id
        JOIN sys.server_principals l ON l.principal_id = m.member_principal_id
        WHERE l.name = @login ORDER BY r.name
        """, r => r.GetString(0), ct, ("@login", login));

    public async Task ChangeServerRolesAsync(string login, IReadOnlyList<string> add, IReadOnlyList<string> remove, CancellationToken ct)
    {
        if (remove.Contains("sysadmin") && await IsOnlyRouteToSysadminAsync(login, ct))
            throw new InvalidOperationException("You have full control of this server only through this login. Connect with a different administrator to remove sysadmin from it.");
        var name = _d.Quote(login);
        await RunTogetherAsync("master",
            [.. add.Select(r => $"ALTER SERVER ROLE {_d.Quote(r)} ADD MEMBER {name};"), .. remove.Select(r => $"ALTER SERVER ROLE {_d.Quote(r)} DROP MEMBER {name};")], ct);
    }

    /// <summary>Windows accounts can also be sysadmin through a group, so look at everything the current sign-in counts as.</summary>
    private async Task<bool> IsOnlyRouteToSysadminAsync(string login, CancellationToken ct)
    {
        var routes = await server.QueryAsync("master", """
            SELECT CAST(IIF(p.sid = SUSER_SID(@login), 1, 0) AS bit) FROM sys.login_token t
            JOIN sys.server_principals p ON p.sid = t.sid
            JOIN sys.server_role_members m ON m.member_principal_id = p.principal_id
            WHERE m.role_principal_id = SUSER_ID('sysadmin') AND t.usage = 'GRANT OR DENY'
            """, r => r.GetBoolean(0), ct, ("@login", login));
        return routes.Count > 0 && routes.All(isThisLogin => isThisLogin);
    }
}
