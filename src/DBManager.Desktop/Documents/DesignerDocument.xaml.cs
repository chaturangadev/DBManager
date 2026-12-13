using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using DBManager.Core;
using DBManager.Desktop.Dialogs;
using DBManager.Desktop.Services;

namespace DBManager.Desktop.Documents;

/// <summary>Turns "A, [B C] DESC" into column names and back.</summary>
public static class ColumnList
{
    public static string Format(IEnumerable<IndexColumn> columns, ISqlDialect d) =>
        string.Join(", ", columns.Select(c => d.QuoteIfNeeded(c.Name) + (c.Descending ? " DESC" : "")));

    public static string Format(IEnumerable<string> columns, ISqlDialect d) => string.Join(", ", columns.Select(d.QuoteIfNeeded));

    public static List<IndexColumn> Parse(string text)
    {
        var result = new List<IndexColumn>();
        var name = new List<string>();
        var descending = false;
        foreach (var t in SqlLexer.Tokenize(text))
        {
            if (t.IsSymbol(text, ',')) Flush();
            else if (name.Count > 0 && t.Is(text, "DESC")) descending = true;
            else if (name.Count > 0 && t.Is(text, "ASC")) descending = false;
            else name.Add(t.Name(text));
        }
        Flush();
        return result;

        void Flush()
        {
            if (name.Count > 0) result.Add(new IndexColumn(string.Join(" ", name), descending));
            name.Clear();
            descending = false;
        }
    }
}

public sealed class ColumnRow(ColumnModel model, bool isKey, IReadOnlyList<string> types, Action changed, Action<string, string> renamed) : Observable
{
    private bool _isKey = isKey;

    public ColumnModel Model { get; } = model;
    public IReadOnlyList<string> Types { get; } = types;
    public bool IsRegular => Model.ComputedExpression == null;

    public string Name
    {
        get => Model.Name;
        set
        {
            value = value.Trim();
            if (value == Model.Name) return;
            var old = Model.Name;
            Model.Name = value;
            if (old.Length > 0 && value.Length > 0) renamed(old, value);
            Notify(nameof(Name));
        }
    }

    public string DataType { get => Model.DataType; set { if (value != Model.DataType) { Model.DataType = value ?? ""; Notify(nameof(DataType)); } } }

    public bool IsKey
    {
        get => _isKey;
        set
        {
            if (!Set(ref _isKey, value)) return;
            if (value) Model.IsNullable = false;
            Notify(nameof(IsNullable));
        }
    }

    public bool IsNullable { get => Model.IsNullable; set { Model.IsNullable = value; Notify(nameof(IsNullable)); } }

    public bool IsIdentity
    {
        get => Model.IsIdentity;
        set
        {
            Model.IsIdentity = value;
            if (value) Model.IsNullable = false;
            Notify(nameof(IsIdentity));
            Raise(nameof(IsNullable));
        }
    }

    public string Default
    {
        get => Model.DefaultExpression ?? "";
        set { Model.DefaultExpression = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); Notify(nameof(Default)); }
    }

    public string Formula
    {
        get => Model.ComputedExpression ?? "";
        set
        {
            Model.ComputedExpression = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            Notify(nameof(Formula));
            Raise(nameof(IsRegular));
        }
    }

    private void Notify(string name)
    {
        Raise(name);
        changed();
    }
}

public sealed class IndexRow(IndexModel model, ISqlDialect dialect, Action changed) : Observable
{
    public IndexModel Model { get; } = model;
    public bool IsPlainIndex => Model.Kind == IndexKind.Index;
    public string KindText => Model.Kind switch { IndexKind.PrimaryKey => "Primary key", IndexKind.UniqueConstraint => "Unique key", _ => "Index" };
    public string Name { get => Model.Name; set { Model.Name = value.Trim(); changed(); } }
    public string Columns { get => ColumnList.Format(Model.Columns, dialect); set { Model.Columns = ColumnList.Parse(value); Notify(); } }
    public string Includes { get => ColumnList.Format(Model.Includes, dialect); set { Model.Includes = ColumnList.Parse(value).ConvertAll(c => c.Name); Notify(); } }
    public bool IsUnique { get => Model.IsUnique; set { Model.IsUnique = value; changed(); } }
    public bool IsClustered { get => Model.IsClustered; set { Model.IsClustered = value; changed(); } }
    public string Filter { get => Model.Filter ?? ""; set { Model.Filter = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); changed(); } }

    private void Notify()
    {
        Refresh();
        changed();
    }

    public void Refresh()
    {
        Raise(nameof(Columns));
        Raise(nameof(Includes));
    }
}

public sealed class ForeignKeyRow(ForeignKeyModel model, ISqlDialect dialect, Action changed) : Observable
{
    public ForeignKeyModel Model { get; } = model;
    public static IReadOnlyList<string> Actions { get; } = ["NO ACTION", "CASCADE", "SET NULL", "SET DEFAULT"];
    public string Name { get => Model.Name; set { Model.Name = value.Trim(); changed(); } }
    public string Columns { get => ColumnList.Format(Model.Columns, dialect); set { Model.Columns = ColumnList.Parse(value).ConvertAll(c => c.Name); Notify(nameof(Columns)); } }

