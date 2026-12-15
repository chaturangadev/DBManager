using DBManager.Core;
using DBManager.SqlServer;

namespace DBManager.Tests;

/// <summary>
/// Creates one throwaway database named DBManagerTest_* and drops it afterwards. Never touches any other database.
/// </summary>
public abstract class SqlServerTests(string server) : IAsyncLifetime
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly SqlServerProvider Provider = new();
    private readonly string _db = "DBManagerTest_" + Guid.NewGuid().ToString("N");
    private readonly IDbServer _server = Provider.CreateServer(new ConnectionProfile { Server = server, TrustServerCertificate = true });

    public async Task InitializeAsync()
    {
        await _server.Admin.CreateDatabaseAsync(_db, None);
        await Run("""
            CREATE TYPE dbo.Phone FROM varchar(20) NULL
            GO
            CREATE TABLE dbo.Category (CategoryId int IDENTITY(10,5) NOT NULL CONSTRAINT PK_Category PRIMARY KEY, Name nvarchar(50) NOT NULL CONSTRAINT UQ_Category UNIQUE)
            CREATE TABLE dbo.Product (
                ProductId int IDENTITY NOT NULL CONSTRAINT PK_Product PRIMARY KEY,
                CategoryId int NOT NULL CONSTRAINT FK_Product_Category REFERENCES dbo.Category (CategoryId) ON DELETE CASCADE,
                Name nvarchar(50) NOT NULL, Price decimal(18,2) NOT NULL CONSTRAINT DF_Price DEFAULT (0) CONSTRAINT CK_Price CHECK (Price >= 0),
                Qty int NULL, Total AS (Price * Qty) PERSISTED, Created datetime2(3) NOT NULL CONSTRAINT DF_Created DEFAULT (sysdatetime()),
                Tel dbo.Phone, Code char(5) COLLATE Latin1_General_BIN NULL, Photo varbinary(max) NULL, Uid uniqueidentifier NULL)
            CREATE UNIQUE INDEX IX_Code ON dbo.Product (Code DESC, Name) INCLUDE (Price) WHERE Code IS NOT NULL
            CREATE TABLE dbo.NoKey (A int)
            INSERT dbo.Category (Name) VALUES (N'Shoes'), (N'Shirts')
            INSERT dbo.Product (CategoryId, Name, Price, Qty) VALUES (10, N'Boot', 50, 2), (10, N'Sandal', 20.5, NULL), (15, N'Tee', 10, 7)
            GO
            CREATE VIEW dbo.vProduct AS SELECT Name FROM dbo.Product
            GO
            -- a CREATE in a comment
            CREATE   PROCEDURE dbo.GetProduct @id int, @count int OUTPUT AS SELECT * FROM dbo.Product WHERE ProductId = @id; SET @count = @@ROWCOUNT
            GO
            CREATE FUNCTION dbo.Twice (@n int) RETURNS int AS BEGIN RETURN @n * 2 END
            GO
            CREATE TRIGGER dbo.trProduct ON dbo.Product AFTER UPDATE AS BEGIN UPDATE dbo.Category SET Name = Name END
            """);
    }

    public Task DisposeAsync() => _server.Admin.DropDatabaseAsync(_db, closeConnections: true, None);

    private sealed class Sink : IQuerySink
    {
        public readonly List<(IReadOnlyList<ResultColumn> Columns, List<object?[]> Rows, bool Truncated)> Results = [];
        public readonly List<QueryMessage> Messages = [];
        public readonly List<string> Plans = [];
        public Action<QueryMessage>? Message;
        public void OnResultSet(int index, IReadOnlyList<ResultColumn> columns) => Results.Add((columns, [], false));
        public void OnRows(int index, IReadOnlyList<object?[]> rows) => Results[index].Rows.AddRange(rows);
        public void OnResultSetEnd(int index, long kept, bool truncated) => Results[index] = Results[index] with { Truncated = truncated };
        public void OnMessage(QueryMessage message) { Messages.Add(message); Message?.Invoke(message); }
        public void OnPlan(string planXml) => Plans.Add(planXml);
        public IEnumerable<QueryMessage> Errors => Messages.Where(m => m.Kind == MessageKind.Error);
    }

    private async Task<Sink> Run(string sql, bool allowErrors = false, QueryOptions? options = null)
    {
        await using var session = await _server.OpenSessionAsync(_db, None);
        var sink = new Sink();
        await session.ExecuteAsync(sql, options ?? new QueryOptions(), sink, None);
        if (!allowErrors) Assert.Empty(sink.Errors.Select(e => e.Text));
        return sink;
    }

    private async Task<object?> Scalar(string sql) => (await Run(sql)).Results[0].Rows[0][0];
    private DbObjectRef Obj(string name, NodeKind kind = NodeKind.Table) => new(_db, "dbo", name, kind);

    [Fact]
    public async Task Connects_and_explores()
    {
        var info = await _server.TestAsync(None);
        Assert.NotEmpty(info.Version);
        var top = await _server.Explorer.GetChildrenAsync(null, None);
        var databases = await _server.Explorer.GetChildrenAsync(top[0], None);
        Assert.NotEmpty(await _server.Explorer.GetChildrenAsync(top[1], None));
        var db = databases.Single(d => d.Title == _db);

        async Task Walk(ExplorerNode node, List<string> found)
        {
            foreach (var child in await _server.Explorer.GetChildrenAsync(node, None))
            {
                found.Add(child.Title);
                if (child.CanExpand) await Walk(child, found);
            }
        }
        var titles = new List<string>();
        await Walk(db, titles);
        foreach (var expected in new[] { "dbo.Product", "dbo.vProduct", "dbo.GetProduct", "dbo.Twice", "Total", "FK_Product_Category", "IX_Code", "trProduct", "CK_Price" })
            Assert.Contains(expected, titles);

        var schema = await _server.Explorer.GetSchemaAsync(_db, None);
        Assert.Equal("decimal(18,2)", schema.Single(s => s.Name == "Product").Columns.Single(c => c.Name == "Price").DataType);
    }

    [Fact]
    public async Task Runs_batches_messages_and_results()
    {
        var sink = await Run("PRINT 'hi'\nSELECT 1 AS a, 2 AS a; SELECT NULL AS b WHERE 1 = 0\nGO 2\nSELECT CAST(99999999999999999999999999999999999999 AS decimal(38,0)), geography::Point(6.9, 79.8, 4326), CAST(N'x' AS sql_variant)");
        Assert.Equal(5, sink.Results.Count);
        Assert.Equal(2, sink.Results[0].Columns.Count(c => c.Name == "a"));
        Assert.Empty(sink.Results[1].Rows);
        Assert.Equal("99999999999999999999999999999999999999", ValueFormatter.Format(sink.Results[4].Rows[0][0], "decimal"));
        Assert.IsType<byte[]>(sink.Results[4].Rows[0][1]);
        Assert.Equal(2, sink.Messages.Count(m => m.Text == "hi"));
    }

    [Fact]
    public async Task Errors_have_editor_lines_and_do_not_stop_the_script()
    {
        var sink = await Run("SELECT 1\nGO\n\nSELECT 1\nSELECT 1/0\nSELECT 2\nGO\nSELECT * FROM nope\nGO\nSELEC 5\nGO\nSELECT 3", allowErrors: true);
        Assert.Equal([5, 8, 10], sink.Errors.Select(e => e.Line!.Value));
        Assert.Equal(3, sink.Results[^1].Rows[0][0]);
        Assert.Contains(sink.Results, r => r.Rows.Count == 1 && Equals(r.Rows[0][0], 2));
    }

    [Fact]
    public async Task Session_keeps_state_and_cancel_is_quick()
    {
        await using var session = await _server.OpenSessionAsync(_db, None);
        await session.ExecuteAsync("CREATE TABLE #t (a int); BEGIN TRAN", new QueryOptions(), new Sink(), None);
        Assert.Equal(1, await session.GetOpenTransactionCountAsync(None));

        using var cts = new CancellationTokenSource();
        var sink = new Sink { Message = m => { if (m.Text == "go") cts.CancelAfter(100); } };
        var summary = await session.ExecuteAsync("RAISERROR('go', 0, 1) WITH NOWAIT; WAITFOR DELAY '00:01:00'; SELECT 1", new QueryOptions(), sink, cts.Token);
        Assert.True(summary.Cancelled);
        Assert.True(summary.Elapsed < TimeSpan.FromSeconds(10), summary.Elapsed.ToString());
        Assert.Empty(sink.Errors);

        sink = new Sink();
        await session.ExecuteAsync("SELECT COUNT(*) FROM #t; USE master", new QueryOptions(), sink, None);
        Assert.Equal(0, sink.Results[0].Rows[0][0]);
        Assert.Equal("master", session.Database);
    }

    [Fact]
    public async Task Row_limit_is_reported_and_later_statements_still_run()
    {
        var sink = await Run("SELECT TOP (5000) a.object_id FROM sys.all_columns a; SELECT 7", options: new QueryOptions(MaxRows: 1500));
        Assert.True(sink.Results[0].Truncated);
        Assert.Equal(1500, sink.Results[0].Rows.Count);
        Assert.Equal(7, sink.Results[1].Rows[0][0]);
        Assert.False(sink.Results[1].Truncated);
    }

    [Fact]
    public async Task Plans()
    {
        var estimated = await Run("DELETE FROM dbo.Product", options: new QueryOptions(Plan: PlanMode.Estimated));
        Assert.StartsWith("<ShowPlanXML", estimated.Plans.Single());
        Assert.Equal(3, await Scalar("SELECT COUNT(*) FROM dbo.Product"));
        var actual = await Run("SELECT * FROM dbo.Product", options: new QueryOptions(Plan: PlanMode.Actual));
        Assert.Single(actual.Plans);
        Assert.Equal(3, actual.Results.Single().Rows.Count);
    }

    [Fact]
    public async Task Table_script_recreates_the_same_table()
    {
        async Task<string> Script() => await _server.Scripter.ScriptAsync(Obj("Product"), ScriptAction.Create, None);
        var first = await Script();
        Assert.Contains("trigger", first);
        await Run("DROP TABLE dbo.Product");
        await Run(first);
        var second = await Script();
        Assert.Equal(first[first.IndexOf("CREATE TABLE", StringComparison.Ordinal)..], second[second.IndexOf("CREATE TABLE", StringComparison.Ordinal)..]);
    }

    [Fact]
    public async Task Module_scripts_run_and_survive_a_rename()
    {
        await Run("EXEC sp_rename 'dbo.GetProduct', 'FetchProduct'");
        var alter = await _server.Scripter.ScriptAsync(Obj("FetchProduct", NodeKind.Procedure), ScriptAction.Alter, None);
        Assert.Contains("ALTER   PROCEDURE [dbo].[FetchProduct]", alter);
        await Run(alter);
        foreach (var (name, kind) in new[] { ("vProduct", NodeKind.View), ("Twice", NodeKind.Function), ("trProduct", NodeKind.Trigger) })
        {
            await Run(await _server.Scripter.ScriptAsync(Obj(name, kind), ScriptAction.Alter, None));
            var create = await _server.Scripter.ScriptAsync(Obj(name, kind), ScriptAction.Create, None);
            await Run(await _server.Scripter.ScriptAsync(Obj(name, kind), ScriptAction.Drop, None));
            await Run(create);
        }
        await Run(await _server.Scripter.ScriptAsync(Obj("FetchProduct", NodeKind.Procedure), ScriptAction.Execute, None));
        await Run(await _server.Scripter.ScriptAsync(Obj("Twice", NodeKind.Function), ScriptAction.Select, None));
        await Run(await _server.Scripter.ScriptAsync(Obj("Product"), ScriptAction.Select, None));
    }

    private static RowChange Change(EditTable t, int row, string column, object? value)
    {
        var i = t.Columns.ToList().FindIndex(c => c.Name == column);
        var current = (object?[])t.Rows[row].Clone();
        current[i] = value;
        var touched = new bool[t.Columns.Count];
        touched[i] = true;
        return new RowChange(RowChangeKind.Update, t.Rows[row], current, touched);
    }

    [Fact]
    public async Task Edits_insert_update_delete()
    {
        var t = await _server.DataEditor.LoadAsync(Obj("Product"), 200, "Price > 5", None);
        Assert.Null(t.ReadOnlyReason);
        Assert.True(t.Columns.Single(c => c.Name == "ProductId").IsReadOnly);
        Assert.True(t.Columns.Single(c => c.Name == "Total").IsReadOnly);

        var insert = new object?[t.Columns.Count];
        var touched = new bool[t.Columns.Count];
        void Set(string name, string text)
        {
            var i = t.Columns.ToList().FindIndex(c => c.Name == name);
            insert[i] = _server.DataEditor.Parse(t.Columns[i], text);
            touched[i] = true;
        }
        Set("CategoryId", "10");
        Set("Name", "සපත්තු");
        Set("Photo", "0x0102");
        await _server.DataEditor.SaveAsync(Obj("Product"), t.Columns,
        [
            Change(t, 0, "Name", "Boots"),
            new RowChange(RowChangeKind.Delete, t.Rows[1], t.Rows[1], touched),
            new RowChange(RowChangeKind.Insert, insert, insert, touched),
        ], None);
        var rows = (await Run("SELECT Name, Price FROM dbo.Product ORDER BY ProductId")).Results[0].Rows;
        Assert.Equal(["Boots", "Tee", "සපත්තු"], rows.Select(r => r[0]));
        Assert.Equal(0m, rows[2][1]); // untouched column took its default
    }

    [Fact]
    public async Task Edit_conflict_saves_nothing()
    {
        var t = await _server.DataEditor.LoadAsync(Obj("Product"), 200, null, None);
        await Run("UPDATE dbo.Product SET Name = N'TEE' WHERE Name = N'Tee'"); // only the letter case differs
        var ex = await Assert.ThrowsAsync<RowSaveException>(() =>
            _server.DataEditor.SaveAsync(Obj("Product"), t.Columns, [Change(t, 0, "Name", "X"), Change(t, 2, "Qty", 1)], None));
        Assert.True(ex.IsConflict);
        Assert.Equal(1, ex.ChangeIndex);
        Assert.Equal(0, await Scalar("SELECT COUNT(*) FROM dbo.Product WHERE Name = N'X'"));
    }

    [Fact]
    public async Task Edits_table_without_key()
    {
        await Run("INSERT dbo.NoKey (A) VALUES (1), (2), (2)");
        var t = await _server.DataEditor.LoadAsync(Obj("NoKey"), 200, null, None);
        Assert.Null(t.ReadOnlyReason);
        int Row(int a) => t.Rows.ToList().FindIndex(r => (int?)r[0] == a);

        await _server.DataEditor.SaveAsync(Obj("NoKey"), t.Columns, [Change(t, Row(1), "A", 3)], None);
        Assert.Equal(1, await Scalar("SELECT COUNT(*) FROM dbo.NoKey WHERE A = 3"));

        // Exact duplicates can't be told apart, so the save is refused rather than changing both.
        var ex = await Assert.ThrowsAsync<RowSaveException>(() =>
            _server.DataEditor.SaveAsync(Obj("NoKey"), t.Columns, [Change(t, Row(2), "A", 4)], None));
        Assert.Contains("2 rows", ex.Message);
        Assert.Equal(2, await Scalar("SELECT COUNT(*) FROM dbo.NoKey WHERE A = 2"));
    }

    [Fact]
    public async Task Edit_guards()
    {
        await Assert.ThrowsAsync<FormatException>(() => _server.DataEditor.LoadAsync(Obj("Product"), 200, "1=1); DROP TABLE dbo.NoKey --", None));
        var date = new EditColumn("d", "date", typeof(DateTime), true, false, null);
        Assert.Throws<FormatException>(() => _server.DataEditor.Parse(date, "03/04/2025"));
        Assert.Null(_server.DataEditor.Parse(date, ""));
    }

    [Fact]
    public async Task Designer_changes_apply_together_or_not_at_all()
    {
        var before = await _server.Designer.LoadAsync(Obj("Product"), None);
        var after = before.Clone();
        after.Columns.Single(c => c.Name == "Name").DataType = "nvarchar(80)";
        after.Columns.Single(c => c.Name == "Uid").Name = "ExternalId";
        after.Columns.Single(c => c.Name == "Created").DataType = "datetime2(0)";
        after.Columns.RemoveAll(c => c.Name == "Photo");
        after.Columns.Add(new ColumnModel { Name = "Active", DataType = "bit", IsNullable = false, DefaultName = "DF_Active", DefaultExpression = "1" });
        after.Indexes.Add(new IndexModel { Name = "IX_Active", Columns = [new("Active"), new("ExternalId", true)] });
        var script = _server.Designer.BuildScript(before, after);
        Assert.Empty(script.Blockers);

        // IX_Code covers Name, and widening is allowed while indexed, so this should go straight through.
        await _server.Designer.ApplyAsync(_db, script, None);
        var now = await _server.Designer.LoadAsync(Obj("Product"), None);
        Assert.Equal("nvarchar(80)", now.Columns.Single(c => c.Name == "Name").DataType);
        Assert.Equal("datetime2(0)", now.Columns.Single(c => c.Name == "Created").DataType);
        Assert.Equal("DF_Created", now.Columns.Single(c => c.Name == "Created").DefaultName);
        Assert.Contains(now.Indexes, i => i.Name == "IX_Active");
        Assert.Equal(3, await Scalar("SELECT COUNT(*) FROM dbo.Product WHERE Active = 1 AND ExternalId IS NULL"));

        // The first change is valid and the second isn't; neither may remain.
        var bad = now.Clone();
        bad.Columns.Add(new ColumnModel { Name = "Extra", DataType = "int" });
        bad.Columns.Single(c => c.Name == "Qty").IsNullable = false; // a row has NULL
        await Assert.ThrowsAnyAsync<Exception>(() => _server.Designer.ApplyAsync(_db, _server.Designer.BuildScript(now, bad), None));
        Assert.DoesNotContain((await _server.Designer.LoadAsync(Obj("Product"), None)).Columns, c => c.Name == "Extra");
    }

    [Fact]
    public async Task Designer_creates_a_table()
    {
        var t = new TableModel
        {
            Schema = "dbo", Name = "New]Table",
            Columns = [new() { Name = "Id", DataType = "int", IsNullable = false, IsIdentity = true }, new() { Name = "CategoryId", DataType = "int" }],
            Indexes = [new() { Name = "PK_New", Kind = IndexKind.PrimaryKey, IsClustered = true, Columns = [new("Id")] }],
            ForeignKeys = [new() { Name = "FK_New", Columns = ["CategoryId"], ReferencedSchema = "dbo", ReferencedTable = "Category", ReferencedColumns = ["CategoryId"] }],
        };
        await _server.Designer.ApplyAsync(_db, _server.Designer.BuildScript(null, t), None);
        Assert.Single((await _server.Designer.LoadAsync(Obj("New]Table"), None)).ForeignKeys);
    }

    [Fact]
    public async Task Backup_restore_and_replace()
    {
        var copy = _db + "_copy";
        var folder = await _server.Backup.GetDefaultDirectoryAsync(None);
        Assert.NotEmpty(folder);
        Assert.NotEmpty(await _server.Backup.BrowseAsync(null, None));
        var path = $@"{folder}\{_db}.bak";
        var progress = new Recorder();
        try
        {
            await _server.Backup.BackupAsync(new BackupRequest(_db, path) { Compress = (await _server.TestAsync(None)).SupportsBackupCompression }, progress, None);
            Assert.Contains(progress.Items, p => p.Percent is > 0 and <= 100);
            Assert.Contains(await _server.Backup.BrowseAsync(folder, None), e => e.Name == _db + ".bak" && !e.IsDirectory);
            var set = Assert.Single(await _server.Backup.ReadSetsAsync(path, None));
            Assert.True(set.IsCopyOnly);
            Assert.Equal(_db, set.Database);

            var (data, log) = await _server.Backup.GetDefaultFileDirectoriesAsync(None);
            var files = (await _server.Backup.ReadFilesAsync(path, 1, None))
                .Select(f => (f.LogicalName, (f.Type == "Log" ? log + copy + "_log.ldf" : data + copy + ".mdf"))).ToList();
            await _server.Backup.RestoreAsync(new RestoreRequest(path, 1, copy) { Files = files }, progress, None);
            Assert.Equal(0, await Scalar($"SELECT COUNT(*) FROM (SELECT Name, Price FROM dbo.Product EXCEPT SELECT Name, Price FROM [{copy}].dbo.Product) x"));

            // Existing database: refused unless replacing is chosen.
            await Assert.ThrowsAsync<InvalidOperationException>(() => _server.Backup.RestoreAsync(new RestoreRequest(path, 1, copy) { Files = files }, progress, None));

            // Replace while someone is connected, then fail on purpose: the database must be multi-user after both.
            await using var other = await _server.OpenSessionAsync(copy, None);
            var replace = new RestoreRequest(path, 1, copy) { Files = files, ReplaceExisting = true, CloseConnections = true };
            await _server.Backup.RestoreAsync(replace, progress, None);
            Assert.Equal("MULTI_USER", await Scalar($"SELECT user_access_desc FROM sys.databases WHERE name = '{copy}'"));
            await Assert.ThrowsAnyAsync<Exception>(() => _server.Backup.RestoreAsync(replace with { ServerPath = path + ".missing" }, progress, None));
            Assert.Equal("MULTI_USER", await Scalar($"SELECT user_access_desc FROM sys.databases WHERE name = '{copy}'"));
            Assert.Equal("ONLINE", await Scalar($"SELECT state_desc FROM sys.databases WHERE name = '{copy}'"));
        }
        finally
        {
            if ((await _server.Explorer.GetDatabasesAsync(None)).Any(d => d.Name == copy)) await _server.Admin.DropDatabaseAsync(copy, true, None);
            // Only the file this test created.
            await Run($"EXEC master.dbo.xp_delete_file 0, N'{path}'", allowErrors: true);
        }
    }

    private sealed class Recorder : IProgress<OperationProgress>
    {
        public readonly List<OperationProgress> Items = [];
        public void Report(OperationProgress value) { lock (Items) Items.Add(value); }
    }

    [Fact]
    public async Task Admin()
    {
        var items = await _server.Admin.GetDatabasePropertiesAsync(_db, None);
        Assert.Contains(items, i => i is { Name: "State", Value: "ONLINE" });
        await using (var session = await _server.OpenSessionAsync(_db, None))
        {
            Assert.Contains(await _server.Admin.GetSessionsAsync(None), s => s.Id == session.SessionId);
            await _server.Admin.KillSessionAsync(session.SessionId, None);
        }
        var renamed = _db + "_r";
        await _server.Admin.RenameDatabaseAsync(_db, renamed, None);
        await _server.Admin.RenameDatabaseAsync(renamed, _db, None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _server.Admin.DropDatabaseAsync("master", true, None));
    }
}

public sealed class DefaultInstanceTests() : SqlServerTests("localhost");

public sealed class ExpressInstanceTests() : SqlServerTests(@"localhost\SQL2025");
