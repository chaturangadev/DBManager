using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DBManager.Core;
using Microsoft.Data.SqlClient;

namespace DBManager.SqlServer;

/// <summary>Native BACKUP and RESTORE. All paths are on the server, because the server process reads and writes the files.</summary>
internal sealed partial class SqlServerBackup(SqlServerServer server) : IBackupService
{
    private readonly ISqlDialect _d = server.Provider.Dialect;

    public async Task<string> GetDefaultDirectoryAsync(CancellationToken ct)
    {
        // The server property only exists from SQL Server 2019; before that the value is in the registry.
        var path = (await server.QueryAsync("master", "SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(500))",
            r => r.IsDBNull(0) ? null : r.GetString(0), ct))[0];
        if (path != null) return path;
        try
        {
            return (await server.QueryAsync("master", """
                DECLARE @p nvarchar(500);
                EXEC master.dbo.xp_instance_regread N'HKEY_LOCAL_MACHINE', N'Software\Microsoft\MSSQLServer\MSSQLServer', N'BackupDirectory', @p OUTPUT;
                SELECT @p
                """, r => r.IsDBNull(0) ? "" : r.GetString(0), ct))[0];
        }
        catch (SqlException)
        {
            return "";
        }
    }

    public async Task<(string Data, string Log)> GetDefaultFileDirectoriesAsync(CancellationToken ct) => (await server.QueryAsync("master", """
        SELECT ISNULL(CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(500)), LEFT(physical_name, LEN(physical_name) - CHARINDEX('\', REVERSE(physical_name)) + 1)),
               ISNULL(CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(500)), LEFT(physical_name, LEN(physical_name) - CHARINDEX('\', REVERSE(physical_name)) + 1))
        FROM sys.master_files WHERE database_id = 1 AND file_id = 1
        """, r => (r.GetString(0), r.GetString(1)), ct))[0];

