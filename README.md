# DBManager

A lightweight, portable alternative to SSMS. One exe, nothing to install. SQL Server is supported now; the code is
structured so PostgreSQL, MySQL and SQLite can be added.

## Get it

```powershell
.\publish.ps1
```

| File in `artifacts\` | Needs on the PC |
|---|---|
| `DBManager.exe` | 64-bit Windows 10 or 11 |
| `DBManager-small.exe` | The same, plus the .NET 10 Desktop Runtime |

Building needs the .NET 10 SDK.

## What it does

- **Connections:** Windows or SQL Server login, saved with encrypted passwords. Give each server a colour, and mark production as read-only.
- **Object Explorer:** databases, tables, columns, keys, indexes, triggers, views, procedures, functions, users and logins. Right-click for actions.
- **Users:** right-click Logins, or Users in a database, to create a login, give it access to a database and choose its roles. Right-click
  a user to change its roles and permissions, or a login to change its server roles, or disable or enable it. Both can be deleted or given
  a new password. After restoring from another server, Fix missing logins reconnects users to their logins.
- **Rename** tables, views, procedures, functions and triggers, after seeing what uses them. Dependencies shows this at any time.
- **Disk use and slowest queries:** right-click a server or database to see what takes up space and time.
- **Search** a database for names, text inside procedures and other code, or a value in any table. Text matches any part of a value; numbers
  and dates (yyyy-MM-dd) must match exactly. Binary, XML and time columns aren't searched.
- **Tabs come back:** closing the app keeps your query tabs, saved or not, and a crash loses a few seconds of typing at most. Connect to the
  same server to open them again.
- **Queries:** several result grids, messages, `GO` batches, error lines you can double-click, stop, completion, execution plans saved as `.sqlplan`, history.
- **Backup and restore:** full, differential and log backups with progress and verification; restore as a copy or over an existing database.
- **Edit rows:** changes are saved together or not at all, and someone else's change to the same row is never overwritten.
- **Table designer:** shows the script before running it, and undoes everything if any step fails.
- **Script objects** as CREATE, ALTER, DROP, SELECT, INSERT, UPDATE, DELETE or EXEC.
- **Export** results to Excel, CSV, JSON or INSERT statements.
- **Import** a CSV or Excel (.xlsx) file into a table, or into a new one with suggested column types: right-click a database, Tables or a table.
  Every value is checked first, and problems are listed by line and column. Either all rows are imported or none.
- **Activity:** sessions, blocking, and ending a session.

## Shortcuts

| Keys | Action |
|---|---|
| F5 or Ctrl+Enter | Run the selection, or everything |
| Ctrl+Shift+Enter | Run only the statement at the cursor. An `IF`, a loop or a `BEGIN...END` block runs as a whole |
| Esc | Stop |
| Ctrl+Shift+F | Search a database |
| Ctrl+Space | Suggestions (Enter or Tab accepts) |
| Ctrl+/ | Comment or uncomment lines |
| Ctrl+F | Find |
| Ctrl+mouse wheel | Text size |
| Ctrl+N, Ctrl+O, Ctrl+S, Ctrl+W | New, open, save, close tab |
| Ctrl+0 | Set a cell to NULL when editing rows |

## Good to know

- **Settings** are in `%AppData%\DBManager`. To keep them with the exe instead, for example on a USB stick, create a folder named
  `DBManagerData` beside it. Passwords are encrypted for one Windows user on one PC, so enter them again elsewhere.
- **Backup paths are on the server**, not on your PC, because SQL Server itself writes the file.
- **Read-only connections** protect against accidents, not attackers. For real protection, use a login with limited rights.
- **Results stop at 100,000 rows** each, and the app says when that happens. Change `MaxRows` in `settings.json`.
- **Blank cells in an import** become the column's default, or NULL. In a text column that allows neither, they become empty text.
- **Open tabs** are kept in `tabs.json`, encrypted like passwords. If two copies of the app are open, only the first keeps its tabs; the second
  asks about unsaved work when it closes.
- **Query history** is stored as plain text. Scripts that mention a password are never stored.
- **Not supported yet:** changing identity or formulas on existing columns, permissions on single columns, backups split over several files,
  SQL Agent, and a graphical plan viewer. Table scripts list anything they leave out, such as partitioning.

## Code

| Project | Holds |
|---|---|
| `src/DBManager.Core` | Engine-independent contracts, import file readers, export, completion, settings |
| `src/DBManager.SqlServer` | Everything specific to SQL Server |
| `src/DBManager.Desktop` | The WPF app |
| `tests/DBManager.Tests` | Unit tests, and integration tests against `localhost` and `localhost\SQL2025` |

`dotnet test` creates and deletes its own `DBManagerTest_*` databases and logins, and touches nothing else.

**Adding an engine:** create a project that implements `IDbProvider` and its services from `Contracts.cs`, then add it to
`AppServices.Providers`. The connection window needs an engine selector at that point. `Capabilities` hides features the engine doesn't have.
