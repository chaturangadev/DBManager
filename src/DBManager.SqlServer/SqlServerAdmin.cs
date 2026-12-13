using DBManager.Core;
using Microsoft.Data.SqlClient;

namespace DBManager.SqlServer;

internal sealed class SqlServerAdmin(SqlServerServer server) : IServerAdmin
{
    private readonly ISqlDialect _d = server.Provider.Dialect;

    internal static bool IsSystem(string name) => name.ToLowerInvariant() is "master" or "model" or "msdb" or "tempdb";

    private static void RejectSystem(string name)
    {
        if (IsSystem(name)) throw new InvalidOperationException($"{name} is a system database and can't be changed here.");
    }

    public Task CreateDatabaseAsync(string name, CancellationToken ct) =>
        server.ExecuteAsync("master", $"CREATE DATABASE {_d.Quote(name)}", ct);

    public Task RenameDatabaseAsync(string name, string newName, CancellationToken ct)
    {
        RejectSystem(name);
        return server.ExecuteAsync("master", $"ALTER DATABASE {_d.Quote(name)} MODIFY NAME = {_d.Quote(newName)}", ct);
    }

    public async Task DropDatabaseAsync(string name, bool closeConnections, CancellationToken ct)
    {
        RejectSystem(name);
        var db = _d.Quote(name);
        await using var conn = await server.OpenAsync("master", ct);
        var online = (await SqlServerServer.QueryAsync(conn, "SELECT state FROM sys.databases WHERE name = @n", r => r.GetByte(0) == 0, ct, ("@n", name))).FirstOrDefault();
        if (!closeConnections || !online)
        {
            await using var drop = new SqlCommand($"DROP DATABASE {db}", conn) { CommandTimeout = 300 };
            await drop.ExecuteNonQueryAsync(ct);
            return;
        }
        await using var cmd = new SqlCommand($"""
            ALTER DATABASE {db} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
            BEGIN TRY DROP DATABASE {db}; END TRY
            BEGIN CATCH ALTER DATABASE {db} SET MULTI_USER; THROW; END CATCH
            """, conn) { CommandTimeout = 300 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public Task DropObjectAsync(DbObjectRef obj, CancellationToken ct) =>
        server.ExecuteAsync(obj.Database, SqlServerScripter.DropStatement(_d, obj), ct);

    public async Task<IReadOnlyList<PropertyItem>> GetDatabasePropertiesAsync(string name, CancellationToken ct)
    {
        var items = new List<PropertyItem>();
        await using var conn = await server.OpenAsync("master", ct);
        items.AddRange((await SqlServerServer.QueryAsync(conn, """
            SELECT state_desc, SUSER_SNAME(owner_sid), create_date, compatibility_level, collation_name, recovery_model_desc,
                   user_access_desc, is_read_only, is_auto_close_on, is_auto_shrink_on, page_verify_option_desc, snapshot_isolation_state_desc, is_read_committed_snapshot_on
            FROM sys.databases WHERE name = @n
            """,
            r =>
            {
                string T(int i) => r.IsDBNull(i) ? "" : ValueFormatter.Format(r.GetValue(i), "datetime");
                string YesNo(int i) => r.GetBoolean(i) ? "Yes" : "No";
                return new PropertyItem[]
                {
                    new("General", "State", T(0)), new("General", "Owner", T(1)), new("General", "Created", T(2)),
                    new("General", "Compatibility level", T(3)), new("General", "Collation", T(4)),
                    new("Options", "Recovery model", T(5)), new("Options", "User access", T(6)), new("Options", "Read-only", YesNo(7)),
                    new("Options", "Auto close", YesNo(8)), new("Options", "Auto shrink", YesNo(9)), new("Options", "Page verify", T(10)),
                    new("Options", "Snapshot isolation", T(11)), new("Options", "Read committed snapshot", YesNo(12)),
                };
            }, ct, ("@n", name))).SelectMany(x => x));

        items.AddRange(await SqlServerServer.QueryAsync(conn, """
            SELECT name, type_desc, CAST(size AS bigint) * 8192, physical_name FROM sys.master_files WHERE database_id = DB_ID(@n) ORDER BY type, file_id
            """, r => new PropertyItem("Files", $"{r.GetString(0)} ({r.GetString(1).ToLowerInvariant()})", $"{FormatSize(r.GetInt64(2))}  {r.GetString(3)}"), ct, ("@n", name)));

        try
        {
            items.AddRange(await SqlServerServer.QueryAsync(conn, """
                SELECT type, MAX(backup_finish_date) FROM msdb.dbo.backupset WHERE database_name = @n AND type IN ('D','I','L') GROUP BY type
                """, r => new PropertyItem("Last backup", r.GetString(0) switch { "D" => "Full", "I" => "Differential", _ => "Log" },
                ValueFormatter.Format(r.GetValue(1), "smalldatetime")), ct, ("@n", name)));
        }
        catch (SqlException)
        {
            items.Add(new PropertyItem("Last backup", "Not available", "You don't have permission to read the backup history."));
        }
        return items;
    }

    private static string FormatSize(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):N2} GB" : $"{bytes / (double)(1L << 20):N1} MB";

    public async Task<IReadOnlyList<SessionInfo>> GetSessionsAsync(CancellationToken ct) => await server.QueryAsync("master", """
        SELECT s.session_id, s.login_name, ISNULL(s.host_name, ''), ISNULL(s.program_name, ''), ISNULL(DB_NAME(s.database_id), ''),
               ISNULL(r.status, s.status), ISNULL(r.command, ''), NULLIF(r.blocking_session_id, 0), CAST(s.cpu_time AS bigint), s.logical_reads,
               s.last_request_start_time, ISNULL(t.text, '')
        FROM sys.dm_exec_sessions s
        LEFT JOIN sys.dm_exec_requests r ON r.session_id = s.session_id
        OUTER APPLY (SELECT TOP (1) most_recent_sql_handle FROM sys.dm_exec_connections WHERE session_id = s.session_id ORDER BY connect_time) c
        OUTER APPLY sys.dm_exec_sql_text(ISNULL(r.sql_handle, c.most_recent_sql_handle)) t
        WHERE s.is_user_process = 1 AND s.session_id <> @@SPID
        ORDER BY IIF(r.blocking_session_id > 0, 0, 1), s.session_id
        """,
        r => new SessionInfo(r.GetInt16(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6),
            r.IsDBNull(7) ? null : r.GetInt16(7), r.GetInt64(8), r.GetInt64(9), r.IsDBNull(10) ? null : r.GetDateTime(10), r.GetString(11)), ct);

    public Task KillSessionAsync(int sessionId, CancellationToken ct) => server.ExecuteAsync("master", $"KILL {sessionId}", ct);
}
