namespace DBManager.Core;

public sealed record Suggestion(string Text, string Insert, string Detail, NodeKind? Kind);

/// <summary>Suggests keywords, tables and columns. Deliberately simple: it reads the nearby text, not a full parse.</summary>
public static class CompletionEngine
{
    private static readonly HashSet<string> TableIntroducers = new(StringComparer.OrdinalIgnoreCase)
        { "FROM", "JOIN", "INTO", "UPDATE", "TABLE", "APPLY" };

    /// <param name="wordStart">Offset where the word being typed starts. Suggestions replace text from here.</param>
    public static List<Suggestion> Suggest(string sql, int offset, IReadOnlyList<SchemaObject> schema, ISqlDialect dialect, out int wordStart)
    {
        wordStart = offset;
        while (wordStart > 0 && (char.IsLetterOrDigit(sql[wordStart - 1]) || sql[wordStart - 1] is '_' or '@' or '#')) wordStart--;

        var all = SqlLexer.Tokenize(sql, includeComments: true);
        foreach (var t in all)
        {
            // No suggestions inside strings and comments.
            if (t.Kind is SqlTokenKind.Comment or SqlTokenKind.String && t.Start < offset && offset < t.End) return [];
            if (t.Kind == SqlTokenKind.Comment && t.End == offset && sql[t.Start] == '-') return [];
        }

        var start = wordStart;
        var tokens = all.Where(t => t.Kind != SqlTokenKind.Comment).ToList();
        var before = tokens.FindLastIndex(t => t.End <= start);
        var result = new List<Suggestion>();

        if (before >= 0 && tokens[before].IsSymbol(sql, '.'))
        {
            if (before == 0) return [];
            var qualifier = tokens[before - 1].Name(sql);
            var target = ResolveTable(sql, tokens, offset, qualifier, schema);
            if (target != null)
            {
                foreach (var c in target.Columns) result.Add(Column(c, dialect, target.Name));
                return result;
            }
            foreach (var o in schema.Where(o => Same(o.Schema, qualifier)))
                result.Add(new Suggestion(o.Name, dialect.QuoteIfNeeded(o.Name), o.Kind.ToString(), o.Kind));
            return result;
        }

        var wantsTable = before >= 0 && tokens[before].Kind == SqlTokenKind.Word
                                     && TableIntroducers.Contains(tokens[before].Name(sql));
        if (!wantsTable)
        {
            foreach (var table in ReferencedTables(sql, tokens, offset, schema).Select(r => r.Table).Distinct())
                foreach (var c in table.Columns) result.Add(Column(c, dialect, table.Name));
        }
        foreach (var o in schema)
            result.Add(new Suggestion(o.Name, $"{dialect.QuoteIfNeeded(o.Schema)}.{dialect.QuoteIfNeeded(o.Name)}", $"{o.Kind} in {o.Schema}", o.Kind));
        if (!wantsTable)
            result.AddRange(dialect.Keywords.Select(k => new Suggestion(k, k, "Keyword", null)));
        return result;
    }

    private static Suggestion Column(SchemaColumn c, ISqlDialect dialect, string table) =>
        new(c.Name, dialect.QuoteIfNeeded(c.Name), $"{c.DataType}, {table}", NodeKind.Column);

    private static SchemaObject? ResolveTable(string sql, List<SqlToken> tokens, int offset, string qualifier, IReadOnlyList<SchemaObject> schema)
    {
        foreach (var (alias, table) in ReferencedTables(sql, tokens, offset, schema))
            if (Same(alias, qualifier) || Same(table.Name, qualifier)) return table;
        return null;
    }

    /// <summary>Tables named after FROM, JOIN and similar in the statement around the cursor.</summary>
    private static IEnumerable<(string Alias, SchemaObject Table)> ReferencedTables(string sql, List<SqlToken> tokens, int offset, IReadOnlyList<SchemaObject> schema)
    {
        // Statements are separated by semicolons and GO; without either, the whole script is considered.
        int from = 0, to = tokens.Count;
        for (var i = 0; i < tokens.Count; i++)
        {
            if (!tokens[i].IsSymbol(sql, ';') && !tokens[i].Is(sql, "GO")) continue;
            if (tokens[i].Start < offset) from = i + 1;
            else { to = i; break; }
        }

        for (var i = from; i < to; i++)
        {
            var isStart = tokens[i].Kind == SqlTokenKind.Word && TableIntroducers.Contains(tokens[i].Name(sql));
            if (!isStart) continue;
            do
            {
                i++;
                var parts = new List<string>();
                while (i < to && IsName(tokens[i]))
                {
                    parts.Add(tokens[i].Name(sql));
                    i++;
                    if (i < to && tokens[i].IsSymbol(sql, '.')) i++;
                    else break;
                }
                if (parts.Count == 0) break;
                var name = parts[^1];
                var schemaName = parts.Count > 1 ? parts[^2] : null;
                var match = schema.FirstOrDefault(o => Same(o.Name, name) && (schemaName == null || Same(o.Schema, schemaName)));

                if (i < to && tokens[i].Is(sql, "AS")) i++;
                var alias = name;
                if (i < to && IsName(tokens[i]) && !IsClause(tokens[i].Name(sql), tokens[i].Kind)) alias = tokens[i++].Name(sql);
                if (match != null) yield return (alias, match);
            }
            while (i < to && tokens[i].IsSymbol(sql, ','));
            i--;
        }
    }

    private static bool IsName(SqlToken t) => t.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName;

    private static bool IsClause(string word, SqlTokenKind kind) => kind == SqlTokenKind.Word && word.ToUpperInvariant() is
        "WHERE" or "ON" or "JOIN" or "INNER" or "LEFT" or "RIGHT" or "FULL" or "CROSS" or "OUTER" or "GROUP" or "ORDER" or "HAVING"
        or "SET" or "VALUES" or "SELECT" or "UNION" or "WITH" or "OPTION" or "FROM" or "EXCEPT" or "INTERSECT" or "OUTPUT"
        or "DEFAULT" or "WHEN" or "USING" or "FOR" or "PIVOT" or "UNPIVOT" or "INSERT" or "UPDATE" or "DELETE" or "EXEC";

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
}
