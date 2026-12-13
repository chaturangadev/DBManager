using System.Text;
using DBManager.Core;

namespace DBManager.SqlServer;

internal sealed class SqlServerScripter(SqlServerServer server) : IObjectScripter
{
    private readonly ISqlDialect _d = server.Provider.Dialect;

    public async Task<string> ScriptAsync(DbObjectRef obj, ScriptAction action, CancellationToken ct)
    {
        var body = action switch
        {
            ScriptAction.Create when obj.Kind == NodeKind.Table => await CreateTableAsync(obj, ct),
            ScriptAction.Create => await ModuleAsync(obj, alter: false, ct),
            ScriptAction.Alter => await ModuleAsync(obj, alter: true, ct),
            ScriptAction.Drop => DropStatement(_d, obj) + "\r\n",
            ScriptAction.Select => await SelectAsync(obj, ct),
            ScriptAction.Insert => await InsertAsync(obj, ct),
            ScriptAction.Update => await UpdateAsync(obj, ct),
            ScriptAction.Delete => $"DELETE FROM {_d.QualifiedName(obj)}\r\nWHERE <condition>;\r\n",
            ScriptAction.Execute => await ExecuteAsync(obj, ct),
            _ => throw new NotSupportedException(),
        };
        return $"USE {_d.Quote(obj.Database)}\r\nGO\r\n\r\n{body}";
    }

