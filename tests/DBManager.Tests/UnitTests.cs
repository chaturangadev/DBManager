using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DBManager.Core;
using DBManager.SqlServer;

namespace DBManager.Tests;

public class SplitterTests
{
    private readonly TsqlDialect _d = new();

    [Fact]
    public void Splits_on_go_and_keeps_line_numbers()
    {
        var batches = _d.Split("SELECT 1\r\nGO\r\n\r\nSELECT 2\r\ngo 5\r\nSELECT 3");
        Assert.Equal([1, 3, 6], batches.Select(b => b.StartLine));
        Assert.Equal([1, 5, 1], batches.Select(b => b.RepeatCount));
        Assert.Equal("SELECT 1\r\n", batches[0].Text);
    }

    [Theory]
    [InlineData("SELECT 'a\nGO\nb'")]
    [InlineData("/* x\nGO\n/* nested */\nGO\n*/ SELECT 1")]
    [InlineData("SELECT 1 AS [a\nGO\n]")]
    [InlineData("SELECT 1 -- it's\nSELECT GO")]
    [InlineData("SELECT 'it''s\nGO\n'")]
    public void Ignores_go_that_is_not_a_separator(string sql) => Assert.Single(_d.Split(sql));

    [Fact]
    public void Apostrophe_in_comment_does_not_hide_go() => Assert.Equal(2, _d.Split("SELECT 1 -- it's\nGO\nSELECT 2").Count);

    [Theory]
    [InlineData("")]
    [InlineData("GO\nGO\n")]
    [InlineData("-- only a comment")]
    [InlineData("SELECT 1\nGO 0")]
    public void Returns_nothing_to_run(string sql) => Assert.Empty(_d.Split(sql));

    [Fact]
    public void Go_with_comment() => Assert.Equal(2, _d.Split("SELECT 1\n  GO -- next\nSELECT 2").Count);
}

public class StatementTests
{
    private readonly TsqlDialect _d = new();

    /// <summary>The cursor is at |.</summary>
    private string? At(string sql)
    {
        var at = sql.IndexOf('|');
        sql = sql.Remove(at, 1);
        return _d.StatementAt(sql, at) is { } s ? sql.Substring(s.Start, s.Length) : null;
    }

    /// <summary>Statements are separated by ~, and each must be found from both of its ends.</summary>
    [Theory]
    [InlineData("SELECT 1~SELECT 2")]
    [InlineData("SELECT 1;~DELETE FROM t WHERE a = 1;~SELECT 2")]
    [InlineData("SELECT a\nFROM t\nWHERE b = 1~UPDATE t SET a = CASE WHEN b = 1 THEN 2 ELSE 3 END WHERE b = 2~SET NOCOUNT ON~UPDATE t SET a = 1")]
    [InlineData("INSERT INTO t (a)\nSELECT 1\nUNION ALL\nSELECT 2~SELECT 3")]
    [InlineData("INSERT t EXEC p 1~EXEC p 2")]
    [InlineData("INSERT t (a) VALUES (1)~SELECT * FROM t")]
    [InlineData("SELECT 1~;WITH x AS (SELECT 1 a)\nDELETE FROM x WHERE a = 1~SELECT 2")]
    [InlineData("WITH x AS (SELECT 1 a)\nINSERT INTO t\nSELECT a FROM x~SELECT 2")]
    [InlineData("DECLARE @a int = 1~IF @a = 1\n  DELETE FROM t\nELSE IF EXISTS (SELECT 1)\n  SELECT 2;\nELSE\n  SELECT 3~SELECT 4")]
    [InlineData("WHILE @a < 3\nBEGIN\n  SET @a += 1\n  IF @a = 2 BEGIN BREAK END\nEND~SELECT 5")]
    [InlineData("BEGIN TRY\n  SELECT 1\nEND TRY\nBEGIN CATCH\n  THROW;\nEND CATCH~SELECT 2")]
    [InlineData("BEGIN TRAN~UPDATE t SET a = 1~COMMIT")]
    [InlineData("MERGE t USING s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = 1 WHEN NOT MATCHED THEN INSERT (a) VALUES (1);~SELECT 1")]
    [InlineData("SELECT a FROM t ORDER BY a OFFSET 0 ROWS FETCH NEXT 5 ROWS ONLY~SELECT 2")]
    [InlineData("GRANT SELECT, INSERT ON t TO u WITH GRANT OPTION~SELECT 1")]
    [InlineData("REVOKE GRANT OPTION FOR SELECT ON t FROM u CASCADE~DENY EXECUTE TO u~SELECT 1")]
    [InlineData("DECLARE c CURSOR FOR SELECT a FROM t FOR UPDATE~OPEN c~FETCH NEXT FROM c INTO @a~CLOSE c~DEALLOCATE c")]
    [InlineData("ALTER TABLE t DROP COLUMN a~ALTER TABLE t ALTER COLUMN b int~DROP TABLE IF EXISTS t~SELECT 1")]
    [InlineData("CREATE TABLE t (a int)~ALTER TABLE t ADD CONSTRAINT f FOREIGN KEY (a) REFERENCES b (a) ON DELETE SET NULL ON UPDATE CASCADE~SELECT 1")]
    [InlineData("ALTER DATABASE d SET SINGLE_USER WITH ROLLBACK IMMEDIATE~DROP DATABASE d")]
    [InlineData("SELECT 1 -- DELETE FROM t\n  + 2~SELECT 'DROP TABLE t'")]
    [InlineData("CREATE OR ALTER PROCEDURE p AS\nSELECT 1\nSELECT 2~GO~SELECT 3")]
    public void Finds_each_statement(string script)
    {
        var parts = script.Split('~');
        var sql = string.Join("\n", parts);
        var at = 0;
        foreach (var part in parts)
        {
            if (part != "GO")
            {
                var expected = part.TrimStart(';');
                foreach (var position in new[] { at, at + part.Length })
                    Assert.Equal(expected, _d.StatementAt(sql, position) is { } s ? sql.Substring(s.Start, s.Length) : null);
            }
            at += part.Length + 1;
        }
    }

