# DBManager

Portable SQL Server client (a light SSMS alternative): WPF, .NET 10, shipped as one exe. `README.md` has the features, shortcuts and
known limits. Keep it in step when behaviour changes.

## Commands

```powershell
dotnet build
dotnet test --filter "FullyQualifiedName!~InstanceTests"      # no SQL Server needed
dotnet test --filter "FullyQualifiedName~DefaultInstanceTests" # needs localhost, Windows login allowed to create databases
dotnet test                                                    # also needs localhost\SQL2025
.\publish.ps1                                                  # both exes into artifacts\ (gitignored)
```

- Warnings are errors, and nullable is on (`Directory.Build.props`).
- Package versions live only in `Directory.Packages.props`. Each runtime package makes the exe bigger, so avoid adding any: the xlsx
  writer and reader are hand-written for this reason.
- `publish.ps1` fails if the output is more than a single file.

## Layout

| Path | Role |
|---|---|
| `src/DBManager.Core` | Contracts, models, lexer, completion, import files, export, settings. No database driver, no UI |
| `src/DBManager.SqlServer` | All T-SQL and SqlClient code |
| `src/DBManager.Desktop` | WPF app, plain code-behind (no MVVM framework or DI) |
| `tests/DBManager.Tests` | xUnit: unit tests, XAML loading tests, SQL Server integration tests |

Start with `Core/Contracts.cs` and `Core/Models.cs`; they describe the whole system.

- `IDbProvider` creates an `IDbServer`, which exposes `Explorer`, `Scripter`, `Designer`, `DataEditor`, `Backup`, `Admin`, `Reports`, `Search`, `Import` and query sessions.
- `Desktop/Services/AppServices.cs` is the only place in the app that names an engine. Hide unsupported features with
  `connection.Can(DbCapabilities.X)`.
- `ServerConnection` is one connected server, shared by the tree and its tabs. It caches completion names, so call `ForgetSchemas()` after
  anything that changes the schema.
- Each tab is a `UserControl` implementing `IDocument` (Query, Data, Designer, Search, Activity). `MainWindow` owns the tabs, tree and context menus.
- Small dialogs are built in code in `Dialogs/SimpleDialogs.cs`. Larger ones have XAML. Brushes and styles are in `Theme.xaml`.

## Rules the code depends on

**Connections**
- Pooling is off on purpose: a pooled connection stays attached to its database and blocks restore, rename and drop.
- Services open a connection per call. Only `SqlServerSession` (one per query tab) stays open, so temp tables, SET options and
  transactions survive between runs.

**Running queries**
- `SqlServerSession.Execute` is synchronous on a background thread, because SqlClient reads large rows faster that way.
- `IQuerySink` calls arrive on that thread. `QueryDocument` queues them and drains the queue on a 100 ms UI timer. Never touch controls
  directly from a sink method.
- At the row limit, reading stops but the batch is not cancelled, so later statements still run.
- Error lines are relative to the batch: the session adds the batch's start line, and `QueryDocument` adds the selection's offset.

**SQL text**
- Use `SqlLexer` to inspect SQL, never regex or `Contains` on raw text. Strings, comments and quoted names must not look like code.
- Quote names with `Dialect.Quote` / `QualifiedName`, and pass values as parameters. `TsqlDialect.StringLiteral` is for places that
  don't take parameters, such as `MOVE`.
- `Analyze` is conservative: anything not recognised as a plain read counts as a write.
- `TsqlStatements` finds statement boundaries for Run statement. When unsure it must take more, never split a condition or WHERE from its
  statement. Add a case to `StatementTests` for every new rule.
- Generated SQL uses `\r\n`.

**Data safety**
- Row edits save in one transaction. Updates and deletes match on key plus original values (or rowversion), and must affect exactly one
  row, otherwise everything rolls back.
- Designer scripts run under `XACT_ABORT` in one transaction. `Blockers` stop a change; `Warnings` only inform.
- Imports check every value before writing, then bulk copy in one transaction. `IImportSource.ReadRows` runs several times and must stream, so never
  load a whole file. A value that would be changed silently (lost leading zeros, unclear dates, letters varchar can't hold) must be refused or kept as text.
- Anything a table script or the designer can't reproduce must be added to `TableModel.Unsupported` in `TableReader`.
- Restoring over, or deleting, a database requires typing its name. Restore must always end in MULTI_USER, including after failure or cancel.
- The read-only flag guards against accidents and isn't a security boundary. New actions that write need `writable` in the menu or
  `Ui.CheckWritable`.
- Query tabs are kept encrypted in `tabs.json` (`MainWindow.Tabs.cs`), so closing doesn't ask about unsaved text. If saving them fails, it must
  ask. Only the app holding `tabs.lock` may write the file.
- Passwords are stored only through DPAPI. Scripts containing "password" are never written to history.

**Values**
- Format through `ValueFormatter` and parse with the invariant culture. Typed dates must be year-first.
- Decimals over 28 digits are `SqlDecimal`; spatial types and hierarchyid are raw bytes.
- Sinhala and Tamil text must survive everywhere (hence NVARCHAR parameters and a UTF-8 BOM in CSV files).

**UI**
- Wrap async event handlers in `Ui.Run(async () => ..., "Couldn't ...")`, which logs and shows errors.
- User-facing text is short, plain English that says what to do next. No jargon or exclamation marks; British spelling ("Colour").
- Give controls an `AutomationProperties.Name`.
- Comments explain why, not what.

## Tests

- New window or document: add it to `WindowTests.Every_window_loads`, since XAML mistakes only appear at creation.
- New SQL Server behaviour: add a test to the abstract `SqlServerTests`, which runs once per instance. Each test gets its own
  `DBManagerTest_*` database. Never touch any other database.

## Known gaps

- README lists what isn't supported yet (identity or formula changes, column permissions, striped backups, SQL Agent, plan viewer).
- Only SQL Server exists. A second engine also needs an engine selector in `ConnectWindow`.
- The designer keeps CHECK constraints but doesn't show or edit them, so dropping a column used by one fails and rolls back.
- Changing an index in the designer rebuilds it without fill factor, compression or similar options, and a disabled index comes back enabled.
- Execution plans are only offered as `.sqlplan` files to save.
- Import can't write identity columns or update existing rows, and doesn't read `.xls`.
- `AppSettings` has no settings screen; `MaxRows` is edited in `settings.json`.
