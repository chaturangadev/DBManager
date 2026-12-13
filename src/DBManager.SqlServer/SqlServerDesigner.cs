using System.Text;
using DBManager.Core;
using Microsoft.Data.SqlClient;

namespace DBManager.SqlServer;

internal sealed class SqlServerDesigner(SqlServerServer server) : ITableDesigner
{
    public IReadOnlyList<string> CommonDataTypes { get; } =
    [
        "int", "bigint", "smallint", "tinyint", "bit", "decimal(18,2)", "money", "float", "real",
        "nvarchar(50)", "nvarchar(255)", "nvarchar(max)", "varchar(50)", "varchar(max)", "nchar(10)", "char(10)",
        "date", "datetime", "datetime2(7)", "datetimeoffset(7)", "time(7)", "smalldatetime",
        "uniqueidentifier", "varbinary(max)", "xml", "rowversion",
    ];

    public Task<TableModel> LoadAsync(DbObjectRef table, CancellationToken ct) => TableReader.LoadAsync(server, table, ct);

    public DesignScript BuildScript(TableModel? original, TableModel modified) => TableDdl.BuildChange(original, modified);

    public async Task ApplyAsync(string database, DesignScript script, CancellationToken ct)
    {
        if (script.Blockers.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, script.Blockers));
        if (!script.HasChanges) return;
        await using var conn = await server.OpenAsync(database, ct);
        await using var cmd = new SqlCommand(script.Sql, conn) { CommandTimeout = 0 };
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>Generates CREATE TABLE and ALTER TABLE statements from table models.</summary>
internal static class TableDdl
{
    private static readonly TsqlDialect D = new();

    private static string Q(string name) => D.Quote(name);
    private static string Table(TableModel t) => $"{Q(t.Schema)}.{Q(t.Name)}";

    public static string CreateTable(TableModel t)
    {
        var sb = new StringBuilder();
        var parts = t.Columns.Select(c => "    " + ColumnDefinition(c, withDefault: true)).ToList();
        parts.AddRange(t.Indexes.Where(i => i.Kind != IndexKind.Index).Select(i => "    " + KeyDefinition(i)));
        parts.AddRange(t.Checks.Select(c => $"    CONSTRAINT {Q(c.Name)} CHECK {c.Expression}"));
        sb.Append($"CREATE TABLE {Table(t)}\r\n(\r\n").Append(string.Join(",\r\n", parts)).Append("\r\n);\r\n");
        foreach (var i in t.Indexes.Where(i => i.Kind == IndexKind.Index)) sb.Append(CreateIndex(t, i));
        foreach (var f in t.ForeignKeys) sb.Append(AddForeignKey(t, f));
        foreach (var c in t.Checks.Where(c => c.IsDisabled)) sb.Append($"ALTER TABLE {Table(t)} NOCHECK CONSTRAINT {Q(c.Name)};\r\n");
        foreach (var i in t.Indexes.Where(i => i.IsDisabled)) sb.Append($"ALTER INDEX {Q(i.Name)} ON {Table(t)} DISABLE;\r\n");
        return sb.ToString();
    }

    private static string ColumnDefinition(ColumnModel c, bool withDefault)
    {
        if (c.ComputedExpression != null)
            return $"{Q(c.Name)} AS {Parens(c.ComputedExpression)}{(c.IsPersisted ? " PERSISTED" + (c.IsNullable ? "" : " NOT NULL") : "")}";
        var sb = new StringBuilder($"{Q(c.Name)} {c.DataType.Trim()}");
        if (c.Collation != null) sb.Append($" COLLATE {c.Collation}");
        if (c.IsSparse) sb.Append(" SPARSE");
        if (c.IsIdentity) sb.Append($" IDENTITY({c.IdentitySeed},{c.IdentityIncrement})");
        sb.Append(c.IsNullable ? " NULL" : " NOT NULL");
        if (c.IsRowGuid) sb.Append(" ROWGUIDCOL");
        if (withDefault && HasDefault(c)) sb.Append($"{Constraint(c.DefaultName)} DEFAULT {Parens(c.DefaultExpression!)}");
        return sb.ToString();
    }

    private static string Parens(string expression)
    {
        var text = expression.Trim();
        return text.StartsWith('(') && text.EndsWith(')') ? text : $"({text})";
    }