    [Theory]
    [InlineData("SELECT 1; SEL|ECT 2; SELECT 3", "SELECT 2;")]
    [InlineData("SELECT 1;| SELECT 2", "SELECT 1;")]
    [InlineData("  |  SELECT 1", "SELECT 1")]
    [InlineData("SELECT 1 -- no|te", "SELECT 1")]
    [InlineData("SELECT 1\n|\nSELECT 2", null)]
    [InlineData("-- not|e\nDELETE FROM t", null)]
    [InlineData("SELECT 1\nG|O\nSELECT 2", null)]
    [InlineData("SELECT 1\r\nGO\r\n\r\nDELETE|\r\nFROM t\r\n", "DELETE\r\nFROM t")]
    [InlineData("|", null)]
    public void Goes_by_the_line(string sql, string? expected) => Assert.Equal(expected, At(sql));

    [Fact]
    public void Survives_deep_nesting_and_unfinished_code()
    {
        Assert.NotNull(_d.StatementAt(string.Concat(Enumerable.Repeat("BEGIN ", 50_000)), 0));
        foreach (var sql in new[] { "IF", "IF @a = 1", "BEGIN", "BEGIN TRY", "ELSE", "END", "WITH", "CREATE OR", "IF 1 = 1 SELECT 1 ELSE", "SELECT (", ")" })
            Assert.NotNull(_d.StatementAt(sql, 0));
    }
}

public class RiskTests
{
    private readonly TsqlDialect _d = new();

    [Theory]
    [InlineData("UPDATE t SET a = 1")]
    [InlineData("DELETE FROM t")]
    [InlineData("DELETE t")]
    [InlineData("UPDATE t SET a = (SELECT b FROM c WHERE c.id = 1)")]
    [InlineData("UPDATE t SET a = 1; SELECT * FROM t WHERE x = 1")]
    [InlineData("UPDATE t SET a = 1\nSELECT * FROM t WHERE x = 1")]
    [InlineData("UPDATE t SET a = 1 -- WHERE id = 1")]
    [InlineData("UPDATE TOP (5) t SET a = 1")]
    public void Flags_missing_where(string sql) => Assert.Single(_d.Analyze(sql).UnfilteredWrites);

    [Theory]
    [InlineData("UPDATE t SET a = 1 WHERE id = 1")]
    [InlineData("DELETE FROM t WHERE id = 1")]
    [InlineData("UPDATE t SET a = CASE WHEN b = 1 THEN 2 ELSE 3 END WHERE id = 1")]
    [InlineData("SELECT 'DELETE FROM t'")]
    [InlineData("/* DELETE FROM t */ SELECT 1")]
    [InlineData("ALTER TABLE a ADD CONSTRAINT f FOREIGN KEY (x) REFERENCES b (x) ON DELETE CASCADE ON UPDATE CASCADE")]
    [InlineData("MERGE t USING s ON t.id = s.id WHEN MATCHED THEN UPDATE SET a = 1 WHEN NOT MATCHED BY SOURCE THEN DELETE;")]
    [InlineData("UPDATE STATISTICS t")]
    [InlineData("CREATE TRIGGER x ON t AFTER INSERT, UPDATE, DELETE AS UPDATE t SET a = 1")]
    public void Does_not_flag(string sql) => Assert.Empty(_d.Analyze(sql).UnfilteredWrites);

