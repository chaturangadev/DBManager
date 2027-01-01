using System.Data;
using System.Data.SqlTypes;
using System.Text;
using System.Text.RegularExpressions;
using DBManager.Core;
using Microsoft.Data.SqlClient;

namespace DBManager.SqlServer;

internal sealed partial class SqlServerImport(SqlServerServer server) : IImportService
{
    private const int BatchRows = 5000;
    private const int MaxProblems = 10;
    private readonly ISqlDialect _d = server.Provider.Dialect;

    public string SuggestType(ImportProfile column, DateOrder dates) => column.Kind(dates) switch
    {
        ImportKind.Integer when column.WholeDigits <= 9 => "int",
        ImportKind.Integer when column.WholeDigits <= 18 => "bigint",
        ImportKind.Integer or ImportKind.Decimal when column.WholeDigits + column.DecimalDigits <= 38 => DecimalType(column),
        ImportKind.Float => "float",
        ImportKind.Boolean => "bit",
        ImportKind.Date => "date",
        ImportKind.DateTime => "datetime2",
        ImportKind.Time => "time",
        ImportKind.Guid => "uniqueidentifier",
        ImportKind.Empty => "nvarchar(255)",
        _ => column.MaxLength switch { <= 50 => "nvarchar(50)", <= 255 => "nvarchar(255)", <= 1000 => "nvarchar(1000)", <= 4000 => "nvarchar(4000)", _ => "nvarchar(max)" },
    };

    private static string DecimalType(ImportProfile c)
    {
        // Leaves room for larger amounts later.
        var scale = c.DecimalDigits == 0 ? 0 : Math.Max(2, c.DecimalDigits);
        var precision = Math.Min(38, Math.Max(18, c.WholeDigits + scale));
        return precision - scale >= c.WholeDigits ? $"decimal({precision},{scale})" : $"decimal(38,{c.DecimalDigits})";
    }

    /// <summary>Size is in characters, or bytes for varchar and binary. Zero means no limit.</summary>
    private sealed record Target(string Name, string Type, int Size, int Precision, int Scale, bool Nullable, bool HasDefault, string? ReadOnlyReason, Encoding? Encoding)
    {
        public EditColumn Edit { get; } = new(Name, Type, typeof(object), Nullable, false, null);
        public bool IsText => Type is "nvarchar" or "nchar" or "ntext" or "varchar" or "char" or "text" or "xml";
        public bool IsDate => Type is "date" or "datetime" or "datetime2" or "smalldatetime";
    }

    public async Task<IReadOnlyList<ImportColumn>> GetColumnsAsync(DbObjectRef table, CancellationToken ct)
    {
        await using var conn = await server.OpenAsync(table.Database, ct);
        return (await ReadTargetsAsync(conn, null, table, ct)).ConvertAll(t => new ImportColumn(t.Name, t.Type, t.Nullable, t.HasDefault, t.ReadOnlyReason));
    }