    private static string Constraint(string? name) => string.IsNullOrWhiteSpace(name) ? "" : $" CONSTRAINT {Q(name)}";

    private static bool HasDefault(ColumnModel c) => !string.IsNullOrWhiteSpace(c.DefaultExpression);

    private static string KeyColumns(IndexModel i) => string.Join(", ", i.Columns.Select(c => Q(c.Name) + (c.Descending ? " DESC" : "")));

    private static string KeyDefinition(IndexModel i) =>
        $"{Constraint(i.Name).TrimStart()} {(i.Kind == IndexKind.PrimaryKey ? "PRIMARY KEY" : "UNIQUE")} {(i.IsClustered ? "CLUSTERED" : "NONCLUSTERED")} ({KeyColumns(i)})".TrimStart();

    private static string CreateIndex(TableModel t, IndexModel i)
    {
        if (i.Kind != IndexKind.Index) return $"ALTER TABLE {Table(t)} ADD {KeyDefinition(i)};\r\n";
        var sql = $"CREATE {(i.IsUnique ? "UNIQUE " : "")}{(i.IsClustered ? "CLUSTERED" : "NONCLUSTERED")} INDEX {Q(i.Name)} ON {Table(t)} ({KeyColumns(i)})";
        if (i.Includes.Count > 0) sql += $" INCLUDE ({string.Join(", ", i.Includes.Select(Q))})";
        if (!string.IsNullOrWhiteSpace(i.Filter)) sql += $" WHERE {i.Filter}";
        return sql + ";\r\n";
    }

    private static string AddForeignKey(TableModel t, ForeignKeyModel f)
    {
        var sql = $"ALTER TABLE {Table(t)} {(f.IsDisabled ? "WITH NOCHECK " : "WITH CHECK ")}ADD{Constraint(f.Name)} FOREIGN KEY ({string.Join(", ", f.Columns.Select(Q))}) " +
                  $"REFERENCES {Q(f.ReferencedSchema)}.{Q(f.ReferencedTable)} ({string.Join(", ", f.ReferencedColumns.Select(Q))})";
        if (f.OnDelete != "NO ACTION") sql += $" ON DELETE {f.OnDelete}";
        if (f.OnUpdate != "NO ACTION") sql += $" ON UPDATE {f.OnUpdate}";
        sql += ";\r\n";
        if (f.IsDisabled && !string.IsNullOrWhiteSpace(f.Name)) sql += $"ALTER TABLE {Table(t)} NOCHECK CONSTRAINT {Q(f.Name)};\r\n";
        return sql;
    }

    public static DesignScript BuildChange(TableModel? original, TableModel modified)
    {
        var blockers = Validate(modified);
        var warnings = new List<string>();
        var body = original == null ? CreateTable(modified) : AlterTable(original, modified, blockers, warnings);
        // XACT_ABORT makes any error undo everything, so the table is never left half changed.
        var sql = body.Length == 0 ? "" : $"SET XACT_ABORT ON;\r\nBEGIN TRANSACTION;\r\n\r\n{body}\r\nCOMMIT TRANSACTION;\r\n";
        return new DesignScript(sql, blockers, warnings);
    }

