using System.Data.SqlTypes;
using System.Globalization;
using System.Text.RegularExpressions;
using DBManager.Core;

namespace DBManager.SqlServer;

public sealed partial class TsqlDialect : ISqlDialect
{
    public string Quote(string identifier) => "[" + identifier.Replace("]", "]]") + "]";

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex SimpleName();

    public string QuoteIfNeeded(string identifier) =>
        SimpleName().IsMatch(identifier) && !Reserved.Contains(identifier) ? identifier : Quote(identifier);

    private static readonly HashSet<string> Reserved = Set(
        "ADD ALL ALTER AND ANY AS ASC AUTHORIZATION BACKUP BEGIN BETWEEN BREAK BROWSE BULK BY CASCADE CASE CHECK CHECKPOINT CLOSE CLUSTERED " +
        "COALESCE COLLATE COLUMN COMMIT COMPUTE CONSTRAINT CONTAINS CONTAINSTABLE CONTINUE CONVERT CREATE CROSS CURRENT CURRENT_DATE " +
        "CURRENT_TIME CURRENT_TIMESTAMP CURRENT_USER CURSOR DATABASE DBCC DEALLOCATE DECLARE DEFAULT DELETE DENY DESC DISK DISTINCT " +
        "DISTRIBUTED DOUBLE DROP DUMP ELSE END ERRLVL ESCAPE EXCEPT EXEC EXECUTE EXISTS EXIT EXTERNAL FETCH FILE FILLFACTOR FOR FOREIGN " +
        "FREETEXT FREETEXTTABLE FROM FULL FUNCTION GOTO GRANT GROUP HAVING HOLDLOCK IDENTITY IDENTITY_INSERT IDENTITYCOL IF IN INDEX INNER " +
        "INSERT INTERSECT INTO IS JOIN KEY KILL LEFT LIKE LINENO LOAD MERGE NATIONAL NOCHECK NONCLUSTERED NOT NULL NULLIF OF OFF OFFSETS ON " +
        "OPEN OPENDATASOURCE OPENQUERY OPENROWSET OPENXML OPTION OR ORDER OUTER OVER PERCENT PIVOT PLAN PRECISION PRIMARY PRINT PROC " +
        "PROCEDURE PUBLIC RAISERROR READ READTEXT RECONFIGURE REFERENCES REPLICATION RESTORE RESTRICT RETURN REVERT REVOKE RIGHT ROLLBACK " +
        "ROWCOUNT ROWGUIDCOL RULE SAVE SCHEMA SECURITYAUDIT SELECT SEMANTICKEYPHRASETABLE SEMANTICSIMILARITYDETAILSTABLE " +
        "SEMANTICSIMILARITYTABLE SESSION_USER SET SETUSER SHUTDOWN SOME STATISTICS SYSTEM_USER TABLE TABLESAMPLE TEXTSIZE THEN TO TOP TRAN " +
        "TRANSACTION TRIGGER TRUNCATE TRY_CONVERT TSEQUAL UNION UNIQUE UNPIVOT UPDATE UPDATETEXT USE USER VALUES VARYING VIEW WAITFOR WHEN " +
        "WHERE WHILE WITH WITHIN WRITETEXT GO");

    public string QualifiedName(DbObjectRef obj) =>
        obj.Schema.Length == 0 ? Quote(obj.Name) : $"{Quote(obj.Schema)}.{Quote(obj.Name)}";

    public string SelectTop(DbObjectRef obj, int rows) =>
        $"SELECT TOP ({rows}) *\r\nFROM {Quote(obj.Database)}.{QualifiedName(obj)};";

    public static string StringLiteral(string value) => "N'" + value.Replace("'", "''") + "'";

    public string Literal(object? value, string dataType) => value switch
    {
        null or DBNull => "NULL",
        string s => StringLiteral(s),
        bool b => b ? "1" : "0",
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        // The T separator keeps the meaning the same under every language and DATEFORMAT setting.
        DateTime d => dataType.ToLowerInvariant() switch
        {
            "date" => $"'{d:yyyyMMdd}'",
            "datetime" => $"'{d.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture)}'",
            "smalldatetime" => $"'{d.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)}'",
            _ => $"'{d.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture)}'",
        },
        DateTimeOffset o => $"'{o.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture)}'",
        TimeSpan t => $"'{t.ToString("c", CultureInfo.InvariantCulture)}'",
        Guid g => $"'{g}'",
        SqlDecimal m => m.ToString(),
        double or float => ValueFormatter.Format(value, dataType) is var text && text.Contains('E') ? text : text + "E0",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => StringLiteral(value.ToString() ?? ""),
    };

    // ---------- GO batches ----------

