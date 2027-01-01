using System.IO;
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
    public async Task Creates_users_completely_or_not_at_all()
    {
        // Logins belong to the server, so these carry the test database's unique name and are dropped below.
        var login = _db + "_o'b]r";
        var second = _db + "_login";
        const string password = "Pa'ss]w0rd-සිංහල";
        async Task<object?> Logins() => await Scalar($"SELECT COUNT(*) FROM sys.server_principals WHERE name LIKE N'{_db}%'");
        NewUserRequest New(string name, params string[] roles) => new(LoginSource.NewPassword, name) { Password = password, Database = _db, Roles = roles };
        try
        {
            Assert.Contains(await _server.Admin.GetRolesAsync(_db, None), r => r.Name == "db_datareader" && r.Description.Length > 0);

            await Assert.ThrowsAnyAsync<Exception>(() => _server.Admin.CreateUserAsync(New(login, "db_datareader", "no_such_role"), None));
            Assert.Equal(0, await Logins());

            await _server.Admin.CreateUserAsync(New(login, "db_datareader", "db_datawriter"), None);
            Assert.Equal(1, await Scalar($"SELECT PWDCOMPARE({TsqlDialect.StringLiteral(password)}, password_hash) FROM sys.sql_logins WHERE name = {TsqlDialect.StringLiteral(login)}"));
            var users = await _server.Explorer.GetChildrenAsync(new ExplorerNode(NodeKind.Folder, "Users") { Key = "users", Database = _db }, None);
            Assert.Equal("db_datareader, db_datawriter", users.Single(u => u.Title == login).Detail);

            // A login on its own first, then its user.
            await _server.Admin.CreateUserAsync(new NewUserRequest(LoginSource.NewPassword, second) { Password = password }, None);
            Assert.Contains(second, (await _server.Admin.GetLoginOptionsAsync(None)).Logins);
            await _server.Admin.CreateUserAsync(new NewUserRequest(LoginSource.Existing, second) { Database = _db }, None);
            Assert.Equal(2, await Scalar($"SELECT COUNT(*) FROM sys.database_principals WHERE name LIKE N'{_db}%'"));
        }
        finally
        {
            foreach (var name in new[] { login, second })
                await Run($"IF SUSER_ID({TsqlDialect.StringLiteral(name)}) IS NOT NULL DROP LOGIN {Provider.Dialect.Quote(name)}");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resets_passwords_and_deletes_users(bool policy)
    {
        var login = _db + "_o'b]r";
        var literal = TsqlDialect.StringLiteral(login);
        const string changed = "N3w'pass]-සිංහල";
        async Task<ExplorerNode?> Find(string key, string database) => (await _server.Explorer.GetChildrenAsync(
            new ExplorerNode(NodeKind.Folder, key) { Key = key, Database = database }, None)).SingleOrDefault(n => n.Title == login);
        try
        {
            await _server.Admin.CreateUserAsync(new NewUserRequest(LoginSource.NewPassword, login)
            {
                Password = "0ld-Passw0rd", EnforcePasswordPolicy = policy, Database = _db,
            }, None);
            Assert.Equal(login, (await Find("logins", ""))!.PasswordLogin);
            Assert.Equal(login, (await Find("users", _db))!.PasswordLogin);

            await _server.Admin.SetPasswordAsync(login, changed, None);
            Assert.Equal(1, await Scalar($"SELECT PWDCOMPARE({TsqlDialect.StringLiteral(changed)}, password_hash) FROM sys.sql_logins WHERE name = {literal}"));
            Assert.Equal(policy, await Scalar($"SELECT is_policy_checked FROM sys.sql_logins WHERE name = {literal}"));

            await _server.Admin.DropUserAsync(_db, login, None);
            Assert.Null(await Find("users", _db));
            Assert.NotNull(await Find("logins", ""));
            await _server.Admin.DropLoginAsync(login, None);
            Assert.Null(await Find("logins", ""));
        }
        finally
        {
            await Run($"IF SUSER_ID({literal}) IS NOT NULL DROP LOGIN {Provider.Dialect.Quote(login)}");
        }
    }

    [Fact]
    public async Task Changes_roles_and_permissions()
    {
        await Run("CREATE USER [o'b]]r] WITHOUT LOGIN; CREATE USER Other WITHOUT LOGIN; GRANT SELECT ON dbo.Product TO [o'b]]r] WITH GRANT OPTION; GRANT SELECT ON dbo.Category (Name) TO [o'b]]r]");
        const string user = "o'b]r";
        var admin = _server.Admin;
        await admin.ChangeRolesAsync(_db, user, ["db_datareader", "db_ddladmin"], [], None);
        await admin.ChangeRolesAsync(_db, user, ["db_datawriter"], ["db_ddladmin"], None);
        Assert.Equal(["db_datareader", "db_datawriter"], await admin.GetUserRolesAsync(_db, user, None));
        await Assert.ThrowsAnyAsync<Exception>(() => admin.ChangeRolesAsync(_db, user, ["db_owner", "no_such_role"], [], None));
        Assert.Equal(2, (await admin.GetUserRolesAsync(_db, user, None)).Count);

        var all = await admin.GetSecurablesAsync(_db, None);
        SecurableRef Find(string name) => all.Single(s => s.Ref.Name == name).Ref;
        async Task<Dictionary<(SecurableRef, string), PermissionState>> Now() => (await admin.GetPermissionsAsync(_db, user, None)).ToDictionary(p => (p.Target, p.Permission), p => p.State);
        Assert.Equal(PermissionState.AllowAndPassOn, (await Now())[(Find("Product"), "SELECT")]);
        Assert.DoesNotContain((Find("Category"), "SELECT"), await Now()); // only one column

        await admin.SetPermissionsAsync(_db, user,
        [
            new(Find("Product"), "SELECT", PermissionState.Allow), new(Find(_db), "EXECUTE", PermissionState.Allow),
            new(Find("dbo"), "DELETE", PermissionState.Deny), new(Find("vProduct"), "SELECT", PermissionState.Deny),
        ], None);
        var now = await Now();
        Assert.Equal(PermissionState.Allow, now[(Find("Product"), "SELECT")]);
        Assert.Equal(PermissionState.Allow, now[(Find(_db), "EXECUTE")]);
        Assert.Equal(PermissionState.Deny, now[(Find("dbo"), "DELETE")]);

        // The second change is impossible, so the first must not stay either.
        await Assert.ThrowsAnyAsync<Exception>(() => admin.SetPermissionsAsync(_db, user,
            [new(Find("vProduct"), "SELECT", PermissionState.Allow), new(Find("GetProduct"), "SELECT", PermissionState.Allow)], None));
        Assert.Equal(PermissionState.Deny, (await Now())[(Find("vProduct"), "SELECT")]);
        await Assert.ThrowsAsync<ArgumentException>(() => admin.SetPermissionsAsync(_db, user, [new(Find("dbo"), "SELECT; DROP", PermissionState.Allow)], None));

        await admin.SetPermissionsAsync(_db, user, [new(Find("vProduct"), "SELECT", PermissionState.NotSet)], None);
        Assert.DoesNotContain((Find("vProduct"), "SELECT"), await Now());

        // Given by someone else: refused with a reason instead of appearing to work.
        await Run("""
            GRANT INSERT ON dbo.Category TO Other WITH GRANT OPTION
            GRANT VIEW DEFINITION TO Other
            EXECUTE AS USER = 'Other'
            GRANT INSERT ON dbo.Category TO [o'b]]r]
            REVERT
            """);
        await Assert.ThrowsAsync<InvalidOperationException>(() => admin.SetPermissionsAsync(_db, user, [new(Find("Category"), "INSERT", PermissionState.NotSet)], None));
    }

    [Fact]
    public async Task Changes_server_roles_and_disables_logins()
    {
        var login = _db + "_o'b]r";
        const string password = "Pa55-word-x";
        var admin = _server.Admin;
        async Task<ExplorerNode> Node(string name) =>
            (await _server.Explorer.GetChildrenAsync(new ExplorerNode(NodeKind.Folder, "Logins") { Key = "logins" }, None)).Single(n => n.Title == name);
        try
        {
            await admin.CreateUserAsync(new NewUserRequest(LoginSource.NewPassword, login) { Password = password }, None);
            var own = Provider.CreateServer(new ConnectionProfile { Server = server, TrustServerCertificate = true, Auth = AuthMode.Password, UserName = login, Password = password });

            var roles = await admin.GetServerRolesAsync(None);
            Assert.Contains(roles, r => r.Name == "sysadmin" && r.Description.Length > 0);
            Assert.DoesNotContain(roles, r => r.Name == "public");
            await admin.ChangeServerRolesAsync(login, ["dbcreator", "processadmin"], [], None);
            await admin.ChangeServerRolesAsync(login, ["bulkadmin"], ["processadmin"], None);
            Assert.Equal(["bulkadmin", "dbcreator"], await admin.GetLoginRolesAsync(login, None));
            Assert.Equal("sql login, bulkadmin, dbcreator", (await Node(login)).Detail);
            await Assert.ThrowsAnyAsync<Exception>(() => admin.ChangeServerRolesAsync(login, ["setupadmin", "no_such_role"], ["dbcreator"], None));
            Assert.Equal(["bulkadmin", "dbcreator"], await admin.GetLoginRolesAsync(login, None));

            // An administrator can't lock themselves out, but can change their other roles, and someone else can remove them.
            await admin.ChangeServerRolesAsync(login, ["sysadmin"], [], None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => own.Admin.SetLoginEnabledAsync(login, false, None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => own.Admin.ChangeServerRolesAsync(login, [], ["sysadmin"], None));
            await own.Admin.ChangeServerRolesAsync(login, [], ["bulkadmin"], None);
            Assert.Equal(["dbcreator", "sysadmin"], await admin.GetLoginRolesAsync(login, None));
            await admin.ChangeServerRolesAsync(login, [], ["sysadmin"], None);

            await own.TestAsync(None);
            await admin.SetLoginEnabledAsync(login, false, None);
            Assert.True((await Node(login)).IsDisabled);
            await Assert.ThrowsAnyAsync<Exception>(() => own.TestAsync(None));
            await admin.SetLoginEnabledAsync(login, true, None);
            Assert.False((await Node(login)).IsDisabled);
            await own.TestAsync(None);

            var sa = (string)(await Scalar("SELECT SUSER_SNAME(0x01)"))!;
            Assert.True((await Node(sa)).IsBuiltIn);
            Assert.False((await Node(login)).IsBuiltIn);
            var users = await _server.Explorer.GetChildrenAsync(new ExplorerNode(NodeKind.Folder, "Users") { Key = "users", Database = _db }, None);
            Assert.True(users.Single(u => u.Title == "dbo").IsBuiltIn);
        }
        finally
        {
            await Run($"IF SUSER_ID({TsqlDialect.StringLiteral(login)}) IS NOT NULL DROP LOGIN {Provider.Dialect.Quote(login)}");
        }
    }

    [Fact]
    public async Task Fixes_missing_logins()
    {
        var login = _db + "_login";
        try
        {
            NewUserRequest Request(string database) => new(LoginSource.NewPassword, login) { Password = "Pa55-word-x", Database = database };
            await _server.Admin.CreateUserAsync(Request(_db), None);
            await Run("CREATE USER NoLogin WITHOUT LOGIN");
            Assert.Empty((await _server.Admin.GetMissingLoginsAsync(_db, None)).Users);

            // A login made again under the same name has a new identity, just like one on another server.
            await _server.Admin.DropLoginAsync(login, None);
            await _server.Admin.CreateUserAsync(Request(""), None);
            var missing = await _server.Admin.GetMissingLoginsAsync(_db, None);
            Assert.Equal([login], missing.Users);
            Assert.Contains(login, missing.Logins);
            await _server.Admin.AssignLoginsAsync(_db, [(login, login)], None);
            missing = await _server.Admin.GetMissingLoginsAsync(_db, None);
            Assert.Empty(missing.Users);
            Assert.DoesNotContain(login, missing.Logins);
        }
        finally
        {
            await Run($"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}]");
        }
    }

    [Fact]
    public async Task Renames_and_finds_dependencies()
    {
        await Run("CREATE PROCEDURE dbo.Caller AS EXEC GetProduct 1, 0");
        var found = await _server.Reports.GetDependenciesAsync(Obj("Product"), None);
        Assert.Contains(found, d => d is { UsesThis: true, Name: "dbo.vProduct", Type: "view", ByName: true });
        Assert.Contains(found, d => d is { UsesThis: true, Name: "dbo.GetProduct", Type: "procedure" });
        Assert.Contains(found, d => d is { UsesThis: false, Name: "dbo.Category", ByName: false });
        Assert.DoesNotContain(found, d => d.Name == "dbo.Product");
        Assert.Contains(await _server.Reports.GetDependenciesAsync(Obj("Category"), None), d => d is { UsesThis: true, Name: "dbo.Product", ByName: false });
        Assert.Contains(await _server.Reports.GetDependenciesAsync(Obj("GetProduct", NodeKind.Procedure), None), d => d is { UsesThis: true, Name: "dbo.Caller" });
        Assert.Contains(await _server.Reports.GetDependenciesAsync(Obj("Caller", NodeKind.Procedure), None), d => d is { UsesThis: false } && d.Name.EndsWith("GetProduct"));

        await _server.Admin.RenameObjectAsync(Obj("NoKey"), "භාණ්ඩ ]x'", None);
        Assert.Equal(0, await Scalar("SELECT COUNT(*) FROM dbo.[භාණ්ඩ ]]x']"));
        await _server.Admin.RenameObjectAsync(Obj("trProduct", NodeKind.Trigger), "trRenamed", None);
        await _server.Admin.RenameObjectAsync(Obj("vProduct", NodeKind.View), "vRenamed", None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _server.Admin.RenameObjectAsync(Obj("Product"), "dbo.Item", None));
        await Assert.ThrowsAnyAsync<Exception>(() => _server.Admin.RenameObjectAsync(Obj("Product"), "Category", None));
    }

    [Fact]
    public async Task Reports_space_and_slow_queries()
    {
        await Run("CREATE TABLE dbo.Big (Id int PRIMARY KEY, Filler char(4000) NOT NULL); INSERT dbo.Big SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), 'x' FROM sys.all_columns; CREATE INDEX IX_Big ON dbo.Big (Id) INCLUDE (Filler) WHERE Id < 100");
        var tables = await _server.Reports.GetTableSizesAsync(_db, None);
        Assert.Equal("Big", tables[0].Name);
        Assert.Equal(500, tables[0].Rows);
        Assert.InRange(tables[0].DataBytes, 2_000_000, 4_000_000);
        Assert.InRange(tables[0].IndexBytes, 400_000, 1_000_000);
        Assert.Equal(3, tables.Single(t => t.Name == "Product").Rows);
        var space = await _server.Reports.GetSpaceAsync(_db, None);
        Assert.InRange(space.DataUsedBytes, 1, space.DataBytes);
        Assert.InRange(space.LogUsedBytes, 1, space.LogBytes);
        Assert.Equal(space.DataBytes, (await _server.Reports.GetDatabaseSizesAsync(None)).Single(d => d.Name == _db).DataBytes);

        var slow = await _server.Reports.GetSlowQueriesAsync(None);
        Assert.NotEmpty(slow);
        Assert.All(slow, q => Assert.True(q.Runs > 0 && q.Sql.Length > 0));
    }

    private sealed class NoProgress : IProgress<ImportProgress>
    {
        public Action? Writing;
        public void Report(ImportProgress value) { if (!value.IsChecking) Writing?.Invoke(); }
    }

    private async Task<long> Import(string csv, string table, string[] columns, TableModel? create = null, DateOrder dates = DateOrder.YearFirst, Action<CancellationTokenSource>? whileWriting = null)
    {
        var path = Path.Combine(Path.GetTempPath(), "DBManagerTest_" + Guid.NewGuid().ToString("N") + ".csv");
        try
        {
            await File.WriteAllTextAsync(path, csv);
            using var cts = new CancellationTokenSource();
            var mappings = columns.Select((c, i) => new ImportMapping(i, c)).Where(m => m.Column.Length > 0).ToList();
            return await _server.Import.ImportAsync(new ImportRequest(Obj(table), new CsvSource(path, true), mappings, dates) { NewTable = create },
                new NoProgress { Writing = () => whileWriting?.Invoke(cts) }, cts.Token);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Imports_into_a_table()
    {
        var columns = await _server.Import.GetColumnsAsync(Obj("Product"), None);
        Assert.Equal(["ProductId", "Total"], columns.Where(c => c.ReadOnlyReason != null).Select(c => c.Name));
        Assert.True(columns.Single(c => c.Name == "Price").HasDefault);
        Assert.Equal("varchar", columns.Single(c => c.Name == "Tel").DataType);

        // A blank price takes the default. The trigger on the table must not get in the way.
        Assert.Equal(2, await Import("cat,skip,name,price,qty,made,code,photo\n10,x,සපත්තු,\"1,250.50\",,31/12/2025 10:30,ab,0x0102\n15,x,தமிழ்,,3,01/02/2025,,\n", "Product",
            ["CategoryId", "", "Name", "Price", "Qty", "Created", "Code", "Photo"], dates: DateOrder.DayFirst));
        var rows = (await Run("SELECT Name, Price, Qty, Created, RTRIM(Code), Photo FROM dbo.Product WHERE ProductId > 3 ORDER BY ProductId")).Results[0].Rows;
        Assert.Equal(["සපත්තු", 1250.50m, null, new DateTime(2025, 12, 31, 10, 30, 0), "ab", new byte[] { 1, 2 }], rows[0]);
        Assert.Equal(["தமிழ்", 0m, 3, new DateTime(2025, 2, 1), null, null], rows[1]);
    }

    [Fact]
    public async Task Import_checks_values_and_writes_all_or_nothing()
    {
        async Task Refuses(string expected, string csv, string table, params string[] columns)
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => Import(csv, table, columns));
            Assert.Contains(expected, ex.Message);
        }
        await Run("CREATE TABLE dbo.Strict (Id int NOT NULL PRIMARY KEY, D date, N decimal(5,2), V varchar(5), T nvarchar(3) NOT NULL, M datetime, S smallint, H decimal(38,10))");
        string[] all = ["Id", "D", "N", "V", "T", "M", "S", "H"];
        const string head = "a,b,c,d,e,f,g,h\n1,,,,x,,,\n";
        await Refuses("Line 3, Id: this can't be blank.", head + ",,,,x,,,\n", "Strict", all);
        await Refuses("Line 3, D: \"03/04/2025\" could be read two ways", head + "2,03/04/2025,,,x,,,\n", "Strict", all);
        await Refuses("only holds dates", head + "2,2025-01-01 10:00,,,x,,,\n", "Strict", all);
        await Refuses("1000 is too large for decimal(5,2)", head + "2,,1000,,x,,,\n", "Strict", all);
        await Refuses("Use a point for decimals", head + "2,,\"12,50\",,x,,,\n", "Strict", all);
        await Refuses("is too long. It needs 6 characters and there is room for 5", head + "2,,,abcdef,x,,,\n", "Strict", all);
        await Refuses("Change the column to nvarchar", head + "2,,,සිං,x,,,\n", "Strict", all);
        await Refuses("outside the dates a datetime", head + "2,,,,x,1700-01-01,,\n", "Strict", all);
        await Refuses("isn't a valid smallint", head + "2,,,,x,,70000,\n", "Strict", all);
        await Refuses("T needs a value in every row", "a\n1\n", "Strict", "Id");
        await Refuses("the server numbers it", "a,b\n1,x\n", "Category", "CategoryId", "Name");
        await Refuses("PRIMARY KEY", head + "1,,,,y,,,\n", "Strict", all);
        await Refuses("CK_Price", "a,b,c\n10,ok,5\n10,bad,-5\n", "Product", "CategoryId", "Name", "Price");
        await Refuses("There may be more.", "a,b\n" + string.Concat(Enumerable.Repeat("x,y\n", 50)), "Strict", "Id", "T");
        Assert.Equal(0, await Scalar("SELECT COUNT(*) FROM dbo.Strict"));
        Assert.Equal(3, await Scalar("SELECT COUNT(*) FROM dbo.Product"));

        Assert.Equal(1, await Import("a,b,c,d,e,f,g,h\n1,2025-01-01,999.994,abcde,සිං,2025-01-01 10:20:30,-5,1234567890123456789012345678.1234567891\n", "Strict", all));
        Assert.Equal("999.99 1234567890123456789012345678.1234567891", await Scalar("SELECT CONCAT(N, ' ', H) FROM dbo.Strict"));

        // Stopping after the first rows were sent leaves nothing behind.
        var many = "a,b\n" + string.Concat(Enumerable.Range(10, 12_000).Select(i => $"{i},x\n"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Import(many, "Strict", ["Id", "T"], whileWriting: c => c.Cancel()));
        Assert.Equal(1, await Scalar("SELECT COUNT(*) FROM dbo.Strict"));
        Assert.Equal(12_000, await Import(many, "Strict", ["Id", "T"]));
        Assert.Equal(12_001, await Scalar("SELECT COUNT(*) FROM dbo.Strict"));
    }

    [Fact]
    public async Task Imports_into_a_new_table()
    {
        TableModel Model() => new()
        {
            Schema = "dbo", Name = "New ]'1",
            Columns = [new ColumnModel { Name = "Id", DataType = "int", IsNullable = false, IsIdentity = true }, new ColumnModel { Name = "නම ]", DataType = "nvarchar(50)" }, new ColumnModel { Name = "When", DataType = "datetime2" }],
            Indexes = [new IndexModel { Name = "PK_New ]'1", Kind = IndexKind.PrimaryKey, IsUnique = true, IsClustered = true, Columns = [new IndexColumn("Id")] }],
        };
        const string exists = "SELECT COUNT(*) FROM sys.tables WHERE name = 'New ]''1'";
        await Assert.ThrowsAsync<ImportDataException>(() => Import("a,b\nx,nope\n", "New ]'1", ["නම ]", "When"], Model()));
        Assert.Equal(0, await Scalar(exists));
        Assert.Equal(3, await Import("a,b\nසිංහල,2025-01-02 03:04:05.1234567\n,\"\"\ny,\n", "New ]'1", ["නම ]", "When"], Model()));
        Assert.Equal(1, await Scalar(exists));
        Assert.Equal("1 සිංහල 2025-01-02 03:04:05.1234567", await Scalar("SELECT TOP 1 CONCAT(Id, N' ', [නම ]]], N' ', [When]) FROM dbo.[New ]]'1] ORDER BY Id"));
        await Assert.ThrowsAnyAsync<Exception>(() => Import("a\nx\n", "New ]'1", ["නම ]"], Model())); // already there
        Assert.Equal(3, await Scalar("SELECT COUNT(*) FROM dbo.[New ]]'1]"));
    }

    [Fact]
    public async Task Searches_names_code_and_values()
    {
        await Run("""
            CREATE TABLE dbo.[Od'd ]]T] ([Te'x]]t] nvarchar(max), V varchar(20), N int, M decimal(38,10), F float, R real, D datetime2, DT date, G uniqueidentifier, B varbinary(10), X xml, Old ntext)
            INSERT dbo.[Od'd ]]T] VALUES (REPLICATE(CAST(N'x' AS nvarchar(max)), 9000) + N'නිමල්100%', 'abc', 42, 42, 42, 42, '2025-03-04 10:20', '2025-03-04', '6F9619FF-8B86-D011-B42D-00C04FC964FF', 0x01, '<a>42</a>', N'old නිමල්')
            """);
        var search = _server.Search;
        var hits = await search.FindInCodeAsync(_db, "PRODUCT", None);
        Assert.Contains(hits, h => h is { Place: SearchPlace.Name, Object: { Name: "Product", Kind: NodeKind.Table } });
        Assert.Contains(hits, h => h is { Place: SearchPlace.Column, Object.Name: "Product" } && h.Detail == "ProductId (int)");
        Assert.Contains(hits, h => h is { Place: SearchPlace.Code, Object: { Name: "trProduct", Kind: NodeKind.Trigger } });
        Assert.Equal("Line 2: CREATE   PROCEDURE dbo.GetProduct @id int, @count int OUTPUT AS SELECT * FROM dbo.Product WHERE ProductId = @id; SET @count = @@ROWCOUNT",
            hits.Single(h => h is { Place: SearchPlace.Code, Object.Name: "GetProduct" }).Detail);
        Assert.Empty(await search.FindInCodeAsync(_db, "%", None)); // not a wildcard
        Assert.Empty(await search.FindInCodeAsync(_db, "සිංහල", None));

        async Task<List<SearchHit>> Values(string text, CancellationToken ct = default)
        {
            var found = new ValueRecorder();
            Assert.Empty(await search.FindValuesAsync(_db, text, found, ct));
            // Each result opens the rows it counted.
            foreach (var hit in found.Hits)
            {
                Assert.Single((await Run(hit.Sql!)).Results[0].Rows);
                Assert.True(Provider.Dialect.Analyze(hit.Sql!).IsReadOnly);
            }
            return found.Hits;
        }
        static string[] Columns(List<SearchHit> hits) => hits.Select(h => h.Detail[..h.Detail.IndexOf(':')]).Order(StringComparer.Ordinal).ToArray();
        var text = await Values("නිමල්");
        Assert.Equal(["Old", "Te'x]t"], Columns(text));
        Assert.Contains("නිමල්100%", text.Single(h => h.Detail.StartsWith("Te")).Detail);
        Assert.Equal(["V"], Columns(await Values("BC")));
        Assert.Equal(["F", "M", "N", "R"], Columns(await Values("42")));
        Assert.Equal(["D", "DT"], Columns(await Values("2025-03-04")));
        Assert.Equal(["G"], Columns(await Values("6f9619ff-8b86-d011-b42d-00c04fc964ff")));
        Assert.Equal(["Name"], Columns(await Values("sandal")));
        Assert.Empty(await Values("it's ] not [ here"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Values("x", new CancellationToken(true)));
    }

    private sealed class ValueRecorder : IProgress<ValueSearchProgress>
    {
        public readonly List<SearchHit> Hits = [];
        public void Report(ValueSearchProgress value) => Hits.AddRange(value.Found);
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
