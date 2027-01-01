namespace DBManager.Core;

/// <summary>Entry point for a database engine. Add an engine by implementing this and registering it.</summary>
public interface IDbProvider
{
    string Engine { get; }
    string DisplayName { get; }
    DbCapabilities Capabilities { get; }
    ISqlDialect Dialect { get; }

    /// <summary>Does not open a connection.</summary>
    IDbServer CreateServer(ConnectionProfile profile);
}

/// <summary>A server reachable with one profile. Services open and close their own connections.</summary>
public interface IDbServer
{
    ConnectionProfile Profile { get; }
    IDbProvider Provider { get; }
    ISchemaExplorer Explorer { get; }
    IObjectScripter Scripter { get; }
    ITableDesigner Designer { get; }
    ITableDataEditor DataEditor { get; }
    IBackupService Backup { get; }
    IServerAdmin Admin { get; }
    IReportService Reports { get; }
    ISearchService Search { get; }
    IImportService Import { get; }

    Task<ServerInfo> TestAsync(CancellationToken ct);

    /// <summary>Opens a dedicated connection that keeps its state between runs.</summary>
    Task<IQuerySession> OpenSessionAsync(string database, CancellationToken ct);
}

public interface ISqlDialect
{
    string Quote(string identifier);

    /// <summary>Leaves simple names bare, for text people read and edit.</summary>
    string QuoteIfNeeded(string identifier);
    string QualifiedName(DbObjectRef obj);
    string Literal(object? value, string dataType);
    string SelectTop(DbObjectRef obj, int rows);
    IReadOnlyList<ScriptBatch> Split(string script);
    ScriptRisk Analyze(string script);

    /// <summary>The statement on the line at this position, or null when that line has none.</summary>
    TextRange? StatementAt(string script, int position);
    IReadOnlyList<string> Keywords { get; }
}

/// <summary>IsReadOnly is conservative: anything not recognised as a plain read counts as a write.</summary>
public sealed record ScriptRisk(bool IsReadOnly, IReadOnlyList<string> UnfilteredWrites);

public interface ISchemaExplorer
{
    Task<IReadOnlyList<DatabaseInfo>> GetDatabasesAsync(CancellationToken ct);

    /// <summary>Pass null for the top level of the tree.</summary>
    Task<IReadOnlyList<ExplorerNode>> GetChildrenAsync(ExplorerNode? parent, CancellationToken ct);

    /// <summary>Tables, views, routines and their columns, for code completion.</summary>
    Task<IReadOnlyList<SchemaObject>> GetSchemaAsync(string database, CancellationToken ct);
}

public interface IQuerySession : IAsyncDisposable
{
    string Database { get; }
    bool IsOpen { get; }
    int SessionId { get; }
    Task ChangeDatabaseAsync(string database, CancellationToken ct);
    Task<RunSummary> ExecuteAsync(string script, QueryOptions options, IQuerySink sink, CancellationToken ct);
    Task<int> GetOpenTransactionCountAsync(CancellationToken ct);
}

public interface IObjectScripter
{
    Task<string> ScriptAsync(DbObjectRef obj, ScriptAction action, CancellationToken ct);
}

public interface ITableDesigner
{
    IReadOnlyList<string> CommonDataTypes { get; }
    Task<TableModel> LoadAsync(DbObjectRef table, CancellationToken ct);

    /// <summary>Pass null as original to create a new table.</summary>
    DesignScript BuildScript(TableModel? original, TableModel modified);
    Task ApplyAsync(string database, DesignScript script, CancellationToken ct);
}

public interface ITableDataEditor
{
    Task<EditTable> LoadAsync(DbObjectRef table, int maxRows, string? filter, CancellationToken ct);

    /// <summary>Converts typed text to the column's type. Throws FormatException with a readable message.</summary>
    object? Parse(EditColumn column, string text);

    /// <summary>Applies every change in one transaction, or none of them.</summary>
    Task SaveAsync(DbObjectRef table, IReadOnlyList<EditColumn> columns, IReadOnlyList<RowChange> changes, CancellationToken ct);
}

public interface IBackupService
{
    Task<string> GetDefaultDirectoryAsync(CancellationToken ct);
    Task<(string Data, string Log)> GetDefaultFileDirectoriesAsync(CancellationToken ct);
    Task<IReadOnlyList<ServerPathEntry>> BrowseAsync(string? path, CancellationToken ct);
    Task BackupAsync(BackupRequest request, IProgress<OperationProgress> progress, CancellationToken ct);
    Task<IReadOnlyList<BackupSetInfo>> ReadSetsAsync(string serverPath, CancellationToken ct);
    Task<IReadOnlyList<BackupFileInfo>> ReadFilesAsync(string serverPath, int position, CancellationToken ct);
    Task RestoreAsync(RestoreRequest request, IProgress<OperationProgress> progress, CancellationToken ct);
}