    [Fact]
    public void Reports_editor_line() =>
        Assert.StartsWith("Line 4:", _d.Analyze("SELECT 1\nGO\n\nDELETE FROM t").UnfilteredWrites.Single());

    [Theory]
    [InlineData("SELECT * FROM t ORDER BY a OFFSET 0 ROWS FETCH NEXT 5 ROWS ONLY", true)]
    [InlineData("WITH x AS (SELECT 1 a) SELECT * FROM x", true)]
    [InlineData("SELECT [delete] FROM t WHERE a = 'drop table'", true)]
    [InlineData("USE db\nGO\nSELECT 1", true)]
    [InlineData("WITH x AS (SELECT 1 a) DELETE FROM x", false)]
    [InlineData("SELECT * INTO b FROM a", false)]
    [InlineData("sp_rename 'a', 'b'", false)]
    [InlineData("[dbo].[proc]", false)]
    [InlineData("EXEC p", false)]
    [InlineData("SELECT 1\nGO\nTRUNCATE TABLE t", false)]
    public void Detects_read_only_scripts(string sql, bool expected) => Assert.Equal(expected, _d.Analyze(sql).IsReadOnly);
}

public class DialectTests
{
    private readonly TsqlDialect _d = new();

    [Fact]
    public void Quotes() => Assert.Equal("[a]]b]", _d.Quote("a]b"));

    [Fact]
    public void Literals()
    {
        Assert.Equal("N'O''Brien'", _d.Literal("O'Brien", "nvarchar"));
        Assert.Equal("NULL", _d.Literal(null, "int"));
        Assert.Equal("0x0AFF", _d.Literal(new byte[] { 10, 255 }, "varbinary"));
        Assert.Equal("'20250203'", _d.Literal(new DateTime(2025, 2, 3), "date"));
        Assert.Equal("'2025-02-03T04:05:06.123'", _d.Literal(new DateTime(2025, 2, 3, 4, 5, 6, 123), "datetime"));
        Assert.Equal("12.50", _d.Literal(12.50m, "decimal"));
    }
}

public class CompletionTests
{
    private readonly TsqlDialect _d = new();
    private readonly SchemaObject[] _schema =
    [
        new("dbo", "Customer", NodeKind.Table, [new("CustomerId", "int"), new("Full Name", "nvarchar(50)")]),
        new("sales", "Invoice", NodeKind.Table, [new("InvoiceId", "int")]),
    ];

    private List<string> At(string sql)
    {
        var offset = sql.IndexOf('|');
        return CompletionEngine.Suggest(sql.Remove(offset, 1), offset, _schema, _d, out _).Select(s => s.Text).ToList();
    }

    [Fact] public void Alias_columns() => Assert.Equal(["CustomerId", "Full Name"], At("SELECT c.| FROM dbo.Customer AS c"));
    [Fact] public void Partial_alias_column() => Assert.Equal(["InvoiceId"], At("SELECT * FROM dbo.Customer c JOIN sales.Invoice i ON i.Inv|"));
    [Fact] public void Comma_join() => Assert.Equal(["InvoiceId"], At("SELECT b.| FROM Customer a, [sales].[Invoice] b WHERE 1 = 1"));
    [Fact] public void Schema_objects() => Assert.Equal(["Invoice"], At("SELECT * FROM sales.|"));
    [Fact] public void Tables_after_from() => Assert.Equal(["Customer", "Invoice"], At("SELECT * FROM |"));
    [Fact] public void Nothing_in_strings_and_comments() { Assert.Empty(At("SELECT 'a|'")); Assert.Empty(At("-- abc|")); }
    [Fact] public void Other_statement_is_ignored() => Assert.DoesNotContain("InvoiceId", At("SELECT * FROM sales.Invoice; SELECT | FROM Customer"));
}

public class DesignerTests
{
    private static readonly SqlServerProvider Provider = new();
    private readonly ITableDesigner _designer = Provider.CreateServer(new ConnectionProfile { Server = "none" }).Designer;