    private static List<string> Validate(TableModel t)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(t.Name)) errors.Add("Enter a table name.");
        if (string.IsNullOrWhiteSpace(t.Schema)) errors.Add("Enter a schema name.");
        if (t.Columns.Count == 0) errors.Add("Add at least one column.");
        if (t.Columns.Any(c => string.IsNullOrWhiteSpace(c.Name))) errors.Add("Every column needs a name.");
        foreach (var c in t.Columns.Where(c => c.ComputedExpression == null && string.IsNullOrWhiteSpace(c.DataType)))
            errors.Add($"Column {c.Name} needs a data type.");
        foreach (var g in t.Columns.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1 && g.Key.Length > 0))
            errors.Add($"Column name {g.Key} is used more than once.");
        if (t.Columns.Count(c => c.IsIdentity) > 1) errors.Add("Only one column can be an identity column.");
        foreach (var c in t.Columns.Where(c => c.IsIdentity && c.IsNullable)) errors.Add($"Identity column {c.Name} can't allow nulls.");
        foreach (var c in t.Columns.Where(c => c.IsIdentity && HasDefault(c))) errors.Add($"Identity column {c.Name} can't have a default.");
        if (t.Indexes.Count(i => i.IsClustered) > 1) errors.Add("Only one key or index can be clustered.");
        if (t.Indexes.Count(i => i.Kind == IndexKind.PrimaryKey) > 1) errors.Add("Only one primary key is allowed.");

        var columns = new Dictionary<string, ColumnModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in t.Columns) columns.TryAdd(c.Name, c);
        foreach (var i in t.Indexes)
        {
            var label = string.IsNullOrWhiteSpace(i.Name) ? "The new index" : i.Name;
            if (i.Kind == IndexKind.Index && string.IsNullOrWhiteSpace(i.Name)) errors.Add("Every index needs a name.");
            if (i.Columns.Count == 0) errors.Add($"{label} needs at least one column.");
            foreach (var c in i.Columns.Select(c => c.Name).Concat(i.Includes).Where(c => !columns.ContainsKey(c)))
                errors.Add($"{label} uses column {c}, which isn't in the table.");
            if (i.Kind == IndexKind.PrimaryKey)
                foreach (var c in i.Columns.Where(c => columns.TryGetValue(c.Name, out var m) && m.IsNullable))
                    errors.Add($"Primary key column {c.Name} can't allow nulls.");
        }
        foreach (var f in t.ForeignKeys)
        {
            var label = string.IsNullOrWhiteSpace(f.Name) ? "The new foreign key" : f.Name;
            if (f.Columns.Count == 0 || string.IsNullOrWhiteSpace(f.ReferencedTable)) errors.Add($"{label} needs columns and a referenced table.");
            else if (f.Columns.Count != f.ReferencedColumns.Count) errors.Add($"{label} must have the same number of columns on both sides.");
            foreach (var c in f.Columns.Where(c => !columns.ContainsKey(c))) errors.Add($"{label} uses column {c}, which isn't in the table.");
        }
        return errors;
    }

    private static string AlterTable(TableModel before, TableModel after, List<string> blockers, List<string> warnings)
    {
        var sb = new StringBuilder();
        var table = Table(after);
        if (before.Schema != after.Schema || before.Name != after.Name) blockers.Add("Renaming a table isn't supported in the designer.");

        var kept = after.Columns.Where(c => c.OriginalName != null).ToDictionary(c => c.OriginalName!);
        var removed = before.Columns.Where(c => !kept.ContainsKey(c.Name)).ToList();
        var added = after.Columns.Where(c => c.OriginalName == null).ToList();
        string Renamed(string name) => kept.TryGetValue(name, out var c) ? c.Name : name;

        // Compare keys using the new column names, so a rename alone doesn't rebuild indexes.
        string IndexSignature(IndexModel i, bool old) => string.Join("|", i.Kind, i.Name, i.IsUnique, i.IsClustered, i.Filter ?? "",
            string.Join(",", i.Columns.Select(c => $"{(old ? Renamed(c.Name) : c.Name)} {c.Descending}")),
            string.Join(",", i.Includes.Select(c => old ? Renamed(c) : c)));
        string KeySignature(ForeignKeyModel f, bool old) => string.Join("|", f.Name, f.ReferencedSchema, f.ReferencedTable, f.OnDelete, f.OnUpdate,
            string.Join(",", f.Columns.Select(c => old ? Renamed(c) : c)), string.Join(",", f.ReferencedColumns));

        var newIndexes = after.Indexes.Where(i => !before.Indexes.Any(b => b.Name == i.OriginalName && IndexSignature(b, true) == IndexSignature(i, false))).ToList();
        var oldIndexes = before.Indexes.Where(b => !after.Indexes.Any(i => i.OriginalName == b.Name && IndexSignature(b, true) == IndexSignature(i, false))).ToList();
        var newKeys = after.ForeignKeys.Where(f => !before.ForeignKeys.Any(b => b.Name == f.OriginalName && KeySignature(b, true) == KeySignature(f, false))).ToList();
        var oldKeys = before.ForeignKeys.Where(b => !after.ForeignKeys.Any(f => f.OriginalName == b.Name && KeySignature(b, true) == KeySignature(f, false))).ToList();

        foreach (var f in oldKeys) sb.Append($"ALTER TABLE {table} DROP CONSTRAINT {Q(f.Name)};\r\n");
        foreach (var i in oldIndexes)
            sb.Append(i.Kind == IndexKind.Index ? $"DROP INDEX {Q(i.Name)} ON {table};\r\n" : $"ALTER TABLE {table} DROP CONSTRAINT {Q(i.Name)};\r\n");

        var renames = new StringBuilder();
        var alters = new StringBuilder();
        var defaults = new StringBuilder();
        foreach (var old in before.Columns)
        {
            if (!kept.TryGetValue(old.Name, out var now)) continue;
            if (old.IsIdentity != now.IsIdentity || (now.IsIdentity && (old.IdentitySeed != now.IdentitySeed || old.IdentityIncrement != now.IdentityIncrement)))
                blockers.Add($"Changing identity on {old.Name} needs the whole table to be rebuilt, which this designer doesn't do.");
            if ((old.ComputedExpression ?? "") != (now.ComputedExpression ?? "") || old.IsPersisted != now.IsPersisted)
                blockers.Add($"Changing the formula of {old.Name} isn't supported. Remove the column and add it again.");

            var typeChanged = old.ComputedExpression == null && !Same(old.DataType, now.DataType);
            var nullChanged = old.ComputedExpression == null && old.IsNullable != now.IsNullable;
            var defaultChanged = (old.DefaultExpression ?? "") != (now.DefaultExpression ?? "") && (HasDefault(old) || HasDefault(now));

            if ((typeChanged || defaultChanged) && old.DefaultName != null)
                sb.Append($"ALTER TABLE {table} DROP CONSTRAINT {Q(old.DefaultName)};\r\n");
            if (old.Name != now.Name)
            {
                renames.Append($"EXEC sp_rename {TsqlDialect.StringLiteral($"{table}.{Q(old.Name)}")}, {TsqlDialect.StringLiteral(now.Name)}, 'COLUMN';\r\n");
                warnings.Add($"Renaming {old.Name} doesn't update views, procedures or applications that use the old name.");
            }
            if (typeChanged || nullChanged)
            {
                var collation = now.Collation != null ? $" COLLATE {now.Collation}" : "";
                alters.Append($"ALTER TABLE {table} ALTER COLUMN {Q(now.Name)} {now.DataType.Trim()}{collation} {(now.IsNullable ? "NULL" : "NOT NULL")};\r\n");
                if (typeChanged) warnings.Add($"Changing {now.Name} from {old.DataType} to {now.DataType} can fail or lose detail if existing values don't fit.");
                if (nullChanged && !now.IsNullable) warnings.Add($"Making {now.Name} required fails if any row has a null there.");
            }
            if ((typeChanged || defaultChanged) && HasDefault(now))
            {
                // A changed default keeps its name; only a new one needs SQL Server to make a name up.
                defaults.Append($"ALTER TABLE {table} ADD{Constraint(now.DefaultName)} DEFAULT {Parens(now.DefaultExpression!)} FOR {Q(now.Name)};\r\n");
            }
        }
        sb.Append(renames);

        foreach (var c in removed)
        {
            if (c.DefaultName != null) sb.Append($"ALTER TABLE {table} DROP CONSTRAINT {Q(c.DefaultName)};\r\n");
            sb.Append($"ALTER TABLE {table} DROP COLUMN {Q(c.Name)};\r\n");
            warnings.Add($"Column {c.Name} and all its data will be permanently deleted.");
        }
        foreach (var c in added)
        {
            sb.Append($"ALTER TABLE {table} ADD {ColumnDefinition(c, withDefault: true)};\r\n");
            if (c is { IsNullable: false, IsIdentity: false, ComputedExpression: null } && !HasDefault(c) && !Same(c.DataType, "rowversion"))
                warnings.Add($"New column {c.Name} is required and has no default, so this fails if the table has rows.");
        }
        sb.Append(alters).Append(defaults);
        foreach (var i in newIndexes) sb.Append(CreateIndex(after, i));
        foreach (var f in newKeys) sb.Append(AddForeignKey(after, f));
        return sb.ToString();
    }

    private static bool Same(string a, string b) =>
        a.Replace(" ", "").Equals(b.Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
}