    public string Table
    {
        get => Model.ReferencedTable.Length == 0 ? "" : $"{dialect.QuoteIfNeeded(Model.ReferencedSchema)}.{dialect.QuoteIfNeeded(Model.ReferencedTable)}";
        set
        {
            var parts = SqlLexer.Tokenize(value).Where(t => !t.IsSymbol(value, '.')).Select(t => t.Name(value)).ToList();
            Model.ReferencedTable = parts.Count > 0 ? parts[^1] : "";
            Model.ReferencedSchema = parts.Count > 1 ? parts[^2] : "dbo";
            Notify(nameof(Table));
        }
    }

    public string ReferencedColumns
    {
        get => ColumnList.Format(Model.ReferencedColumns, dialect);
        set { Model.ReferencedColumns = ColumnList.Parse(value).ConvertAll(c => c.Name); Notify(nameof(ReferencedColumns)); }
    }

    public string OnDelete { get => Model.OnDelete; set { Model.OnDelete = value; changed(); } }
    public string OnUpdate { get => Model.OnUpdate; set { Model.OnUpdate = value; changed(); } }

    private void Notify(string name)
    {
        Raise(name);
        changed();
    }

    public void Refresh() => Raise(nameof(Columns));
}

public partial class DesignerDocument : UserControl, IDocument
{
    private readonly ObservableCollection<ColumnRow> _columns = [];
    private readonly ObservableCollection<IndexRow> _indexes = [];
    private readonly ObservableCollection<ForeignKeyRow> _foreignKeys = [];
    private DbObjectRef? _table;
    private TableModel? _original;
    private bool _loading;

    public DesignerDocument(ServerConnection connection, string database, DbObjectRef? table)
    {
        InitializeComponent();
        Connection = connection;
        Database = database;
        _table = table;
        ColorBar.Background = connection.ColorBrush;
        ColumnGrid.ItemsSource = _columns;
        IndexGrid.ItemsSource = _indexes;
        ForeignKeyGrid.ItemsSource = _foreignKeys;
        if (table == null)
        {
            _loading = true;
            SchemaBox.Text = "dbo";
            _loading = false;
            AddColumn(new ColumnModel { Name = "Id", DataType = "int", IsNullable = false, IsIdentity = true }, isKey: true);
            AddColumn(new ColumnModel { Name = "Name", DataType = "nvarchar(100)", IsNullable = false }, isKey: false);
            IsDirty = false;
        }
        Loaded += OnFirstLoaded;
    }

