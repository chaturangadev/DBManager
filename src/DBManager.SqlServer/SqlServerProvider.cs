using System.Data;
using DBManager.Core;
using Microsoft.Data.SqlClient;

namespace DBManager.SqlServer;

public sealed class SqlServerProvider : IDbProvider
{
    public string Engine => "SqlServer";
    public string DisplayName => "Microsoft SQL Server";
    public DbCapabilities Capabilities => DbCapabilities.MultipleDatabases | DbCapabilities.BackupRestore | DbCapabilities.TableDesigner
        | DbCapabilities.DataEditing | DbCapabilities.QueryPlans | DbCapabilities.Sessions | DbCapabilities.Users
        | DbCapabilities.Reports | DbCapabilities.RenameObjects | DbCapabilities.Search | DbCapabilities.Import;
    public ISqlDialect Dialect { get; } = new TsqlDialect();

    public IDbServer CreateServer(ConnectionProfile profile) => new SqlServerServer(this, profile);
}

public sealed class SqlServerServer : IDbServer
{
    public SqlServerServer(SqlServerProvider provider, ConnectionProfile profile)
    {
        Provider = provider;
        Profile = profile;
        Explorer = new SqlServerExplorer(this);
        Designer = new SqlServerDesigner(this);
        Scripter = new SqlServerScripter(this);
        DataEditor = new SqlServerDataEditor(this);
        Backup = new SqlServerBackup(this);
        Admin = new SqlServerAdmin(this);
        Reports = new SqlServerReports(this);
        Search = new SqlServerSearch(this);
        Import = new SqlServerImport(this);
    }

    public ConnectionProfile Profile { get; }
    public IDbProvider Provider { get; }
    public ISchemaExplorer Explorer { get; }
    public IObjectScripter Scripter { get; }
    public ITableDesigner Designer { get; }
    public ITableDataEditor DataEditor { get; }
    public IBackupService Backup { get; }
    public IServerAdmin Admin { get; }
    public IReportService Reports { get; }
    public ISearchService Search { get; }
    public IImportService Import { get; }

    /// <summary>The profile's database, or the login's default when none was given.</summary>
    internal string ConnectionString(string? database = null)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = Profile.Server,
            ApplicationName = "DBManager",
            ConnectTimeout = Profile.ConnectTimeoutSeconds,
            TrustServerCertificate = Profile.TrustServerCertificate,
            Encrypt = Profile.Encrypt switch
            {
                EncryptMode.Optional => SqlConnectionEncryptOption.Optional,
                EncryptMode.Strict => SqlConnectionEncryptOption.Strict,
                _ => SqlConnectionEncryptOption.Mandatory,
            },
            // A pooled connection stays attached to its database after use, which blocks restore, rename and drop.
            Pooling = false,
        };
        var db = string.IsNullOrEmpty(database) ? Profile.Database : database;
        if (!string.IsNullOrEmpty(db)) builder.InitialCatalog = db;
        if (Profile.Auth == AuthMode.Windows) builder.IntegratedSecurity = true;
        else
        {
            builder.UserID = Profile.UserName;
            builder.Password = Profile.Password;
        }
        return builder.ConnectionString;
    }

    internal async Task<SqlConnection> OpenAsync(string? database, CancellationToken ct)
    {
        var conn = new SqlConnection(ConnectionString(database));
        try
        {
            await conn.OpenAsync(ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    internal async Task<List<T>> QueryAsync<T>(string? database, string sql, Func<SqlDataReader, T> map, CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        await using var conn = await OpenAsync(database, ct);
        return await QueryAsync(conn, sql, map, ct, parameters);
    }

    internal static async Task<List<T>> QueryAsync<T>(SqlConnection conn, string sql, Func<SqlDataReader, T> map, CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        await using var cmd = Command(conn, sql, parameters);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var list = new List<T>();
        while (await reader.ReadAsync(ct)) list.Add(map(reader));
        return list;
    }

    internal async Task ExecuteAsync(string? database, string sql, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        await using var conn = await OpenAsync(database, ct);
        await using var cmd = Command(conn, sql, parameters);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static SqlCommand Command(SqlConnection conn, string sql, (string Name, object? Value)[] parameters)
    {
        var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        foreach (var (name, value) in parameters)
        {
            if (value is string s) cmd.Parameters.Add(name, SqlDbType.NVarChar, s.Length > 4000 ? -1 : 4000).Value = s;
            else cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        return cmd;
    }

    public async Task<ServerInfo> TestAsync(CancellationToken ct) => (await QueryAsync((string?)null, """
        SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(50)), CAST(SERVERPROPERTY('Edition') AS nvarchar(200)), SUSER_SNAME(),
               CAST(SERVERPROPERTY('EngineEdition') AS int), ISNULL(IS_SRVROLEMEMBER('sysadmin'), 0)
        """,
        r => new ServerInfo(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? "" : r.GetString(2),
            SupportsBackupCompression: r.GetInt32(3) != 4, IsAdmin: r.GetInt32(4) == 1), ct))[0];

    public async Task<IQuerySession> OpenSessionAsync(string database, CancellationToken ct) =>
        new SqlServerSession(await OpenAsync(database, ct));
}
