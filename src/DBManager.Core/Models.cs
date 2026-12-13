using System.Text.Json.Serialization;

namespace DBManager.Core;

public enum AuthMode { Windows, Password }

public enum EncryptMode { Optional, Mandatory, Strict }

/// <summary>A saved server connection. The plain password is never serialised.</summary>
public sealed class ConnectionProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Engine { get; set; } = "SqlServer";
    public string Server { get; set; } = "";
    public string Database { get; set; } = "";
    public AuthMode Auth { get; set; } = AuthMode.Windows;
    public string UserName { get; set; } = "";
    public bool SavePassword { get; set; }
    public string? ProtectedPassword { get; set; }
    public EncryptMode Encrypt { get; set; } = EncryptMode.Mandatory;
    public bool TrustServerCertificate { get; set; }
    public int ConnectTimeoutSeconds { get; set; } = 15;
    public string? Color { get; set; }

    /// <summary>Guards against accidents on production servers. Not a security boundary.</summary>
    public bool IsReadOnly { get; set; }

    [JsonIgnore] public string Password { get; set; } = "";

    [JsonIgnore] public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Server : Name;

    public ConnectionProfile Clone() => (ConnectionProfile)MemberwiseClone();
}

public sealed record ServerInfo(string Version, string Edition, string Login, bool SupportsBackupCompression, bool IsAdmin);

[Flags]
public enum DbCapabilities
{
    None = 0,
    MultipleDatabases = 1,
    BackupRestore = 2,
    TableDesigner = 4,
    DataEditing = 8,
    QueryPlans = 16,
    Sessions = 32,
}

public enum NodeKind
{
    Folder, Database, Table, View, Procedure, Function, Column, Key, Index, Trigger, Login, Constraint
}

/// <summary>Identifies a database object. Schema is empty for engines without schemas.</summary>
public sealed record DbObjectRef(string Database, string Schema, string Name, NodeKind Kind);

public sealed record ExplorerNode(NodeKind Kind, string Title)
{
    /// <summary>Opaque key the provider uses to work out children, for example "tables".</summary>
    public string Key { get; init; } = "";
    public string? Detail { get; init; }
    public DbObjectRef? Object { get; init; }
    public string Database { get; init; } = "";
    public bool CanExpand { get; init; }
    public bool IsUnavailable { get; init; }
}

public sealed record DatabaseInfo(string Name, string State, bool IsOnline, bool IsSystem);

// ---------- Query execution ----------

public sealed record ResultColumn(string Name, string DataType, Type ClrType);

public enum MessageKind { Info, Error, RowCount }

/// <summary>Line is the 1-based line in the executed text, or null when the message has no position there.</summary>
public sealed record QueryMessage(MessageKind Kind, string Text, int? Line = null);

public enum PlanMode { None, Estimated, Actual }

public sealed record QueryOptions(int MaxRows = 100_000, PlanMode Plan = PlanMode.None, int TimeoutSeconds = 0);

public sealed record RunSummary(bool Cancelled, int ErrorCount, TimeSpan Elapsed);

/// <summary>Receives query output. Calls arrive in order on a background thread.</summary>
public interface IQuerySink
{
    void OnResultSet(int index, IReadOnlyList<ResultColumn> columns);
    void OnRows(int index, IReadOnlyList<object?[]> rows);
    void OnResultSetEnd(int index, long rowsKept, bool truncated);
    void OnMessage(QueryMessage message);
    void OnPlan(string planXml);
}

public sealed record ScriptBatch(string Text, int StartLine, int RepeatCount);

// ---------- Scripting ----------

public enum ScriptAction { Create, Alter, Drop, Select, Insert, Update, Delete, Execute }

// ---------- Data editing ----------

public sealed record EditColumn(string Name, string DataType, Type ClrType, bool IsNullable, bool IsKey, string? ReadOnlyReason)
{
    public bool IsReadOnly => ReadOnlyReason != null;
}

public sealed record EditTable(IReadOnlyList<EditColumn> Columns, IReadOnlyList<object?[]> Rows, string? ReadOnlyReason);

public enum RowChangeKind { Insert, Update, Delete }

/// <summary>Touched marks columns the user set. For inserts, untouched columns take their server default.</summary>
public sealed record RowChange(RowChangeKind Kind, object?[] Original, object?[] Current, bool[] Touched);

public sealed class RowSaveException(int changeIndex, string message, bool isConflict, Exception? inner = null)
    : Exception(message, inner)
{
    public int ChangeIndex { get; } = changeIndex;
    public bool IsConflict { get; } = isConflict;
}

// ---------- Backup and restore ----------

public enum BackupType { Full, Differential, Log }

public sealed record BackupRequest(string Database, string ServerPath)
{
    public BackupType Type { get; init; } = BackupType.Full;
    public bool CopyOnly { get; init; } = true;
    public bool Compress { get; init; }
    public bool Checksum { get; init; } = true;
    public bool VerifyAfter { get; init; } = true;
    public bool OverwriteFile { get; init; }
}

public sealed record BackupSetInfo(int Position, string Type, string Database, string Server,
    DateTime? Finished, long SizeBytes, string Version, bool IsCopyOnly);

public sealed record BackupFileInfo(string LogicalName, string PhysicalName, string Type, long SizeBytes);

public sealed record RestoreRequest(string ServerPath, int Position, string TargetDatabase)
{
    public IReadOnlyList<(string LogicalName, string TargetPath)> Files { get; init; } = [];
    public bool IsLog { get; init; }
    public bool ReplaceExisting { get; init; }
    public bool LeaveRestoring { get; init; }
    public bool CloseConnections { get; init; }
}

public sealed record ServerPathEntry(string Name, string FullPath, bool IsDirectory);

/// <summary>Percent is null when only the message changed.</summary>
public sealed record OperationProgress(int? Percent, string Message);

// ---------- Administration ----------

public sealed record SessionInfo(int Id, string Login, string Host, string Program, string Database, string Status,
    string Command, int? BlockedBy, long CpuMs, long Reads, DateTime? LastRequest, string Sql);

public sealed record PropertyItem(string Group, string Name, string Value);

// ---------- Completion ----------

public sealed record SchemaColumn(string Name, string DataType);

public sealed record SchemaObject(string Schema, string Name, NodeKind Kind, IReadOnlyList<SchemaColumn> Columns);
