using System.Data;
using System.Globalization;
using DBManager.Core;
using Microsoft.Data.SqlClient;

namespace DBManager.SqlServer;

internal sealed class SqlServerSearch(SqlServerServer server) : ISearchService
{
    // Older collations give Sinhala and some other scripts no weight, so a search with them would match everything or nothing.
    private const string Collation = "COLLATE Latin1_General_100_CI_AS";
    private readonly ISqlDialect _d = server.Provider.Dialect;

    private static (NodeKind Kind, string Type) Describe(string type) => type switch
    {
        "U" => (NodeKind.Table, "table"), "V" => (NodeKind.View, "view"), "P" or "PC" => (NodeKind.Procedure, "procedure"),
        "TR" => (NodeKind.Trigger, "trigger"), _ => (NodeKind.Function, "function"),
    };

    public async Task<IReadOnlyList<SearchHit>> FindInCodeAsync(string database, string text, CancellationToken ct)
    {
        await using var conn = await server.OpenAsync(database, ct);
        SearchHit Hit(SqlDataReader r, SearchPlace place, string detail)
        {
            var (kind, type) = Describe(r.GetString(0));
            return new SearchHit(place, new DbObjectRef(database, r.GetString(1), r.GetString(2), kind), type, detail);
        }

        var hits = await SqlServerServer.QueryAsync(conn, $"""
            SELECT RTRIM(type), SCHEMA_NAME(schema_id), name FROM sys.objects
            WHERE type IN ('U','V','P','PC','FN','IF','TF','FS','FT','TR') AND is_ms_shipped = 0 AND CHARINDEX(@t, name {Collation}) > 0 ORDER BY 2, 3
            """, r => Hit(r, SearchPlace.Name, ""), ct, ("@t", text));
        hits.AddRange(await SqlServerServer.QueryAsync(conn, $"""
            SELECT RTRIM(o.type), SCHEMA_NAME(o.schema_id), o.name, c.name, {SqlServerExplorer.TypeSql}
            FROM sys.columns c JOIN sys.objects o ON o.object_id = c.object_id JOIN sys.types t ON t.user_type_id = c.user_type_id
            WHERE o.type IN ('U','V') AND o.is_ms_shipped = 0 AND CHARINDEX(@t, c.name {Collation}) > 0 ORDER BY 2, 3, c.column_id
            """, r => Hit(r, SearchPlace.Column, $"{r.GetString(3)} ({r.GetString(4)})"), ct, ("@t", text)));
        hits.AddRange(await SqlServerServer.QueryAsync(conn, $"""
            SELECT RTRIM(o.type), SCHEMA_NAME(o.schema_id), o.name, m.definition
            FROM sys.sql_modules m JOIN sys.objects o ON o.object_id = m.object_id
            WHERE o.type IN ('V','P','FN','IF','TF','TR') AND o.is_ms_shipped = 0 AND CHARINDEX(@t, m.definition {Collation}) > 0 ORDER BY 2, 3
            """, r => Hit(r, SearchPlace.Code, MatchingLine(r.GetString(3), text)), ct, ("@t", text)));
        return hits;
    }

    private static string MatchingLine(string code, string text)
    {
        var lines = code.ReplaceLineEndings("\n").Split('\n');
        var matches = Enumerable.Range(0, lines.Length)
            .Where(i => CultureInfo.InvariantCulture.CompareInfo.IndexOf(lines[i], text, CompareOptions.IgnoreCase) >= 0).ToList();
        if (matches.Count == 0) return "";
        var line = lines[matches[0]].Trim();
        if (line.Length > 200) line = line[..200] + "…";
        return $"Line {matches[0] + 1}: {line}{(matches.Count > 1 ? $"  (and {matches.Count - 1} more)" : "")}";
    }

    private sealed record Column(string Schema, string Table, long Rows, string Name, string Type, int MaxLength);

    /// <summary>How to compare one column. Value is a parameter while searching, and a literal in the script that shows the rows.</summary>
    private sealed record Test(Column Column, bool IsText, Func<string, string> Condition, string Parameter, string Literal);

    public async Task<IReadOnlyList<string>> FindValuesAsync(string database, string text, IProgress<ValueSearchProgress> progress, CancellationToken ct)
    {
        await using var conn = await server.OpenAsync(database, ct);
        var columns = await SqlServerServer.QueryAsync(conn, """
            SELECT SCHEMA_NAME(t.schema_id), t.name, ISNULL((SELECT SUM(rows) FROM sys.partitions WHERE object_id = t.object_id AND index_id IN (0, 1)), 0),
                   c.name, TYPE_NAME(c.system_type_id), CAST(c.max_length AS int)
            FROM sys.tables t JOIN sys.columns c ON c.object_id = t.object_id
            WHERE t.is_ms_shipped = 0 AND c.system_type_id <> 240 ORDER BY 3, 1, 2, c.column_id
            """, r => new Column(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.GetString(4), r.GetInt32(5)), ct);

        var isNumber = decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number);
        var isDate = DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day < DateTime.MaxValue.Date;
        var isGuid = Guid.TryParse(text, out var guid);
        var tables = columns.GroupBy(c => (c.Schema, c.Table))
            .Select(g => (g.Key.Schema, g.Key.Table, Tests: g.Select(Build).OfType<Test>().ToList())).Where(t => t.Tests.Count > 0).ToList();

