using DBManager.Core;

namespace DBManager.SqlServer;

/// <summary>
/// Finds where each statement in a batch starts and ends. T-SQL doesn't need semicolons, so this goes by the words that can start a
/// statement and the few places where the same words carry on the one before. IF, WHILE and BEGIN...END count as one statement,
/// so a condition is never separated from what it guards.
/// </summary>
internal sealed class TsqlStatements
{
    private const int MaxNesting = 200;

    private static readonly HashSet<string> Starters = new((
        "SELECT INSERT UPDATE DELETE MERGE DECLARE SET EXEC EXECUTE PRINT IF WHILE BEGIN COMMIT ROLLBACK SAVE CREATE DROP ALTER TRUNCATE RETURN USE " +
        "RAISERROR THROW GRANT DENY REVOKE BACKUP RESTORE DBCC WAITFOR OPEN CLOSE FETCH DEALLOCATE KILL GOTO BREAK CONTINUE RECONFIGURE CHECKPOINT " +
        "REVERT BULK SHUTDOWN").Split(' '), StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ObjectTypes = new((
        "TABLE VIEW PROC PROCEDURE FUNCTION INDEX DATABASE TRIGGER SCHEMA USER LOGIN ROLE TYPE SEQUENCE SYNONYM STATISTICS").Split(' '), StringComparer.OrdinalIgnoreCase);

    private readonly string _sql;
    private readonly List<SqlToken> _tokens;

    private TsqlStatements(string sql)
    {
        _sql = sql;
        _tokens = SqlLexer.Tokenize(sql);
    }

    /// <summary>Positions in the batch. A semicolon on a later line isn't included, since ";WITH" belongs to what follows.</summary>
    public static List<(int Start, int End)> Find(string batch)
    {
        var parser = new TsqlStatements(batch);
        var found = new List<(int, int)>();
        var i = 0;
        while (i < parser._tokens.Count)
        {
            if (parser.IsSymbol(i, ';')) { i++; continue; }
            var end = Math.Max(i + 1, parser.Statement(i, 0));
            var last = parser._tokens[end - 1];
            var stop = last.End;
            if (parser.IsSymbol(end, ';') && !batch.AsSpan(stop, parser._tokens[end].Start - stop).Contains('\n')) stop = parser._tokens[end].End;
            found.Add((parser._tokens[i].Start, stop));
            i = end;
        }
        return found;
    }

    private string Word(int i) => i >= 0 && i < _tokens.Count && _tokens[i].Kind == SqlTokenKind.Word ? _tokens[i].Name(_sql).ToUpperInvariant() : "";
    private bool IsSymbol(int i, char c) => i >= 0 && i < _tokens.Count && _tokens[i].IsSymbol(_sql, c);

    /// <summary>Returns the index just after the statement that starts at i. Running out of nesting takes everything that is left.</summary>
    private int Statement(int i, int nesting)
    {
        if (nesting > MaxNesting) return _tokens.Count;
        switch (Word(i))
        {
            case "CREATE" or "ALTER" when DefinesModule(i):
                return _tokens.Count; // the rest of the batch is its body
            case "BEGIN" when Word(i + 1) is not ("TRAN" or "TRANSACTION" or "DISTRIBUTED" or "DIALOG" or "CONVERSATION"):
                return Block(i, nesting);
            case "IF" or "WHILE":
                var isIf = Word(i) == "IF";
                var body = ConditionEnd(i + 1);
                if (body >= _tokens.Count || IsSymbol(body, ';')) return body;
                var end = Statement(body, nesting + 1);
                var next = IsSymbol(end, ';') ? end + 1 : end;
                return isIf && Word(next) == "ELSE" && next + 1 < _tokens.Count ? Statement(next + 1, nesting + 1) : end;
            default:
                return Simple(i);
        }
    }

    private bool DefinesModule(int i)
    {
        if (Word(i + 1) == "OR") i += 2;
        return Word(i + 1) is "PROC" or "PROCEDURE" or "FUNCTION" or "TRIGGER" or "VIEW" or "SCHEMA";
    }

    private int Block(int i, int nesting)
    {
        var isTry = Word(i + 1) == "TRY";
        i += Word(i + 1) is "TRY" or "CATCH" ? 2 : 1;
        while (i < _tokens.Count && Word(i) != "END")
            i = IsSymbol(i, ';') ? i + 1 : Math.Max(i + 1, Statement(i, nesting + 1));
        if (i >= _tokens.Count) return _tokens.Count;
        i += Word(i + 1) is "TRY" or "CATCH" ? 2 : 1;
        // BEGIN CATCH can't stand on its own.
        var next = IsSymbol(i, ';') ? i + 1 : i;
        return isTry && Word(next) == "BEGIN" && Word(next + 1) == "CATCH" ? Block(next, nesting) : i;
    }

    private int ConditionEnd(int i)
    {
        var depth = 0;
        for (; i < _tokens.Count; i++)
        {
            if (IsSymbol(i, '(')) depth++;
            else if (IsSymbol(i, ')')) depth--;
            else if (depth <= 0 && (IsSymbol(i, ';') || (!IsSymbol(i - 1, '.') && (Starters.Contains(Word(i)) || Word(i) == "WITH")))) break;
        }
        return i;
    }

    private int Simple(int start)
    {
        var verb = Word(start);
        int depth = 0, cases = 0;
        bool hasSource = false, hasSet = false, hasGrantee = false;
        for (var i = start + 1; i < _tokens.Count; i++)
        {
            if (IsSymbol(i, '(')) { depth++; continue; }
            if (IsSymbol(i, ')')) { depth--; continue; }
            if (depth > 0) continue;
            if (IsSymbol(i, ';')) return i;
            var word = Word(i);
            if (word.Length == 0 || IsSymbol(i - 1, '.')) continue;
            if (word == "CASE") { cases++; continue; }
            if (cases > 0)
            {
                if (word == "END") cases--;
                continue;
            }
            if (word is "END" or "ELSE") return i;
            if (word is "TO" or "FROM") hasGrantee = true;
            if (word is "VALUES" or "DEFAULT") hasSource = true;
            if (!Starters.Contains(word)) continue;

            // WITH x AS (...) is only the start of the statement that follows it.
            if (verb == "WITH" && word is "SELECT" or "INSERT" or "UPDATE" or "DELETE" or "MERGE")
            {
                verb = word;
                continue;
            }
            if (!Continues(i, word)) return i;
            if (word is "SELECT" or "EXEC" or "EXECUTE") hasSource = true;
            if (word == "SET") hasSet = true;
        }
        return _tokens.Count;

        bool Continues(int i, string word)
        {
            var previous = Word(i - 1);
            var next = Word(i + 1);
            if (verb is "GRANT" or "DENY" or "REVOKE" && !hasGrantee) return true;
            if (previous == "WITH") return true; // WITH GRANT OPTION, WITH ROLLBACK IMMEDIATE, WITH EXECUTE AS
            if (verb == "MERGE") return true; // must end with a semicolon
            if (verb is "CREATE" or "ALTER" && previous is "ON" or "AFTER" or "BEFORE" && word is "UPDATE" or "DELETE" or "INSERT") return true;
            return word switch
            {
                "SELECT" => previous is "UNION" or "EXCEPT" or "INTERSECT" or "FOR" || (previous == "ALL" && Word(i - 2) == "UNION")
                            || (verb == "INSERT" && !hasSource) || (verb == "CREATE" && previous == "AS"),
                "EXEC" or "EXECUTE" => verb == "INSERT" && !hasSource,
                "INSERT" => previous == "BULK",
                "UPDATE" => previous == "FOR",
                "MERGE" => next == "JOIN",
                "FETCH" => previous is "ROW" or "ROWS",
                "IF" => next == "EXISTS" && !IsSymbol(i + 2, '('),
                "SET" => (verb == "UPDATE" && !hasSet) || (verb == "ALTER" && !hasSet && Word(start + 1) == "DATABASE")
                         || (verb is "ALTER" or "CREATE" && (IsSymbol(i + 1, '(') || previous is "DELETE" or "UPDATE")),
                "ALTER" => verb == "ALTER" && next == "COLUMN",
                "DROP" => verb == "ALTER" && !ObjectTypes.Contains(next),
                _ => false,
            };
        }
    }
}