    [GeneratedRegex(@"^[ \t]*GO(?:[ \t]+(?<n>\d+))?[ \t]*;?[ \t]*(?:--.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex GoLine();

    public IReadOnlyList<ScriptBatch> Split(string script)
    {
        var batches = new List<ScriptBatch>();
        // Lines that begin inside a string, quoted name or comment can't hold a GO separator.
        var covered = new HashSet<int>();
        foreach (var t in SqlLexer.Tokenize(script, includeComments: true))
        {
            if (t.Kind is not (SqlTokenKind.String or SqlTokenKind.QuotedName or SqlTokenKind.Comment)) continue;
            var lines = t.Span(script).Count('\n');
            for (var n = 1; n <= lines; n++) covered.Add(t.Line + n);
        }

        int batchStart = 0, batchLine = 1, lineNumber = 1, position = 0;
        while (position <= script.Length)
        {
            var newline = script.IndexOf('\n', position);
            var end = newline < 0 ? script.Length : newline;
            var text = script[position..end].TrimEnd('\r');
            if (!covered.Contains(lineNumber) && GoLine().Match(text) is { Success: true } m)
            {
                var repeat = 1;
                if (m.Groups["n"].Success && !int.TryParse(m.Groups["n"].Value, out repeat))
                    throw new FormatException($"Line {lineNumber}: the GO count is too large.");
                Add(script[batchStart..position], batchLine, repeat);
                batchStart = newline < 0 ? script.Length : newline + 1;
                batchLine = lineNumber + 1;
            }
            if (newline < 0) break;
            position = newline + 1;
            lineNumber++;
        }
        Add(script[batchStart..], batchLine, 1);
        return batches;

        void Add(string text, int line, int repeat)
        {
            if (repeat > 0 && SqlLexer.Tokenize(text).Count > 0) batches.Add(new ScriptBatch(text, line, repeat));
        }
    }

    public TextRange? StatementAt(string script, int position)
    {
        var first = position == 0 ? 0 : script.LastIndexOf('\n', position - 1) + 1;
        var last = script.IndexOf('\n', position) is var end and >= 0 ? end : script.Length;

        TextRange? nearest = null;
        int line = 1, offset = 0;
        foreach (var batch in Split(script))
        {
            for (; line < batch.StartLine; line++) offset = script.IndexOf('\n', offset) + 1;
            foreach (var (start, stop) in TsqlStatements.Find(batch.Text))
            {
                if (offset + start > last || offset + stop < first) continue;
                // Several can share a line. Take the one the cursor is in or just after, otherwise the first.
                if (nearest == null || offset + start <= position) nearest = new TextRange(offset + start, stop - start);
            }
        }
        return nearest;
    }

    // ---------- Risk analysis ----------

    private static readonly HashSet<string> ReadStarters = Set("SELECT WITH USE SET DECLARE PRINT IF BEGIN WHILE WAITFOR COMMIT ROLLBACK RETURN");

    private static readonly HashSet<string> WriteWords = Set(
        "INSERT UPDATE DELETE MERGE TRUNCATE DROP ALTER CREATE EXEC EXECUTE INTO GRANT REVOKE DENY BACKUP RESTORE KILL SHUTDOWN " +
        "DBCC RECONFIGURE BULK ENABLE DISABLE WRITETEXT UPDATETEXT OPENROWSET OPENQUERY OPENDATASOURCE CHECKPOINT REVERT SEND RECEIVE " +
        "SETUSER LOAD DUMP");

    private static readonly HashSet<string> StatementStarters = Set(
        "SELECT INSERT UPDATE DELETE MERGE DECLARE EXEC EXECUTE PRINT IF ELSE BEGIN END WHILE COMMIT ROLLBACK CREATE DROP ALTER TRUNCATE RETURN USE RAISERROR THROW");

    public ScriptRisk Analyze(string script)
    {
        var readOnly = true;
        var unfiltered = new List<string>();
        foreach (var batch in Split(script))
        {
            var sql = batch.Text;
            var tokens = SqlLexer.Tokenize(sql);
            var first = tokens[0];
            // A batch may also start with a bare procedure name, such as sp_rename, which can change anything.
            if (!(first.Kind == SqlTokenKind.Word && ReadStarters.Contains(first.Name(sql))) && !first.IsSymbol(sql, '(') && !first.IsSymbol(sql, ';'))
                readOnly = false;
            if (tokens.Any(t => t.Kind == SqlTokenKind.Word && WriteWords.Contains(t.Name(sql)))) readOnly = false;

            if (!DefinesModule(sql, tokens)) FindUnfiltered(sql, tokens, batch.StartLine, unfiltered);
        }
        return new ScriptRisk(readOnly, unfiltered);
    }

    private static bool DefinesModule(string sql, List<SqlToken> tokens)
    {
        if (!tokens[0].Is(sql, "CREATE") && !tokens[0].Is(sql, "ALTER")) return false;
        return tokens.Skip(1).Take(3).Any(t => t.Kind == SqlTokenKind.Word &&
            t.Name(sql).ToUpperInvariant() is "PROC" or "PROCEDURE" or "FUNCTION" or "TRIGGER" or "VIEW");
    }

    private static void FindUnfiltered(string sql, List<SqlToken> tokens, int startLine, List<string> found)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            var isUpdate = tokens[i].Is(sql, "UPDATE");
            if (!isUpdate && !tokens[i].Is(sql, "DELETE")) continue;
            if (i > 0)
            {
                // ON DELETE CASCADE, AFTER INSERT, UPDATE, FOR UPDATE, WHEN MATCHED THEN DELETE, GRANT UPDATE and so on.
                var previous = tokens[i - 1];
                if (previous.IsSymbol(sql, ',') || previous.IsSymbol(sql, '.')) continue;
                if (previous.Kind == SqlTokenKind.Word && previous.Name(sql).ToUpperInvariant() is
                    "ON" or "AFTER" or "OF" or "FOR" or "THEN" or "GRANT" or "DENY" or "REVOKE") continue;
            }
            if (i + 1 < tokens.Count && (tokens[i + 1].IsSymbol(sql, '(') || tokens[i + 1].Is(sql, "STATISTICS")) && isUpdate
                && !(i + 2 < tokens.Count && tokens[i + 2].Is(sql, "TOP"))) continue;

            int depth = 0, cases = 0;
            var hasWhere = false;
            for (var j = i + 1; j < tokens.Count; j++)
            {
                var t = tokens[j];
                if (t.IsSymbol(sql, '(')) depth++;
                else if (t.IsSymbol(sql, ')')) { if (--depth < 0) break; }
                else if (depth == 0)
                {
                    if (t.IsSymbol(sql, ';')) break;
                    if (t.Kind != SqlTokenKind.Word) continue;
                    if (t.Is(sql, "CASE")) { cases++; continue; }
                    if (cases > 0)
                    {
                        if (t.Is(sql, "END")) cases--;
                        continue;
                    }
                    if (t.Is(sql, "WHERE")) { hasWhere = true; break; }
                    if (StatementStarters.Contains(t.Name(sql))) break;
                }
            }
            if (hasWhere) continue;
            var lineEnd = sql.IndexOf('\n', tokens[i].Start);
            var text = (lineEnd < 0 ? sql[tokens[i].Start..] : sql[tokens[i].Start..lineEnd]).Trim();
            if (text.Length > 100) text = text[..100] + "…";
            found.Add($"Line {startLine + tokens[i].Line - 1}: {text}");
        }
    }