    internal static string DropStatement(ISqlDialect d, DbObjectRef obj) => $"DROP {obj.Kind switch
    {
        NodeKind.Table => "TABLE", NodeKind.View => "VIEW", NodeKind.Procedure => "PROCEDURE",
        NodeKind.Function => "FUNCTION", NodeKind.Trigger => "TRIGGER",
        _ => throw new NotSupportedException($"{obj.Kind} can't be dropped here."),
    }} {d.QualifiedName(obj)};";

    private async Task<string> CreateTableAsync(DbObjectRef obj, CancellationToken ct)
    {
        var model = await TableReader.LoadAsync(server, obj, ct);
        var sb = new StringBuilder();
        if (model.Unsupported.Count > 0)
        {
            sb.Append("-- NOT INCLUDED in this script:\r\n");
            foreach (var item in model.Unsupported) sb.Append($"--   {item.ReplaceLineEndings(" ")}\r\n");
            sb.Append("\r\n");
        }
        return sb.Append(TableDdl.CreateTable(model)).ToString();
    }

    private async Task<string> ModuleAsync(DbObjectRef obj, bool alter, CancellationToken ct)
    {
        var rows = await server.QueryAsync(obj.Database,
            "SELECT definition, uses_ansi_nulls, uses_quoted_identifier FROM sys.sql_modules WHERE object_id = OBJECT_ID(@n)",
            r => (Text: r.IsDBNull(0) ? null : r.GetString(0), Ansi: r.GetBoolean(1), Quoted: r.GetBoolean(2)), ct, ("@n", _d.QualifiedName(obj)));
        if (rows.Count == 0 || rows[0].Text == null)
            throw new InvalidOperationException($"The definition of {obj.Name} isn't available. It may be encrypted, written in .NET, or you may not have permission to view it.");
        var (text, ansi, quoted) = rows[0];
        return $"SET ANSI_NULLS {(ansi ? "ON" : "OFF")}\r\nGO\r\nSET QUOTED_IDENTIFIER {(quoted ? "ON" : "OFF")}\r\nGO\r\n\r\n" +
               $"{FixHeader(text!, obj, alter).TrimEnd()}\r\nGO\r\n";
    }

    /// <summary>Swaps CREATE for ALTER, and corrects the name: after a rename SQL Server still stores the old one.</summary>
    private string FixHeader(string text, DbObjectRef obj, bool alter)
    {
        var tokens = SqlLexer.Tokenize(text);
        var create = tokens.FindIndex(t => t.Is(text, "CREATE"));
        if (create < 0) return text;
        var type = create + 1;
        if (tokens[type].Is(text, "OR")) type += 2;

        var nameFirst = type + 1;
        var nameLast = nameFirst;
        while (nameLast + 2 < tokens.Count && tokens[nameLast + 1].IsSymbol(text, '.')) nameLast += 2;
        if (nameLast < tokens.Count && !tokens[nameLast].Name(text).Equals(obj.Name, StringComparison.OrdinalIgnoreCase))
            text = text[..tokens[nameFirst].Start] + _d.QualifiedName(obj) + text[tokens[nameLast].End..];
        if (alter)
            text = text[..tokens[create].Start] + "ALTER" + text[tokens[type - 1].End..];
        return text;
    }

    private sealed record Column(string Name, string Type, bool Writable);

    private async Task<List<Column>> ColumnsAsync(DbObjectRef obj, CancellationToken ct) => await server.QueryAsync(obj.Database, $"""
        SELECT c.name, {SqlServerExplorer.TypeSql}, CAST(IIF(c.is_identity = 1 OR c.is_computed = 1 OR t.name = 'timestamp', 0, 1) AS bit)
        FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
        WHERE c.object_id = OBJECT_ID(@n) ORDER BY c.column_id
        """, r => new Column(r.GetString(0), r.GetString(1), r.GetBoolean(2)), ct, ("@n", _d.QualifiedName(obj)));

    private async Task<string> SelectAsync(DbObjectRef obj, CancellationToken ct)
    {
        var columns = await ColumnsAsync(obj, ct);
        var arguments = "";
        if (obj.Kind == NodeKind.Function)
        {
            arguments = "(" + string.Join(", ", (await ParametersAsync(obj, ct)).Where(p => p.Name.Length > 0).Select(p => $"NULL /* {p.Name} {p.Type} */")) + ")";
            if (columns.Count == 0) return $"SELECT {_d.QualifiedName(obj)}{arguments} AS Result;\r\n";
        }
        return $"SELECT TOP (1000)\r\n    {string.Join(",\r\n    ", columns.Select(c => _d.Quote(c.Name)))}\r\nFROM {_d.QualifiedName(obj)}{arguments};\r\n";
    }

    private async Task<string> InsertAsync(DbObjectRef obj, CancellationToken ct)
    {
        var columns = (await ColumnsAsync(obj, ct)).Where(c => c.Writable).ToList();
        if (columns.Count == 0) return $"INSERT INTO {_d.QualifiedName(obj)} DEFAULT VALUES;\r\n";
        return $"INSERT INTO {_d.QualifiedName(obj)}\r\n(\r\n    {string.Join(",\r\n    ", columns.Select(c => _d.Quote(c.Name)))}\r\n)\r\nVALUES\r\n(\r\n" +
               $"    {string.Join(",\r\n    ", columns.Select(c => $"<{c.Name}, {c.Type}>"))}\r\n);\r\n";
    }

    private async Task<string> UpdateAsync(DbObjectRef obj, CancellationToken ct)
    {
        var columns = (await ColumnsAsync(obj, ct)).Where(c => c.Writable);
        return $"UPDATE {_d.QualifiedName(obj)}\r\nSET\r\n    {string.Join(",\r\n    ", columns.Select(c => $"{_d.Quote(c.Name)} = <{c.Name}, {c.Type}>"))}\r\nWHERE <condition>;\r\n";
    }

    private async Task<List<(string Name, string Type, bool Output)>> ParametersAsync(DbObjectRef obj, CancellationToken ct) =>
        await server.QueryAsync(obj.Database, $"""
            SELECT c.name, {SqlServerExplorer.TypeSql}, c.is_output
            FROM sys.parameters c JOIN sys.types t ON t.user_type_id = c.user_type_id
            WHERE c.object_id = OBJECT_ID(@n) ORDER BY c.parameter_id
            """, r => (r.GetString(0), r.GetString(1), r.GetBoolean(2)), ct, ("@n", _d.QualifiedName(obj)));

    private async Task<string> ExecuteAsync(DbObjectRef obj, CancellationToken ct)
    {
        if (obj.Kind == NodeKind.Function) return await SelectAsync(obj, ct);
        var parameters = await ParametersAsync(obj, ct);
        var sb = new StringBuilder();
        foreach (var p in parameters) sb.Append($"DECLARE {p.Name} {p.Type};\r\n");
        foreach (var p in parameters) sb.Append($"-- SET {p.Name} = ;\r\n");
        if (parameters.Count > 0) sb.Append("\r\n");
        sb.Append($"EXEC {_d.QualifiedName(obj)}");
        sb.Append(string.Join(",", parameters.Select(p => $"\r\n    {p.Name} = {p.Name}{(p.Output ? " OUTPUT" : "")}")));
        sb.Append(";\r\n");
        var outputs = parameters.Where(p => p.Output).ToList();
        if (outputs.Count > 0) sb.Append($"\r\nSELECT {string.Join(", ", outputs.Select(p => $"{p.Name} AS {_d.Quote(p.Name)}"))};\r\n");
        return sb.ToString();
    }
}