public interface IServerAdmin
{
    Task CreateDatabaseAsync(string name, CancellationToken ct);
    Task RenameDatabaseAsync(string name, string newName, CancellationToken ct);
    Task DropDatabaseAsync(string name, bool closeConnections, CancellationToken ct);
    Task DropObjectAsync(DbObjectRef obj, CancellationToken ct);

    /// <summary>Code that mentions the old name isn't changed.</summary>
    Task RenameObjectAsync(DbObjectRef obj, string newName, CancellationToken ct);
    Task<IReadOnlyList<PropertyItem>> GetDatabasePropertiesAsync(string name, CancellationToken ct);
    Task<IReadOnlyList<SessionInfo>> GetSessionsAsync(CancellationToken ct);
    Task KillSessionAsync(int sessionId, CancellationToken ct);
    Task<LoginOptions> GetLoginOptionsAsync(CancellationToken ct);
    Task<IReadOnlyList<RoleInfo>> GetRolesAsync(string database, CancellationToken ct);

    /// <summary>Creates the login, the user and its role memberships together, or none of them.</summary>
    Task CreateUserAsync(NewUserRequest request, CancellationToken ct);

    /// <summary>Removes the user from one database. Its login stays.</summary>
    Task DropUserAsync(string database, string user, CancellationToken ct);

    /// <summary>Removes the login. Its users stay in their databases but can't sign in.</summary>
    Task DropLoginAsync(string login, CancellationToken ct);

    /// <summary>Sets a new password and unlocks the login if it was locked out.</summary>
    Task SetPasswordAsync(string login, string password, CancellationToken ct);

    /// <summary>A disabled login can't sign in, but anyone already signed in stays connected. Refuses to disable the login in use.</summary>
    Task SetLoginEnabledAsync(string login, bool enabled, CancellationToken ct);

    Task<IReadOnlyList<RoleInfo>> GetServerRolesAsync(CancellationToken ct);
    Task<IReadOnlyList<string>> GetLoginRolesAsync(string login, CancellationToken ct);

    /// <summary>Makes every change or none of them. Refuses to remove your own last route to full control of the server.</summary>
    Task ChangeServerRolesAsync(string login, IReadOnlyList<string> add, IReadOnlyList<string> remove, CancellationToken ct);

    Task<IReadOnlyList<string>> GetUserRolesAsync(string database, string user, CancellationToken ct);

    /// <summary>Makes every change or none of them.</summary>
    Task ChangeRolesAsync(string database, string user, IReadOnlyList<string> add, IReadOnlyList<string> remove, CancellationToken ct);

    Task<IReadOnlyList<Securable>> GetSecurablesAsync(string database, CancellationToken ct);

    /// <summary>Only permissions given directly to the user, not those that come from roles or apply to single columns.</summary>
    Task<IReadOnlyList<PermissionItem>> GetPermissionsAsync(string database, string user, CancellationToken ct);

    /// <summary>Makes every change or none of them.</summary>
    Task SetPermissionsAsync(string database, string user, IReadOnlyList<PermissionItem> changes, CancellationToken ct);

    Task<MissingLogins> GetMissingLoginsAsync(string database, CancellationToken ct);

    /// <summary>Connects users to logins. Makes every change or none of them.</summary>
    Task AssignLoginsAsync(string database, IReadOnlyList<(string User, string Login)> changes, CancellationToken ct);
}

public interface IReportService
{
    Task<IReadOnlyList<ObjectDependency>> GetDependenciesAsync(DbObjectRef obj, CancellationToken ct);
    Task<IReadOnlyList<DatabaseSize>> GetDatabaseSizesAsync(CancellationToken ct);
    Task<DatabaseSpace> GetSpaceAsync(string database, CancellationToken ct);
    Task<IReadOnlyList<TableSize>> GetTableSizesAsync(string database, CancellationToken ct);

    /// <summary>The statements that took the most time in total, from those the server still remembers.</summary>
    Task<IReadOnlyList<SlowQuery>> GetSlowQueriesAsync(CancellationToken ct);
}

public interface ISearchService
{
    /// <summary>Looks in object names, column names and the code of views, procedures, functions and triggers.</summary>
    Task<IReadOnlyList<SearchHit>> FindInCodeAsync(string database, string text, CancellationToken ct);

    /// <summary>Reads every table. Text matches any part of a value; numbers, dates and unique identifiers match whole. Returns the tables it couldn't read, with the reason.</summary>
    Task<IReadOnlyList<string>> FindValuesAsync(string database, string text, IProgress<ValueSearchProgress> progress, CancellationToken ct);
}

public interface IImportService
{
    /// <summary>The type to offer for a column of the file in a new table.</summary>
    string SuggestType(ImportProfile column, DateOrder dates);
    Task<IReadOnlyList<ImportColumn>> GetColumnsAsync(DbObjectRef table, CancellationToken ct);

    /// <summary>Checks every value first, then writes all rows in one transaction, or none. Returns the number of rows.</summary>
    Task<long> ImportAsync(ImportRequest request, IProgress<ImportProgress> progress, CancellationToken ct);
}
