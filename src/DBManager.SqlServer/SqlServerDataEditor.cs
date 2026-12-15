using System.Data;
using System.Data.SqlTypes;
using System.Globalization;
using DBManager.Core;
using Microsoft.Data.SqlClient;

namespace DBManager.SqlServer;

internal sealed class SqlServerDataEditor(SqlServerServer server) : ITableDataEditor
{
    private readonly ISqlDialect _d = server.Provider.Dialect;

    public async Task<EditTable> LoadAsync(DbObjectRef table, int maxRows, string? filter, CancellationToken ct)
    {
        await using var conn = await server.OpenAsync(table.Database, ct);
        var name = ("@n", (object?)_d.QualifiedName(table));
        var info = await SqlServerServer.QueryAsync(conn, """
            SELECT c.name, TYPE_NAME(c.system_type_id), t.name, t.is_assembly_type, c.is_nullable, c.is_identity, c.is_computed, c.column_id
            FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
            WHERE c.object_id = OBJECT_ID(@n, 'U') ORDER BY c.column_id
            """,
            r => new
            {
                Name = r.GetString(0), Type = r.GetBoolean(3) ? r.GetString(2) : r.GetString(1), Clr = r.GetBoolean(3),
                Nullable = r.GetBoolean(4), Identity = r.GetBoolean(5), Computed = r.GetBoolean(6), Id = r.GetInt32(7),
            }, ct, name);
        if (info.Count == 0) throw new InvalidOperationException($"Table {table.Schema}.{table.Name} no longer exists, or you don't have access to it.");

        // The primary key, otherwise the smallest unique index whose columns are all required.
        var keyIds = (await SqlServerServer.QueryAsync(conn, """
            SELECT ic.column_id FROM sys.index_columns ic
            WHERE ic.object_id = OBJECT_ID(@n) AND ic.key_ordinal > 0 AND ic.index_id = (
                SELECT TOP (1) i.index_id FROM sys.indexes i
                WHERE i.object_id = OBJECT_ID(@n) AND i.is_unique = 1 AND i.has_filter = 0 AND i.is_disabled = 0
                  AND NOT EXISTS (SELECT 1 FROM sys.index_columns x JOIN sys.columns c ON c.object_id = x.object_id AND c.column_id = x.column_id
                                  WHERE x.object_id = i.object_id AND x.index_id = i.index_id AND x.key_ordinal > 0 AND c.is_nullable = 1)
                ORDER BY i.is_primary_key DESC, (SELECT COUNT(*) FROM sys.index_columns y WHERE y.object_id = i.object_id AND y.index_id = i.index_id))
            """, r => r.GetInt32(0), ct, name)).ToHashSet();

        var sql = $"SELECT TOP (@top) {string.Join(", ", info.Select(c => _d.Quote(c.Name)))}\r\nFROM {_d.QualifiedName(table)}";
        if (!string.IsNullOrWhiteSpace(filter))
        {
            if (filter.Contains(';') || !_d.Analyze("SELECT 1 WHERE " + filter).IsReadOnly)
                throw new FormatException("The filter must be a plain condition, for example: Price > 100 AND Name LIKE 'A%'");
            sql += $"\r\nWHERE ({filter}\r\n)";
        }
        if (keyIds.Count > 0) sql += $"\r\nORDER BY {string.Join(", ", info.Where(c => keyIds.Contains(c.Id)).Select(c => _d.Quote(c.Name)))}";

        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.Parameters.Add("@top", SqlDbType.Int).Value = maxRows;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var (resultColumns, readers) = ResultReader.Describe(reader);
        var rows = new List<object?[]>();
        while (await reader.ReadAsync(ct)) rows.Add(readers.Select(read => read(reader)).ToArray());

        var columns = info.Select((c, i) => new EditColumn(c.Name, c.Type, resultColumns[i].ClrType, c.Nullable, keyIds.Contains(c.Id),
            c.Identity ? "Identity: the server sets this value."
            : c.Computed ? "Computed: the server calculates this value."
            : c.Type == "timestamp" ? "Row version: the server sets this value."
            : c.Clr || c.Type == "sql_variant" ? $"{c.Type} values can't be edited here."
            : null)).ToList();
        // Without a key, a row is found by all of its original values, as SSMS does. A save that would
        // touch more than one row (exact duplicates) is refused and rolled back.
        return new EditTable(columns, rows, keyIds.Count > 0 || columns.Any(c => IsComparable(c.DataType)) ? null
            : "This table has no key and none of its columns can be compared, so a row can't be found. It is open read-only.");
    }

    // These types don't support comparison.
    private static bool IsComparable(string type) =>
        type is not ("text" or "ntext" or "image" or "xml" or "geography" or "geometry" or "hierarchyid" or "sql_variant");

