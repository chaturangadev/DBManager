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
    Task<IReadOnlyList<PropertyItem>> GetDatabasePropertiesAsync(string name, CancellationToken ct);
    Task<IReadOnlyList<SessionInfo>> GetSessionsAsync(CancellationToken ct);
    Task KillSessionAsync(int sessionId, CancellationToken ct);
}
