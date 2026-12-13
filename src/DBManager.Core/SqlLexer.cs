namespace DBManager.Core;

public enum SqlTokenKind { Word, QuotedName, String, Number, Comment, Symbol }

/// <param name="Line">1-based line where the token starts.</param>
public readonly record struct SqlToken(SqlTokenKind Kind, int Start, int Length, int Line)
{
    public int End => Start + Length;
    public ReadOnlySpan<char> Span(string source) => source.AsSpan(Start, Length);
    public bool Is(string source, string word) => Kind == SqlTokenKind.Word && Span(source).Equals(word, StringComparison.OrdinalIgnoreCase);
    public bool IsSymbol(string source, char c) => Kind == SqlTokenKind.Symbol && source[Start] == c;

    /// <summary>The identifier without its quotes.</summary>
    public string Name(string source)
    {
        var text = Span(source);
        if (Kind != SqlTokenKind.QuotedName) return text.ToString();
        var close = text[0] == '[' ? "]" : text[0].ToString();
        var inner = text[1..];
        if (inner.EndsWith(close)) inner = inner[..^1];
        return inner.ToString().Replace(close + close, close);
    }
}

/// <summary>
/// Splits SQL into tokens, so that keywords inside strings and comments are never mistaken for code.
/// Unfinished strings and comments run to the end of the text.
/// </summary>
public static class SqlLexer
{
    public static List<SqlToken> Tokenize(string sql, bool includeComments = false)
    {
        var tokens = new List<SqlToken>();
        int i = 0, line = 1;
        while (i < sql.Length)
        {
            var c = sql[i];
            var start = i;
            var startLine = line;
            if (c == '\n') { line++; i++; continue; }
            if (char.IsWhiteSpace(c)) { i++; continue; }

            SqlTokenKind kind;
            if (c == '-' && Peek(i + 1) == '-')
            {
                while (i < sql.Length && sql[i] != '\n') i++;
                kind = SqlTokenKind.Comment;
            }
            else if (c == '/' && Peek(i + 1) == '*')
            {
                var depth = 1;
                i += 2;
                while (i < sql.Length && depth > 0)
                {
                    if (sql[i] == '/' && Peek(i + 1) == '*') { depth++; i += 2; }
                    else if (sql[i] == '*' && Peek(i + 1) == '/') { depth--; i += 2; }
                    else { if (sql[i] == '\n') line++; i++; }
                }
                kind = SqlTokenKind.Comment;
            }
            else if (c is '\'' or '"' or '[')
            {
                var close = c == '[' ? ']' : c;
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == close)
                    {
                        if (Peek(i + 1) != close) { i++; break; }
                        i++;
                    }
                    else if (sql[i] == '\n') line++;
                    i++;
                }
                kind = c == '\'' ? SqlTokenKind.String : SqlTokenKind.QuotedName;
            }
            else if (char.IsLetter(c) || c is '_' or '@' or '#')
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '@' or '#' or '$')) i++;
                kind = SqlTokenKind.Word;
            }
            else if (char.IsDigit(c))
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '.')) i++;
                kind = SqlTokenKind.Number;
            }
            else
            {
                i++;
                kind = SqlTokenKind.Symbol;
            }

            if (kind != SqlTokenKind.Comment || includeComments)
                tokens.Add(new SqlToken(kind, start, i - start, startLine));
        }
        return tokens;

        char Peek(int index) => index < sql.Length ? sql[index] : '\0';
    }
}