    public object? Parse(EditColumn column, string text)
    {
        var type = column.DataType.ToLowerInvariant();
        if (type is "nvarchar" or "varchar" or "nchar" or "char" or "ntext" or "text" or "xml" or "sysname") return text;
        text = text.Trim();
        if (text.Length == 0)
            return column.IsNullable ? null : throw new FormatException($"{column.Name} is required.");
        var c = CultureInfo.InvariantCulture;
        const NumberStyles number = NumberStyles.Number; // allows 1,234.50
        bool ok;
        object? value;
        switch (type)
        {
            case "int": ok = int.TryParse(text, number, c, out var i); value = i; break;
            case "bigint": ok = long.TryParse(text, number, c, out var l); value = l; break;
            case "smallint": ok = short.TryParse(text, number, c, out var s); value = s; break;
            case "tinyint": ok = byte.TryParse(text, number, c, out var b); value = b; break;
            case "bit":
                var lower = text.ToLowerInvariant();
                ok = lower is "1" or "0" or "true" or "false" or "yes" or "no";
                value = lower is "1" or "true" or "yes";
                break;
            case "money" or "smallmoney": ok = decimal.TryParse(text, number, c, out var m); value = m; break;
            case "decimal" or "numeric":
                ok = decimal.TryParse(text, number, c, out var d);
                value = d;
                if (!ok || text.Count(char.IsAsciiDigit) > 28)
                {
                    try { value = SqlDecimal.Parse(text.Replace(",", "")); ok = true; }
                    catch (Exception ex) when (ex is FormatException or OverflowException) { ok = false; }
                }
                break;
            case "float": ok = double.TryParse(text, NumberStyles.Float, c, out var f) && double.IsFinite(f); value = f; break;
            case "real": ok = float.TryParse(text, NumberStyles.Float, c, out var r) && float.IsFinite(r); value = r; break;
            case "date" or "datetime" or "datetime2" or "smalldatetime": ok = TryDate(text, out var dt); value = dt; break;
            case "datetimeoffset":
                ok = DateTimeOffset.TryParse(text, c, DateTimeStyles.None, out var o) && char.IsAsciiDigit(text[0]) && text.IndexOf('-') == 4;
                value = o;
                break;
            case "time": ok = TimeSpan.TryParse(text, c, out var t) && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1); value = t; break;
            case "uniqueidentifier": ok = Guid.TryParse(text, out var g); value = g; break;
            case "binary" or "varbinary" or "image":
                try
                {
                    ok = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
                    value = ok ? Convert.FromHexString(text[2..]) : null;
                }
                catch (FormatException) { ok = false; value = null; }
                break;
            default: throw new FormatException($"{column.DataType} values can't be edited here.");
        }
        if (ok) return value;
        throw new FormatException(type switch
        {
            "date" => $"\"{text}\" isn't a valid date. Use yyyy-MM-dd.",
            "datetime" or "datetime2" or "smalldatetime" => $"\"{text}\" isn't a valid date and time. Use yyyy-MM-dd HH:mm:ss.",
            "datetimeoffset" => $"\"{text}\" isn't valid. Use yyyy-MM-dd HH:mm:ss +05:30.",
            "time" => $"\"{text}\" isn't a valid time. Use HH:mm:ss.",
            "bit" => $"\"{text}\" isn't valid. Use 1 or 0.",
            "binary" or "varbinary" or "image" => "Binary values must be hexadecimal, for example 0x1F2B.",
            _ => $"\"{text}\" isn't a valid {column.DataType} value.",
        });
    }

    // Only year-first dates are accepted, because 03/04/2025 means different days to different people.
    private static bool TryDate(string text, out DateTime value) => DateTime.TryParseExact(text,
        ["yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFF", "yyyyMMdd"],
        CultureInfo.InvariantCulture, DateTimeStyles.None, out value);

    public async Task SaveAsync(DbObjectRef table, IReadOnlyList<EditColumn> columns, IReadOnlyList<RowChange> changes, CancellationToken ct)
    {
        if (changes.Count == 0) return;
        await using var conn = await server.OpenAsync(table.Database, ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        for (var i = 0; i < changes.Count; i++)
        {
            await using var cmd = Build(table, columns, changes[i]);
            cmd.Connection = conn;
            cmd.Transaction = tx;
            int affected;
            try
            {
                affected = (int)(await cmd.ExecuteScalarAsync(ct))!;
            }
            catch (SqlException ex)
            {
                throw new RowSaveException(i, ex.Message, isConflict: false, ex);
            }
            // Leaving without a commit rolls everything back.
            if (affected != 1)
                throw new RowSaveException(i, affected == 0
                    ? "This row was changed or deleted by someone else after you opened it. Nothing was saved. Refresh to see the current values."
                    : $"This change would affect {affected} rows instead of one. Nothing was saved.", isConflict: true);
        }
        await tx.CommitAsync(ct);
    }

    private SqlCommand Build(DbObjectRef table, IReadOnlyList<EditColumn> columns, RowChange change)
    {
        var cmd = new SqlCommand { CommandTimeout = 120 };
        var name = _d.QualifiedName(table);
        string sql;
        if (change.Kind == RowChangeKind.Insert)
        {
            var set = Enumerable.Range(0, columns.Count).Where(i => change.Touched[i] && !columns[i].IsReadOnly).ToList();
            sql = set.Count == 0
                ? $"INSERT INTO {name} DEFAULT VALUES"
                : $"INSERT INTO {name} ({string.Join(", ", set.Select(i => _d.Quote(columns[i].Name)))}) VALUES ({string.Join(", ", set.Select(i => Add(cmd, columns[i], change.Current[i])))})";
        }
        else
        {
            var where = Where(cmd, columns, change.Original);
            if (change.Kind == RowChangeKind.Delete) sql = $"DELETE FROM {name} WHERE {where}";
            else
            {
                var set = Enumerable.Range(0, columns.Count).Where(i => change.Touched[i] && !columns[i].IsReadOnly)
                    .Select(i => $"{_d.Quote(columns[i].Name)} = {Add(cmd, columns[i], change.Current[i])}");
                sql = $"UPDATE {name} SET {string.Join(", ", set)} WHERE {where}";
            }
        }
        // @@ROWCOUNT rather than the client's count, which triggers can distort.
        cmd.CommandText = sql + ";\r\nSELECT @@ROWCOUNT;";
        return cmd;
    }

    /// <summary>Matches the row by key (if any) and by its original values, so another user's change is detected.</summary>
    private string Where(SqlCommand cmd, IReadOnlyList<EditColumn> columns, object?[] original)
    {
        var conditions = new List<string>();
        for (var i = 0; i < columns.Count; i++)
            if (columns[i].IsKey) conditions.Add($"{_d.Quote(columns[i].Name)} = {Add(cmd, columns[i], original[i])}");

        // A row version is unique within the database, so it identifies the row even without a key.
        var version = columns.ToList().FindIndex(c => c.DataType == "timestamp");
        if (version >= 0)
        {
            conditions.Add($"{_d.Quote(columns[version].Name)} = {Add(cmd, columns[version], original[version])}");
            return string.Join(" AND ", conditions);
        }
        for (var i = 0; i < columns.Count; i++)
        {
            var type = columns[i].DataType;
            if (!IsComparable(type)) continue;
            if (columns[i].IsKey && !IsText(type)) continue;
            var column = _d.Quote(columns[i].Name);
            if (original[i] == null) conditions.Add($"{column} IS NULL");
            // A binary collation also notices changes in letter case and accents.
            else if (IsText(type)) conditions.Add($"CONVERT(nvarchar(max), {column}) COLLATE Latin1_General_BIN2 = {Add(cmd, columns[i], original[i])}");
            else conditions.Add($"{column} = {Add(cmd, columns[i], original[i])}");
        }
        if (conditions.Count == 0) throw new InvalidOperationException("This row can't be found: the table has no key and no comparable columns.");
        return string.Join(" AND ", conditions);
    }

    private static bool IsText(string type) => type is "nvarchar" or "varchar" or "nchar" or "char" or "sysname";

    private static string Add(SqlCommand cmd, EditColumn column, object? value)
    {
        var name = $"@p{cmd.Parameters.Count}";
        var type = column.DataType switch
        {
            "int" => SqlDbType.Int, "bigint" => SqlDbType.BigInt, "smallint" => SqlDbType.SmallInt, "tinyint" => SqlDbType.TinyInt,
            "bit" => SqlDbType.Bit, "money" or "smallmoney" => SqlDbType.Money, "decimal" or "numeric" => SqlDbType.Decimal,
            "float" => SqlDbType.Float, "real" => SqlDbType.Real, "date" => SqlDbType.Date, "datetime" => SqlDbType.DateTime,
            "smalldatetime" => SqlDbType.SmallDateTime, "datetime2" => SqlDbType.DateTime2, "datetimeoffset" => SqlDbType.DateTimeOffset,
            "time" => SqlDbType.Time, "uniqueidentifier" => SqlDbType.UniqueIdentifier,
            "binary" or "varbinary" or "image" or "timestamp" => SqlDbType.VarBinary,
            _ => SqlDbType.NVarChar,
        };
        var p = cmd.Parameters.Add(name, type);
        if (type == SqlDbType.NVarChar) p.Size = value is string { Length: <= 4000 } ? 4000 : -1;
        p.Value = value ?? DBNull.Value;
        return name;
    }
}