    private static TableModel Sample() => new()
    {
        Schema = "dbo", Name = "T",
        Columns =
        [
            new() { OriginalName = "Id", Name = "Id", DataType = "int", IsNullable = false, IsIdentity = true },
            new() { OriginalName = "A", Name = "A", DataType = "nvarchar(50)", DefaultName = "DF_A", DefaultExpression = "(N'x')" },
        ],
        Indexes =
        [
            new() { OriginalName = "PK_T", Name = "PK_T", Kind = IndexKind.PrimaryKey, IsClustered = true, IsUnique = true, Columns = [new("Id")] },
            new() { OriginalName = "IX_A", Name = "IX_A", Columns = [new("A")] },
        ],
    };

    [Fact]
    public void No_change_gives_no_script() => Assert.False(_designer.BuildScript(Sample(), Sample()).HasChanges);

    [Fact]
    public void Rename_does_not_rebuild_index()
    {
        var t = Sample();
        t.Columns[1].Name = "B";
        t.Indexes[1].Columns = [new("B")];
        var s = _designer.BuildScript(Sample(), t);
        Assert.Contains("sp_rename N'[dbo].[T].[A]', N'B', 'COLUMN'", s.Sql);
        Assert.DoesNotContain("INDEX", s.Sql);
    }

    [Fact]
    public void Type_change_moves_default_out_of_the_way()
    {
        var t = Sample();
        t.Columns[1].DataType = "nvarchar(100)";
        var sql = _designer.BuildScript(Sample(), t).Sql;
        Assert.True(sql.IndexOf("DROP CONSTRAINT [DF_A]", StringComparison.Ordinal) < sql.IndexOf("ALTER COLUMN", StringComparison.Ordinal));
        Assert.Contains("ADD CONSTRAINT [DF_A] DEFAULT (N'x') FOR [A]", sql);
    }

    [Fact]
    public void Identity_change_is_blocked()
    {
        var t = Sample();
        t.Columns[0].IsIdentity = false;
        Assert.NotEmpty(_designer.BuildScript(Sample(), t).Blockers);
    }

    [Fact]
    public void Dropping_a_column_warns_about_data()
    {
        var t = Sample();
        t.Columns.RemoveAt(1);
        t.Indexes.RemoveAt(1);
        Assert.Contains(_designer.BuildScript(Sample(), t).Warnings, w => w.Contains("permanently deleted"));
    }

    [Fact]
    public void Validation()
    {
        var t = Sample();
        t.Columns[0].IsNullable = true;
        t.Columns.Add(new ColumnModel { Name = "a", DataType = "int" });
        Assert.Equal(3, _designer.BuildScript(null, t).Blockers.Count); // nullable identity, nullable key, duplicate name
    }
}

public class ExportTests
{
    private readonly TsqlDialect _d = new();
    private readonly ResultColumn[] _columns =
        [new("Id", "int", typeof(int)), new("Name", "nvarchar", typeof(string)), new("Name", "datetime", typeof(DateTime)), new("", "bigint", typeof(long))];
    private readonly object?[][] _rows =
        [[1, "a,\"b\"\r\nසිංහල", new DateTime(2025, 1, 2, 3, 4, 5), 1234567890123456789L], [2, null, null, null], [3, "", null, 5L]];