    public async Task<IReadOnlyList<ServerPathEntry>> BrowseAsync(string? path, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(path))
        {
            var drives = await server.QueryAsync("master", "EXEC master.sys.xp_fixeddrives", r => r.GetString(0), ct);
            return drives.Count == 0
                ? [new ServerPathEntry("/", "/", true)]
                : drives.Select(d => new ServerPathEntry(d + @":\", d + @":\", true)).ToList();
        }
        var separator = path.StartsWith('/') ? "/" : @"\";
        var entries = await server.QueryAsync("master", "EXEC master.sys.xp_dirtree @p, 1, 1",
            r => new ServerPathEntry(r.GetString(0), path.TrimEnd('\\', '/') + separator + r.GetString(0), r.GetInt32(2) == 0), ct, ("@p", path));
        return entries.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task BackupAsync(BackupRequest request, IProgress<OperationProgress> progress, CancellationToken ct)
    {
        if (request is { Type: BackupType.Differential, CopyOnly: true })
            throw new InvalidOperationException("A differential backup can't be copy-only.");
        var options = new List<string> { request.OverwriteFile ? "INIT" : "NOINIT", "STATS = 5" };
        if (request.Type == BackupType.Differential) options.Add("DIFFERENTIAL");
        if (request.CopyOnly) options.Add("COPY_ONLY");
        if (request.Checksum) options.Add("CHECKSUM");
        if (request.Compress) options.Add("COMPRESSION");

        await using var conn = await server.OpenAsync("master", ct);
        progress.Report(new OperationProgress(0, $"Backing up {request.Database}..."));
        await RunAsync(conn, $"BACKUP {(request.Type == BackupType.Log ? "LOG" : "DATABASE")} {_d.Quote(request.Database)} TO DISK = @path WITH {string.Join(", ", options)}",
            progress, ct, request.ServerPath);
        if (request.VerifyAfter)
        {
            // The file may hold several backups; check the one just written, which is the last.
            var position = (await ReadSetsAsync(request.ServerPath, ct)).Max(s => s.Position);
            progress.Report(new OperationProgress(0, "Verifying the backup file..."));
            await RunAsync(conn, $"RESTORE VERIFYONLY FROM DISK = @path WITH FILE = {position}, STATS = 5{(request.Checksum ? ", CHECKSUM" : "")}", progress, ct, request.ServerPath);
        }
        progress.Report(new OperationProgress(100, "Backup completed."));
    }

    public async Task<IReadOnlyList<BackupSetInfo>> ReadSetsAsync(string serverPath, CancellationToken ct) =>
        await server.QueryAsync("master", "RESTORE HEADERONLY FROM DISK = @p", r => new BackupSetInfo(
            Convert.ToInt32(r["Position"]),
            Convert.ToInt32(r["BackupType"]) switch
            {
                1 => "Full", 2 => "Log", 4 => "File", 5 => "Differential", 6 => "Differential file", 7 => "Partial", 8 => "Differential partial", _ => "Unknown",
            },
            r["DatabaseName"] as string ?? "", r["ServerName"] as string ?? "", r["BackupFinishDate"] as DateTime?,
            r["BackupSize"] is DBNull ? 0 : Convert.ToInt64(r["BackupSize"]),
            $"{r["SoftwareVersionMajor"]}.{r["SoftwareVersionMinor"]}.{r["SoftwareVersionBuild"]}",
            r["IsCopyOnly"] is true), ct, ("@p", serverPath));

    public async Task<IReadOnlyList<BackupFileInfo>> ReadFilesAsync(string serverPath, int position, CancellationToken ct) =>
        await server.QueryAsync("master", $"RESTORE FILELISTONLY FROM DISK = @p WITH FILE = {position}", r => new BackupFileInfo(
            (string)r["LogicalName"], (string)r["PhysicalName"],
            (string)r["Type"] switch { "D" => "Data", "L" => "Log", "S" => "FILESTREAM", "F" => "Full-text", var t => t },
            Convert.ToInt64(r["Size"])), ct, ("@p", serverPath));

    public async Task RestoreAsync(RestoreRequest request, IProgress<OperationProgress> progress, CancellationToken ct)
    {
        if (SqlServerAdmin.IsSystem(request.TargetDatabase)) throw new InvalidOperationException("System databases can't be restored here.");
        var name = _d.Quote(request.TargetDatabase);
        await using var conn = await server.OpenAsync("master", ct);
        var state = await StateAsync(conn, request.TargetDatabase, ct);
        if (state != null && !request.ReplaceExisting && !request.IsLog && state != "RESTORING")
            throw new InvalidOperationException($"Database {request.TargetDatabase} already exists. Choose to replace it, or restore under another name.");

        var options = new List<string> { $"FILE = {request.Position}", "STATS = 5", request.LeaveRestoring ? "NORECOVERY" : "RECOVERY" };
        if (request.ReplaceExisting && !request.IsLog) options.Add("REPLACE");
        options.AddRange(request.Files.Select(f => $"MOVE {TsqlDialect.StringLiteral(f.LogicalName)} TO {TsqlDialect.StringLiteral(f.TargetPath)}"));

        var sql = new StringBuilder();
        var singleUser = request.CloseConnections && state == "ONLINE";
        // Same batch as the restore, so nobody else can take the single allowed connection in between.
        if (singleUser) sql.Append($"ALTER DATABASE {name} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;\r\n");
        sql.Append($"RESTORE {(request.IsLog ? "LOG" : "DATABASE")} {name} FROM DISK = @path WITH {string.Join(", ", options)};");

        progress.Report(new OperationProgress(0, $"Restoring {request.TargetDatabase}..."));
        try
        {
            await RunAsync(conn, sql.ToString(), progress, ct, request.ServerPath);
        }
        finally
        {
            if (singleUser) await RestoreMultiUserAsync(conn, request.TargetDatabase);
        }
        progress.Report(new OperationProgress(100, request.LeaveRestoring
            ? "Restored. The database is waiting for more backups." : "Restore completed."));
    }

    /// <summary>Runs after success, failure and cancellation alike, so it ignores the caller's cancellation.</summary>
    private async Task RestoreMultiUserAsync(SqlConnection conn, string database)
    {
        SqlConnection? fresh = null;
        try
        {
            if (conn.State != ConnectionState.Open) conn = fresh = await server.OpenAsync("master", CancellationToken.None);
            await using var cmd = new SqlCommand(
                $"IF EXISTS (SELECT 1 FROM sys.databases WHERE name = @n AND state = 0 AND user_access = 1) ALTER DATABASE {_d.Quote(database)} SET MULTI_USER WITH ROLLBACK IMMEDIATE", conn);
            cmd.Parameters.Add("@n", SqlDbType.NVarChar, 128).Value = database;
            await cmd.ExecuteNonQueryAsync();
        }
        finally
        {
            if (fresh != null) await fresh.DisposeAsync();
        }
    }

    private static async Task<string?> StateAsync(SqlConnection conn, string database, CancellationToken ct) =>
        (await SqlServerServer.QueryAsync(conn, "SELECT state_desc FROM sys.databases WHERE name = @n", r => r.GetString(0), ct, ("@n", database))).FirstOrDefault();

    [GeneratedRegex(@"^(\d{1,3})\s")]
    private static partial Regex LeadingNumber();

    private static Task RunAsync(SqlConnection conn, string sql, IProgress<OperationProgress> progress, CancellationToken ct, string path) => Task.Run(() =>
    {
        void OnInfo(object? sender, SqlInfoMessageEventArgs e)
        {
            foreach (SqlError error in e.Errors)
            {
                // Message 3211 is "NN percent processed." in the server's language.
                if (error.Number == 3211 && LeadingNumber().Match(error.Message) is { Success: true } m)
                    progress.Report(new OperationProgress(Math.Min(100, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)), error.Message));
                else progress.Report(new OperationProgress(null, error.Message));
            }
        }

        conn.InfoMessage += OnInfo;
        try
        {
            using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 0 };
            cmd.Parameters.Add("@path", SqlDbType.NVarChar, 4000).Value = path;
            using var registration = ct.Register(cmd.Cancel);
            cmd.ExecuteNonQuery();
        }
        catch (SqlException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        finally
        {
            conn.InfoMessage -= OnInfo;
        }
    }, CancellationToken.None);
}