    private static HashSet<string> Set(string words) => new(words.Split(' '), StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> Keywords { get; } =
    [
        .. ("ADD ALL ALTER AND APPLY AS ASC BACKUP BEGIN BETWEEN BIGINT BIT BREAK BY CASCADE CASE CAST CATCH CHAR CHECK CLUSTERED COALESCE " +
            "COLUMN COMMIT CONSTRAINT CONTINUE CONVERT COUNT CREATE CROSS CURRENT CURSOR DATABASE DATE DATEADD DATEDIFF DATETIME DATETIME2 " +
            "DECIMAL DECLARE DEFAULT DELETE DESC DISTINCT DROP ELSE END EXCEPT EXEC EXISTS FETCH FLOAT FOR FOREIGN FROM FULL FUNCTION GETDATE " +
            "GO GROUP HAVING IDENTITY IF IN INDEX INNER INSERT INT INTERSECT INTO IS ISNULL JOIN KEY LEFT LIKE MAX MERGE MIN NEXT NOCOUNT " +
            "NONCLUSTERED NOT NULL NULLIF NVARCHAR OBJECT_ID OFFSET ON OPTION OR ORDER OUTER OUTPUT OVER PARTITION PIVOT PRIMARY PRINT " +
            "PROCEDURE RAISERROR REFERENCES RETURN RIGHT ROLLBACK ROW_NUMBER ROWS SELECT SET SMALLINT SUM TABLE THEN THROW TIME TINYINT TOP " +
            "TRANSACTION TRIGGER TRUNCATE TRY UNION UNIQUE UNIQUEIDENTIFIER UPDATE USE VALUES VARBINARY VARCHAR VIEW WAITFOR WHEN WHERE WHILE WITH XML")
            .Split(' ')
    ];
}