    private MemoryStream Run(ExportFormat format)
    {
        var ms = new MemoryStream();
        ResultExporter.Export(ms, format, _columns, _rows, _d, "[dbo].[T]");
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public void Csv()
    {
        var text = new StreamReader(Run(ExportFormat.Csv)).ReadToEnd();
        Assert.Equal("Id,Name,Name,\r\n1,\"a,\"\"b\"\"\r\nසිංහල\",2025-01-02 03:04:05.000,1234567890123456789\r\n2,,,\r\n3,\"\",,5\r\n", text);
    }

    [Fact]
    public void Json()
    {
        using var doc = JsonDocument.Parse(Run(ExportFormat.Json));
        Assert.Equal("a,\"b\"\r\nසිංහල", doc.RootElement[0].GetProperty("Name").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement[1].GetProperty("Name_2").ValueKind);
        Assert.Equal(1234567890123456789L, doc.RootElement[0].GetProperty("Column4").GetInt64());
    }

    [Fact]
    public void Inserts()
    {
        var text = new StreamReader(Run(ExportFormat.Insert)).ReadToEnd();
        Assert.Contains("INSERT INTO [dbo].[T] ([Id], [Name], [Name_2], [Column4]) VALUES (2, NULL, NULL, NULL);", text);
    }

    [Fact]
    public void Xlsx_is_well_formed()
    {
        using var zip = new ZipArchive(Run(ExportFormat.Xlsx));
        foreach (var e in zip.Entries) using (var s = e.Open()) XDocument.Load(s);
        using var sheet = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var rows = XDocument.Load(sheet).Descendants().Where(e => e.Name.LocalName == "row").ToList();
        Assert.Equal(4, rows.Count);
        var cells = rows[1].Elements().ToList();
        Assert.Equal("1", cells[0].Value);
        Assert.Equal("3", cells[2].Attribute("s")!.Value);
        Assert.Equal("inlineStr", cells[3].Attribute("t")!.Value); // 19 digits don't fit an Excel number
    }

    [Fact]
    public void Xlsx_drops_characters_xml_cannot_hold()
    {
        var ms = new MemoryStream();
        ResultExporter.Export(ms, ExportFormat.Xlsx, [new("A", "nvarchar", typeof(string))], [["x\u0001y😀"]], _d);
        using var sheet = new ZipArchive(ms).GetEntry("xl/worksheets/sheet1.xml")!.Open();
        Assert.EndsWith("xy😀", XDocument.Load(sheet).Root!.Value);
    }
}

public class StoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "DBManagerTest_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    [Fact]
    public void Password_is_encrypted_and_round_trips()
    {
        var store = new ProfileStore(_folder, new Desktop.Services.DpapiProtector());
        store.SaveProfiles([
            new ConnectionProfile { Server = "a", Auth = AuthMode.Password, UserName = "u", Password = "S3cret!", SavePassword = true },
            new ConnectionProfile { Server = "b", Auth = AuthMode.Password, UserName = "u", Password = "S3cret!", SavePassword = false },
        ]);
        Assert.DoesNotContain("S3cret!", File.ReadAllText(Path.Combine(_folder, "connections.json")));
        var loaded = store.LoadProfiles();
        Assert.Equal("S3cret!", loaded[0].Password);
        Assert.Equal("", loaded[1].Password);
    }

    [Fact]
    public void Damaged_file_is_kept_aside()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "connections.json"), "{ nope", Encoding.UTF8);
        Assert.Empty(new ProfileStore(_folder, new Desktop.Services.DpapiProtector()).LoadProfiles());
        Assert.True(File.Exists(Path.Combine(_folder, "connections.json.damaged")));
    }

    [Fact]
    public void Tabs_are_encrypted_and_only_one_app_keeps_them()
    {
        var protector = new Desktop.Services.DpapiProtector();
        var store = new ProfileStore(_folder, protector);
        Assert.Empty(store.LoadTabs());
        store.SaveTabs([new SavedTab { Engine = "SqlServer", Server = "HOST", Title = "Query 1", Database = "d", Text = "ALTER LOGIN x WITH PASSWORD = 'S3cret!' -- සිංහල", HasChanges = true }]);
        var file = Path.Combine(_folder, "tabs.json");
        Assert.DoesNotContain("S3cret!", File.ReadAllText(file));
        var tab = Assert.Single(store.LoadTabs());
        Assert.EndsWith("සිංහල", tab.Text);
        Assert.True(tab.Matches(new ConnectionProfile { Server = "host" }));
        Assert.False(tab.Matches(new ConnectionProfile { Server = "other" }));
        Assert.False(tab.Matches(new ConnectionProfile { Server = "host", Auth = AuthMode.Password, UserName = "u" }));

        // Written on another PC: keep the file for it instead of overwriting it.
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"ProtectedText\": \"", "\"ProtectedText\": \"AAAA"));
        Assert.Empty(store.LoadTabs());
        Assert.True(File.Exists(file + ".unreadable"));

        Assert.True(store.TryLockTabs());
        Assert.False(new ProfileStore(_folder, protector).TryLockTabs());
        store.Dispose();
        using var next = new ProfileStore(_folder, protector);
        Assert.True(next.TryLockTabs());
    }

    [Fact]
    public void History_skips_scripts_with_passwords()
    {
        var history = new QueryHistory(_folder);
        history.Add(new HistoryEntry(DateTime.Now, "s", "d", "SELECT 1", 0.1, true));
        history.Add(new HistoryEntry(DateTime.Now, "s", "d", "CREATE LOGIN x WITH PASSWORD = 'y'", 0.1, true));
        Assert.Equal("SELECT 1", history.Load().Single().Sql);
    }
}