    private void OnFirstLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnFirstLoaded;
        if (_table != null) Ui.Run(LoadAsync, $"Couldn't open {_table.Name}");
        else NameBox.Focus();
    }

    public ServerConnection Connection { get; }
    public string Title => _table != null ? $"{_table.Name} (design)" : string.IsNullOrWhiteSpace(NameBox.Text) ? "New table" : $"{NameBox.Text} (design)";
    public string Database { get; }
    public bool IsDirty { get; private set; }
    public event EventHandler? StateChanged;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public async Task<bool> CanCloseAsync() => !IsDirty ||
        Ui.AskSave($"Save changes to {Title}?") switch { true => await SaveAsync(), false => true, null => false };

    private void Changed()
    {
        if (_loading) return;
        IsDirty = true;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task LoadAsync()
    {
        var model = await Connection.Server.Designer.LoadAsync(_table!, CancellationToken.None);
        _loading = true;
        _original = model.Clone();
        SchemaBox.Text = model.Schema;
        NameBox.Text = model.Name;
        SchemaBox.IsEnabled = NameBox.IsEnabled = false;
        _columns.Clear();
        _indexes.Clear();
        _foreignKeys.Clear();
        var key = model.Indexes.FirstOrDefault(i => i.Kind == IndexKind.PrimaryKey)?.Columns.Select(c => c.Name).ToHashSet() ?? [];
        foreach (var c in model.Columns) AddColumn(c, key.Contains(c.Name));
        foreach (var i in model.Indexes) _indexes.Add(new IndexRow(i, Connection.Dialect, Changed));
        foreach (var f in model.ForeignKeys) _foreignKeys.Add(new ForeignKeyRow(f, Connection.Dialect, Changed));
        NoticeBar.Visibility = model.Unsupported.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NoticeText.Text = $"This table also has: {string.Join("; ", model.Unsupported)}. The designer doesn't show or change these. An index you change is rebuilt without its special options.";
        IsDirty = false;
        _loading = false;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private ColumnRow AddColumn(ColumnModel column, bool isKey)
    {
        var row = new ColumnRow(column, isKey, Connection.Server.Designer.CommonDataTypes, Changed, RenameInKeys);
        _columns.Add(row);
        return row;
    }

    private void RenameInKeys(string old, string now)
    {
        bool Same(string name) => name.Equals(old, StringComparison.OrdinalIgnoreCase);
        foreach (var i in _indexes)
        {
            i.Model.Columns = i.Model.Columns.ConvertAll(c => Same(c.Name) ? c with { Name = now } : c);
            i.Model.Includes = i.Model.Includes.ConvertAll(c => Same(c) ? now : c);
            i.Refresh();
        }
        foreach (var f in _foreignKeys)
        {
            f.Model.Columns = f.Model.Columns.ConvertAll(c => Same(c) ? now : c);
            f.Refresh();
        }
    }

    private TableModel BuildModel()
    {
        var model = new TableModel
        {
            Database = Database, Schema = SchemaBox.Text.Trim(), Name = NameBox.Text.Trim(),
            Columns = _columns.Select(c => c.Model.Clone()).ToList(),
            Indexes = _indexes.Select(i => i.Model.Clone()).ToList(),
            ForeignKeys = _foreignKeys.Select(f => f.Model.Clone()).ToList(),
            Checks = _original?.Checks ?? [],
        };
        foreach (var i in model.Indexes.Where(i => i.Kind != IndexKind.Index)) i.IsUnique = true;

        // The Key tick boxes decide which columns are in the primary key; the Indexes tab decides their order.
        var ticked = _columns.Where(c => c.IsKey).Select(c => c.Model.Name).ToList();
        var key = model.Indexes.FirstOrDefault(i => i.Kind == IndexKind.PrimaryKey);
        if (ticked.Count == 0)
        {
            if (key != null) model.Indexes.Remove(key);
        }
        else if (key == null)
        {
            model.Indexes.Insert(0, new IndexModel
            {
                Name = "PK_" + model.Name, Kind = IndexKind.PrimaryKey, IsUnique = true, IsClustered = !model.Indexes.Any(i => i.IsClustered),
                Columns = ticked.ConvertAll(c => new IndexColumn(c)),
            });
        }
        else
        {
            key.Columns.RemoveAll(c => !ticked.Contains(c.Name, StringComparer.OrdinalIgnoreCase));
            key.Columns.AddRange(ticked.Where(t => !key.Columns.Any(c => c.Name.Equals(t, StringComparison.OrdinalIgnoreCase))).Select(t => new IndexColumn(t)));
        }
        return model;
    }

    public async Task<bool> SaveAsync()
    {
        foreach (var grid in new[] { ColumnGrid, IndexGrid, ForeignKeyGrid }) grid.CommitEdit(DataGridEditingUnit.Row, true);
        ApplyButton.Focus(); // a data type still being typed is stored when its box loses focus
        var model = BuildModel();
        var script = Connection.Server.Designer.BuildScript(_original, model);
        if (!script.HasChanges && script.Blockers.Count == 0)
        {
            Ui.ShowInfo("There is nothing to save.", "No changes");
            IsDirty = false;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        var dialog = new ScriptWindow(script, () => Connection.Server.Designer.ApplyAsync(Database, script, CancellationToken.None)) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return false;
        Connection.ForgetSchemas();
        _table = new DbObjectRef(Database, model.Schema, model.Name, NodeKind.Table);
        await LoadAsync();
        return true;
    }

    private void OnApply(object sender, RoutedEventArgs e) => Ui.Run(SaveAsync, "Couldn't save the table");
    private void OnNameChanged(object sender, TextChangedEventArgs e) => Changed();

    private void OnAddColumn(object sender, RoutedEventArgs e)
    {
        var row = AddColumn(new ColumnModel { DataType = "nvarchar(50)" }, false);
        Changed();
        ColumnGrid.SelectedItem = row;
        ColumnGrid.ScrollIntoView(row);
        ColumnGrid.Focus();
        ColumnGrid.CurrentCell = new DataGridCellInfo(row, ColumnGrid.Columns[0]);
        ColumnGrid.BeginEdit();
    }

    private void OnRemoveColumn(object sender, RoutedEventArgs e) => Remove(ColumnGrid, _columns);

    private void OnAddIndex(object sender, RoutedEventArgs e)
    {
        var row = new IndexRow(new IndexModel { Name = $"IX_{NameBox.Text.Trim()}_{_indexes.Count + 1}" }, Connection.Dialect, Changed);
        _indexes.Add(row);
        IndexGrid.SelectedItem = row;
        Changed();
    }

    private void OnRemoveIndex(object sender, RoutedEventArgs e)
    {
        if (IndexGrid.SelectedItem is IndexRow { Model.Kind: IndexKind.PrimaryKey })
            foreach (var c in _columns) c.IsKey = false;
        Remove(IndexGrid, _indexes);
    }

    private void OnAddForeignKey(object sender, RoutedEventArgs e)
    {
        var row = new ForeignKeyRow(new ForeignKeyModel { Name = $"FK_{NameBox.Text.Trim()}_{_foreignKeys.Count + 1}" }, Connection.Dialect, Changed);
        _foreignKeys.Add(row);
        ForeignKeyGrid.SelectedItem = row;
        Changed();
    }

    private void OnRemoveForeignKey(object sender, RoutedEventArgs e) => Remove(ForeignKeyGrid, _foreignKeys);

    private void Remove<T>(DataGrid grid, ObservableCollection<T> rows) where T : class
    {
        grid.CancelEdit(DataGridEditingUnit.Row);
        if (grid.SelectedItem is not T row) return;
        rows.Remove(row);
        Changed();
    }
}
