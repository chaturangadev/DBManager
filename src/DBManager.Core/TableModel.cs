namespace DBManager.Core;

public sealed class TableModel
{
    public string Database { get; set; } = "";
    public string Schema { get; set; } = "";
    public string Name { get; set; } = "";
    public List<ColumnModel> Columns { get; set; } = [];
    public List<IndexModel> Indexes { get; set; } = [];
    public List<ForeignKeyModel> ForeignKeys { get; set; } = [];
    public List<CheckModel> Checks { get; set; } = [];

    /// <summary>Features of the real table that generated scripts do not reproduce.</summary>
    public List<string> Unsupported { get; set; } = [];

    public TableModel Clone() => new()
    {
        Database = Database, Schema = Schema, Name = Name,
        Columns = Columns.ConvertAll(c => c.Clone()),
        Indexes = Indexes.ConvertAll(i => i.Clone()),
        ForeignKeys = ForeignKeys.ConvertAll(f => f.Clone()),
        Checks = [.. Checks],
        Unsupported = [.. Unsupported],
    };
}

public sealed class ColumnModel
{
    /// <summary>Name in the database, or null for a new column.</summary>
    public string? OriginalName { get; set; }
    public string Name { get; set; } = "";
    public string DataType { get; set; } = "";
    public bool IsNullable { get; set; } = true;
    public bool IsIdentity { get; set; }
    public string IdentitySeed { get; set; } = "1";
    public string IdentityIncrement { get; set; } = "1";
    public string? DefaultName { get; set; }
    public string? DefaultExpression { get; set; }
    public string? ComputedExpression { get; set; }
    public bool IsPersisted { get; set; }
    public bool IsRowGuid { get; set; }
    public bool IsSparse { get; set; }

    /// <summary>Set only when it differs from the database default.</summary>
    public string? Collation { get; set; }

    public ColumnModel Clone() => (ColumnModel)MemberwiseClone();
}

public enum IndexKind { PrimaryKey, UniqueConstraint, Index }

public sealed record IndexColumn(string Name, bool Descending = false);

public sealed class IndexModel
{
    public string? OriginalName { get; set; }
    public string Name { get; set; } = "";
    public IndexKind Kind { get; set; } = IndexKind.Index;
    public bool IsUnique { get; set; }
    public bool IsClustered { get; set; }
    public bool IsDisabled { get; set; }
    public List<IndexColumn> Columns { get; set; } = [];
    public List<string> Includes { get; set; } = [];
    public string? Filter { get; set; }

    public IndexModel Clone()
    {
        var copy = (IndexModel)MemberwiseClone();
        copy.Columns = [.. Columns];
        copy.Includes = [.. Includes];
        return copy;
    }
}

public sealed class ForeignKeyModel
{
    public string? OriginalName { get; set; }
    public string Name { get; set; } = "";
    public List<string> Columns { get; set; } = [];
    public string ReferencedSchema { get; set; } = "";
    public string ReferencedTable { get; set; } = "";
    public List<string> ReferencedColumns { get; set; } = [];
    public string OnDelete { get; set; } = "NO ACTION";
    public string OnUpdate { get; set; } = "NO ACTION";
    public bool IsDisabled { get; set; }

    public ForeignKeyModel Clone()
    {
        var copy = (ForeignKeyModel)MemberwiseClone();
        copy.Columns = [.. Columns];
        copy.ReferencedColumns = [.. ReferencedColumns];
        return copy;
    }
}

public sealed record CheckModel(string Name, string Expression, bool IsDisabled);

/// <summary>Blockers stop the change from being applied. Warnings are shown but allowed.</summary>
public sealed record DesignScript(string Sql, IReadOnlyList<string> Blockers, IReadOnlyList<string> Warnings)
{
    public bool HasChanges => Sql.Length > 0;
}