    private async Task<List<Target>> ReadTargetsAsync(SqlConnection conn, SqlTransaction? tx, DbObjectRef table, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("""
            SELECT c.name, TYPE_NAME(c.system_type_id), t.is_assembly_type, CAST(c.max_length AS int), CAST(c.precision AS int), CAST(c.scale AS int), c.is_nullable,
                   CAST(IIF(c.default_object_id <> 0, 1, 0) AS bit), c.is_identity, c.is_computed, CAST(COLLATIONPROPERTY(c.collation_name, 'CodePage') AS int)
            FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
            WHERE c.object_id = OBJECT_ID(@n, 'U') ORDER BY c.column_id
            """, conn, tx);
        cmd.Parameters.Add("@n", SqlDbType.NVarChar, 600).Value = _d.QualifiedName(table);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var targets = new List<Target>();
        while (await r.ReadAsync(ct))
        {
            var clr = r.GetBoolean(2);
            var type = clr || r.IsDBNull(1) ? "" : r.GetString(1);
            var length = r.GetInt32(3);
            var size = length < 0 || type is not ("nvarchar" or "nchar" or "varchar" or "char" or "varbinary" or "binary") ? 0 : type is "nvarchar" or "nchar" ? length / 2 : length;
            var encoding = type is "varchar" or "char" or "text" && !r.IsDBNull(10)
                ? r.GetInt32(10) == 65001 ? new UTF8Encoding(false, true)
                    : CodePagesEncodingProvider.Instance.GetEncoding(r.GetInt32(10), EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                : null;
            targets.Add(new Target(r.GetString(0), type, size, r.GetInt32(4), r.GetInt32(5), r.GetBoolean(6), r.GetBoolean(7),
                r.GetBoolean(8) ? "the server numbers it" : r.GetBoolean(9) ? "the server calculates it" : type == "timestamp" ? "the server sets it"
                    : type is "" or "sql_variant" ? "its type can't be imported" : null, encoding));
        }
        if (targets.Count == 0) throw new InvalidOperationException($"Table {table.Schema}.{table.Name} no longer exists, or you don't have access to it.");
        return targets;
    }

    public Task<long> ImportAsync(ImportRequest request, IProgress<ImportProgress> progress, CancellationToken ct) => Task.Run(async () =>
    {
        if (request.Mappings.Count == 0) throw new InvalidOperationException("Choose at least one column to import.");
        var script = "";
        if (request.NewTable != null)
        {
            var design = TableDdl.BuildChange(null, request.NewTable);
            if (design.Blockers.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, design.Blockers));
            script = TableDdl.CreateTable(request.NewTable);
        }

        await using var conn = await server.OpenAsync(request.Table.Database, ct);
        try
        {
            List<Target> targets;
            if (script.Length == 0) targets = await ReadTargetsAsync(conn, null, request.Table, ct);
            else
            {
                // Create it once only to learn its columns. Keeping it during the check would block other people from listing tables.
                await using var trial = (SqlTransaction)await conn.BeginTransactionAsync(ct);
                await CreateAsync(conn, trial, script, ct);
                targets = await ReadTargetsAsync(conn, trial, request.Table, ct);
                await trial.RollbackAsync(ct);
            }
            var columns = request.Mappings.Select(m => (m.Index, Target: targets.Find(t => t.Name.Equals(m.Column, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Column {m.Column} isn't in the table any more."))).ToList();
            if (columns.Find(c => c.Target.ReadOnlyReason != null).Target is { } fixedColumn)
                throw new InvalidOperationException($"{fixedColumn.Name} can't be imported, because {fixedColumn.ReadOnlyReason}.");
            if (columns.GroupBy(c => c.Target).FirstOrDefault(g => g.Count() > 1) is { } twice)
                throw new InvalidOperationException($"{twice.Key.Name} is chosen more than once.");
            if (targets.Find(t => t is { Nullable: false, HasDefault: false, ReadOnlyReason: null } && columns.TrueForAll(c => c.Target != t)) is { } missing)
                throw new InvalidOperationException($"{missing.Name} needs a value in every row. Choose which column of the file goes into it.");

            Check(request, columns, progress, ct);

            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            if (script.Length > 0) await CreateAsync(conn, tx, script, ct);
            var count = await WriteAsync(conn, tx, request, columns, progress, ct);
            await tx.CommitAsync(ct);
            return count;
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            throw new OperationCanceledException(ex.Message, ex, ct);
        }
    }, ct);

    private static async Task CreateAsync(SqlConnection conn, SqlTransaction tx, string script, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(script, conn, tx) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Finds bad values before anything is written, and names the line and column, which the server can't.</summary>
    private void Check(ImportRequest request, List<(int Index, Target Target)> columns, IProgress<ImportProgress> progress, CancellationToken ct)
    {
        var problems = new List<string>();
        long count = 0;
        foreach (var row in request.Source.ReadRows())
        {
            ct.ThrowIfCancellationRequested();
            foreach (var (index, target) in columns)
            {
                try { Convert(target, index < row.Values.Length ? row.Values[index] : null, request.Dates); }
                catch (Exception ex) when (ex is FormatException or OverflowException)
                {
                    problems.Add($"{request.Source.RowLabel} {row.Number}, {target.Name}: {ex.Message}");
                    if (problems.Count < MaxProblems) continue;
                    problems.Add("There may be more.");
                    throw new ImportDataException(problems);
                }
            }
            if (++count % BatchRows == 0) progress.Report(new ImportProgress(true, count));
        }
        if (problems.Count > 0) throw new ImportDataException(problems);
        if (count == 0) throw new InvalidOperationException("The file has no rows to import.");
    }

    private async Task<long> WriteAsync(SqlConnection conn, SqlTransaction tx, ImportRequest request, List<(int Index, Target Target)> columns,
        IProgress<ImportProgress> progress, CancellationToken ct)
    {
        var rows = new List<object?[]>();
        long count = 0;
        foreach (var row in request.Source.ReadRows())
        {
            rows.Add([.. columns.Select(c => Convert(c.Target, c.Index < row.Values.Length ? row.Values[c.Index] : null, request.Dates))]);
            count++;
            if (rows.Count < BatchRows) continue;
            await SendAsync();
            progress.Report(new ImportProgress(false, count));
        }
        await SendAsync();
        return count;

        async Task SendAsync()
        {
            // A required column only takes its default when it is left out completely, so rows with different blanks go separately.
            foreach (var group in rows.GroupBy(r => string.Join(',', Enumerable.Range(0, r.Length).Where(i => r[i] == null && columns[i].Target is { Nullable: false, HasDefault: true }))))
            {
                var skipped = group.Key.Split(',');
                // Bulk copy skips checks and triggers unless asked, which would let in rows the table's own rules forbid.
                using var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.CheckConstraints | SqlBulkCopyOptions.FireTriggers, tx)
                {
                    DestinationTableName = _d.QualifiedName(request.Table), BulkCopyTimeout = 0,
                };
                using var batch = new DataTable();
                for (var i = 0; i < columns.Count; i++)
                {
                    batch.Columns.Add($"c{i}", typeof(object));
                    if (!skipped.Contains($"{i}")) bulk.ColumnMappings.Add(i, columns[i].Target.Name);
                }
                if (bulk.ColumnMappings.Count == 0) throw new InvalidOperationException("Some rows have no values at all for the chosen columns. Choose more columns or remove those rows.");
                foreach (var values in group) batch.Rows.Add(values.Select(v => v ?? DBNull.Value).ToArray());
                await bulk.WriteToServerAsync(batch, ct);
            }
            rows.Clear();
        }
    }

    [GeneratedRegex(@"^[+-]?\d{1,3}(,\d{3})+(\.\d*)?$")]
    private static partial Regex Thousands();

    private object? Convert(Target t, string? text, DateOrder dates)
    {
        if (string.IsNullOrEmpty(text) || (!t.IsText && string.IsNullOrWhiteSpace(text)))
        {
            if (t.IsText && text != null) return ""; // quoted in the file, so it was meant
            if (t.Nullable || t.HasDefault) return null;
            return t.IsText && t.Type != "xml" ? "" : throw new FormatException("this can't be blank.");
        }
        if (t.IsText)
        {
            var length = text.Length;
            if (t.Encoding != null)
            {
                // Anything else would be stored as question marks.
                try { length = t.Encoding.GetByteCount(text); }
                catch (EncoderFallbackException) { throw new FormatException($"\"{Shorten(text)}\" has letters a {t.Type} column can't hold. Change the column to nvarchar first."); }
            }
            if (t.Size > 0 && length > t.Size) throw new FormatException($"\"{Shorten(text)}\" is too long. It needs {length:N0} characters and there is room for {t.Size:N0}.");
            return text;
        }
        if (t.IsDate)
        {
            if (!ImportDates.TryParse(text, dates, out var date))
            {
                var unclear = dates == DateOrder.YearFirst && (ImportDates.TryParse(text, DateOrder.DayFirst, out _) || ImportDates.TryParse(text, DateOrder.MonthFirst, out _));
                throw new FormatException(unclear ? $"\"{text}\" could be read two ways. Choose how dates are written." : $"\"{Shorten(text)}\" isn't a date this can read.");
            }
            if (t.Type == "date" && date.TimeOfDay != TimeSpan.Zero) throw new FormatException($"\"{text}\" has a time, and this column only holds dates.");
            if ((t.Type == "datetime" && date.Year < 1753) || (t.Type == "smalldatetime" && date is { Year: < 1900 } or { Year: > 2078 }))
                throw new FormatException($"\"{text}\" is outside the dates a {t.Type} column can hold.");
            return date;
        }
        // 12,50 would otherwise be read as 1250.
        if (text.Contains(',') && t.Type is "int" or "bigint" or "smallint" or "tinyint" or "decimal" or "numeric" or "money" or "smallmoney" && !Thousands().IsMatch(text.Trim()))
            throw new FormatException($"\"{Shorten(text)}\" isn't a number this can read. Use a point for decimals, as in 12.50.");
        var value = server.DataEditor.Parse(t.Edit, text);
        switch (value)
        {
            case byte[] bytes when t.Size > 0 && bytes.Length > t.Size:
                throw new FormatException($"this is too long. It has {bytes.Length:N0} bytes and there is room for {t.Size:N0}.");
            case decimal number when t.Type is "decimal" or "numeric":
                // Round as an INSERT would, then see whether the whole part still fits.
                number = Math.Round(number, Math.Min(t.Scale, 28), MidpointRounding.AwayFromZero);
                if (t.Precision - t.Scale < 29 && Math.Abs(number) >= (decimal)Math.Pow(10, Math.Min(28, t.Precision - t.Scale)))
                    throw new FormatException($"{text} is too large for {t.Type}({t.Precision},{t.Scale}).");
                return number;
            case SqlDecimal big when t.Type is "decimal" or "numeric":
                return SqlDecimal.ConvertToPrecScale(big, t.Precision, t.Scale);
            case decimal number when t.Type == "smallmoney" && Math.Abs(number) > 214_748.3647m || value is decimal large && t.Type == "money" && Math.Abs(large) > 922_337_203_685_477m:
                throw new FormatException($"{text} is too large for {t.Type}.");
            default:
                return value;
        }
    }

    private static string Shorten(string text) => ValueFormatter.FormatForGrid(text, "nvarchar", 40);
}