        // Reads without locks, so a long search never holds up the people using the database.
        await using (var setup = new SqlCommand("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED; SET LOCK_TIMEOUT 10000;", conn)) await setup.ExecuteNonQueryAsync(ct);
        var skipped = new List<string>();
        for (var i = 0; i < tables.Count; i++)
        {
            var (schema, table, tests) = tables[i];
            progress.Report(new ValueSearchProgress(i, tables.Count, $"{schema}.{table}", []));
            try
            {
                var hits = await SearchTableAsync(new DbObjectRef(database, schema, table, NodeKind.Table), tests);
                if (hits.Count > 0) progress.Report(new ValueSearchProgress(i + 1, tables.Count, $"{schema}.{table}", hits));
            }
            catch (SqlException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            catch (SqlException ex) when (conn.State == ConnectionState.Open)
            {
                // One table without permission or with an encrypted column shouldn't end the whole search.
                skipped.Add($"{schema}.{table}: {ex.Message}");
            }
        }
        return skipped;

        Test? Build(Column c)
        {
            var name = _d.Quote(c.Name);
            switch (c.Type)
            {
                case "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext":
                    return new Test(c, true, v => $"CHARINDEX({v}, {AsText(c)}) > 0", "@t", TsqlDialect.StringLiteral(text));
                case "int" or "bigint" or "smallint" or "tinyint" or "decimal" or "numeric" or "money" or "smallmoney" when isNumber:
                    return new Test(c, false, v => $"{name} = {v}", "@n", number.ToString(CultureInfo.InvariantCulture));
                case "float" when isNumber:
                    return new Test(c, false, v => $"{name} = {v}", "@f", ((double)number).ToString("E16", CultureInfo.InvariantCulture));
                case "real" when isNumber:
                    return new Test(c, false, v => $"{name} = CAST({v} AS real)", "@f", ((double)number).ToString("E16", CultureInfo.InvariantCulture));
                case "uniqueidentifier" when isGuid:
                    return new Test(c, false, v => $"{name} = {v}", "@g", $"'{guid}'");
                case "date" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" when isDate:
                    return new Test(c, false, v => $"CAST({name} AS date) = {v}", "@d", $"'{day:yyyyMMdd}'");
                default:
                    return null;
            }
        }

        string AsText(Column c) => $"CAST({_d.Quote(c.Name)} AS nvarchar({(c.MaxLength is > 0 and <= 4000 && c.Type is not ("text" or "ntext") ? "4000" : "max")})) {Collation}";

        async Task<List<SearchHit>> SearchTableAsync(DbObjectRef table, List<Test> tests)
        {
            // One pass over the table counts the matches in every column.
            var select = tests.Select(t =>
            {
                var condition = t.Condition(t.Parameter);
                var example = t.IsText
                    ? $"MAX(CASE WHEN {condition} THEN CAST(SUBSTRING({AsText(t.Column)}, IIF(CHARINDEX(@t, {AsText(t.Column)}) > 40, CHARINDEX(@t, {AsText(t.Column)}) - 40, 1), 200) AS nvarchar(200)) END)"
                    : "CAST(NULL AS nvarchar(200))";
                return $"COUNT_BIG(CASE WHEN {condition} THEN 1 END), {example}";
            });
            await using var cmd = new SqlCommand($"SELECT {string.Join(",\r\n", select)}\r\nFROM {_d.QualifiedName(table)}", conn) { CommandTimeout = 0 };
            cmd.Parameters.Add("@t", SqlDbType.NVarChar, 4000).Value = text;
            if (isNumber)
            {
                cmd.Parameters.AddWithValue("@n", number);
                cmd.Parameters.AddWithValue("@f", (double)number);
            }
            if (isGuid) cmd.Parameters.AddWithValue("@g", guid);
            if (isDate) cmd.Parameters.Add("@d", SqlDbType.Date).Value = day;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            var hits = new List<SearchHit>();
            for (var i = 0; i < tests.Count; i++)
            {
                var count = reader.GetInt64(i * 2);
                if (count == 0) continue;
                var test = tests[i];
                var example = reader.IsDBNull(i * 2 + 1) ? text : ValueFormatter.FormatForGrid(reader.GetString(i * 2 + 1), "nvarchar");
                hits.Add(new SearchHit(SearchPlace.Value, table, "table", $"{test.Column.Name}: {example}  ({count:N0} row{(count == 1 ? "" : "s")})")
                {
                    Sql = $"{_d.SelectTop(table, 1000).TrimEnd(';')}\r\nWHERE {test.Condition(test.Literal)};",
                });
            }
            return hits;
        }
    }
}
