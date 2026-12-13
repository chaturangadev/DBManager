using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using DBManager.Core;
using DBManager.Desktop.Services;

namespace DBManager.Desktop.Documents;

public enum RowState { Unchanged, Added, Changed, Deleted }

/// <summary>One editable row. Edits stay here until the user saves.</summary>
public sealed class EditRow(ITableDataEditor editor, IReadOnlyList<EditColumn> columns, object?[]? original, Action changed) : Observable
{
    private readonly bool[] _touched = new bool[columns.Count];
    private bool _deleted;
    private string? _error;

    public object?[] Original { get; } = original ?? new object?[columns.Count];
    public object?[] Current { get; } = (object?[]?)original?.Clone() ?? new object?[columns.Count];
    public bool IsNew { get; } = original == null;

    /// <summary>Text for display. New rows show which values the server will fill in.</summary>
    public EditRowDisplay Display => new(this);
    public string? Error { get => _error; set => Set(ref _error, value); }

    public bool IsDeleted
    {
        get => _deleted;
        set { if (Set(ref _deleted, value)) Changed(); }
    }

    public RowState State => _deleted ? RowState.Deleted : IsNew ? RowState.Added : _touched.Any(t => t) ? RowState.Changed : RowState.Unchanged;
    public bool IsUntouched(int i) => !_touched[i];
    public string TypeOf(int i) => columns[i].DataType;

    /// <summary>Text while editing. Setting it throws FormatException for invalid input, which the grid shows on the cell.</summary>
    public string this[int i]
    {
        get => Current[i] == null ? "" : ValueFormatter.Format(Current[i], columns[i].DataType);
        set
        {
            if (value == this[i]) return; // leaving a NULL cell alone keeps it NULL
            SetValue(i, editor.Parse(columns[i], value));
        }
    }

    public void SetValue(int i, object? value)
    {
        if (columns[i].IsReadOnly) return;
        Current[i] = value;
        _touched[i] = IsNew || !SameValue(value, Original[i]);
        Error = null;
        Changed();
    }

    private static bool SameValue(object? a, object? b) => a is byte[] x && b is byte[] y ? x.AsSpan().SequenceEqual(y) : Equals(a, b);

    private void Changed()
    {
        Raise(Binding.IndexerName);
        Raise(nameof(Display));
        Raise(nameof(State));
        changed();
    }

    public RowChange? ToChange() => State switch
    {
        RowState.Added => new RowChange(RowChangeKind.Insert, Original, Current, _touched),
        RowState.Changed => new RowChange(RowChangeKind.Update, Original, Current, _touched),
        RowState.Deleted when !IsNew => new RowChange(RowChangeKind.Delete, Original, Current, _touched),
        _ => null,
    };
}

public sealed class EditRowDisplay(EditRow row)
{
    /// <summary>Null when the cell should look dimmed.</summary>
    public EditCell this[int i] => row.IsNew && row.IsUntouched(i) ? new EditCell("(default)", true)
        : new EditCell(ValueFormatter.FormatForGrid(row.Current[i], row.TypeOf(i)), row.Current[i] == null);
}

public sealed record EditCell(string Text, bool IsDim);

/// <summary>Shows NULL and shortened text while reading, and the exact value while editing.</summary>
internal sealed class EditColumnView(int index, Style style) : DataGridTextColumn
{
    protected override FrameworkElement GenerateElement(DataGridCell cell, object dataItem)
    {
        var text = new TextBlock { Style = style };
        text.SetBinding(TextBlock.TextProperty, new Binding($"Display[{index}].Text") { Mode = BindingMode.OneWay });
        return text;
    }
}

public partial class DataDocument : UserControl, IDocument
{
    private readonly DbObjectRef _table;
    private EditTable? _data;
    private ObservableCollection<EditRow> _rows = [];
    private bool _busy;

    public DataDocument(ServerConnection connection, DbObjectRef table)
    {
        InitializeComponent();
        Connection = connection;
        _table = table;
        ColorBar.Background = connection.ColorBrush;
        Loaded += OnFirstLoaded;
    }

    private void OnFirstLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnFirstLoaded;
        Ui.Run(LoadAsync, $"Couldn't open {_table.Name}");
    }

    public ServerConnection Connection { get; }
    public string Title => $"{_table.Name} (edit)";
    public string Database => _table.Database;
    public bool IsDirty => _rows.Any(r => r.ToChange() != null);
    public event EventHandler? StateChanged;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public async Task<bool> CanCloseAsync() => !IsDirty ||
        Ui.AskSave($"Save changes to the rows of {_table.Name}?") switch { true => await SaveAsync(), false => true, null => false };

    private async Task LoadAsync()
    {
        if (_busy) return;
        if (!int.TryParse(TopBox.Text, out var top) || top is < 1 or > 10_000)
        {
            Ui.ShowInfo("Enter a number of rows between 1 and 10,000.", "Rows");
            return;
        }
        _busy = true;
        RefreshButton.IsEnabled = false;
        StatusText.Text = "Loading...";
        try
        {
            var first = _data == null;
            _data = await Connection.Server.DataEditor.LoadAsync(_table, top, FilterBox.Text, CancellationToken.None);
            _rows = new ObservableCollection<EditRow>(_data.Rows.Select(r => new EditRow(Connection.Server.DataEditor, _data.Columns, r, OnRowsChanged)));
            if (first) BuildColumns(_data);
            Grid.ItemsSource = _rows;
            var locked = _data.ReadOnlyReason != null;
            Grid.IsReadOnly = locked;
            AddButton.IsEnabled = DeleteButton.IsEnabled = !locked;
            NoticeBar.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
            NoticeText.Text = _data.ReadOnlyReason;
        }
        catch
        {
            StatusText.Text = "Couldn't load the rows";
            throw;
        }
        finally
        {
            _busy = false;
            RefreshButton.IsEnabled = true;
        }
        OnRowsChanged();
    }

    private void BuildColumns(EditTable data)
    {
        for (var i = 0; i < data.Columns.Count; i++)
        {
            var c = data.Columns[i];
            var style = new Style(typeof(TextBlock), ResultGrid.CellStyle(i, c.DataType, "Current"));
            style.Triggers.Clear();
            var dim = new DataTrigger { Binding = new Binding($"Display[{i}].IsDim"), Value = true };
            dim.Setters.Add(new Setter(TextBlock.ForegroundProperty, FindResource("MutedBrush")));
            dim.Setters.Add(new Setter(TextBlock.FontStyleProperty, FontStyles.Italic));
            style.Triggers.Add(dim);

            var longest = data.Rows.Take(100).Select(r => ValueFormatter.FormatForGrid(r[i], c.DataType, 60).Length).Append(c.Name.Length + 2).Max();
            Grid.Columns.Add(new EditColumnView(i, style)
            {
                Header = new TextBlock
                {
                    Text = (c.IsKey ? "🔑 " : "") + c.Name,
                    ToolTip = $"{c.DataType}, {(c.IsNullable ? "null allowed" : "required")}{(c.ReadOnlyReason != null ? "\n" + c.ReadOnlyReason : "")}",
                },
                Binding = new Binding($"[{i}]") { ValidatesOnExceptions = true, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus },
                IsReadOnly = c.IsReadOnly, Width = Math.Clamp(longest * 7.2 + 20, 60, 380),
            });
        }
    }

    private void OnRowsChanged()
    {
        if (_data == null) return;
        var changes = _rows.Count(r => r.ToChange() != null);
        SaveButton.IsEnabled = DiscardButton.IsEnabled = changes > 0;
        StatusText.Text = changes > 0 ? $"{changes:N0} unsaved change{(changes == 1 ? "" : "s")}" : $"{_rows.Count:N0} rows";
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> SaveAsync()
    {
        if (_data == null || _busy) return false;
        if (!Grid.CommitEdit(DataGridEditingUnit.Row, true))
        {
            Ui.ShowInfo("Correct the value marked in red first, or press Esc to undo it.", "Can't save yet");
            return false;
        }
        var pending = _rows.Select(r => (Row: r, Change: r.ToChange())).Where(x => x.Change != null).ToList();
        if (pending.Count == 0) return true;
        _busy = true;
        SaveButton.IsEnabled = false;
        StatusText.Text = "Saving...";
        try
        {
            await Connection.Server.DataEditor.SaveAsync(_table, _data.Columns, pending.Select(p => p.Change!).ToList(), CancellationToken.None);
        }
        catch (RowSaveException ex)
        {
            var row = pending[ex.ChangeIndex].Row;
            row.Error = ex.Message;
            Grid.SelectedCells.Clear();
            Grid.ScrollIntoView(row);
            if (Grid.Columns.Count > 0) Grid.SelectedCells.Add(new DataGridCellInfo(row, Grid.Columns[0]));
            Ui.ShowError(ex, ex.IsConflict ? "The row has changed" : "Nothing was saved");
            return false;
        }
        finally
        {
            _busy = false;
            OnRowsChanged();
        }
        // Load again to show identity, default and computed values.
        await LoadAsync();
        StatusText.Text = $"Saved {pending.Count:N0} change{(pending.Count == 1 ? "" : "s")}  |  {_rows.Count:N0} rows";
        return true;
    }

    private void OnSave(object sender, RoutedEventArgs e) => Ui.Run(SaveAsync, "Couldn't save");

    private void OnDiscard(object sender, RoutedEventArgs e)
    {
        if (Ui.Confirm("Discard all unsaved changes?", "Discard changes")) Reload();
    }

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        if (!IsDirty || Ui.Confirm("Loading again discards your unsaved changes. Continue?", "Unsaved changes")) Reload();
    }

    private void OnFilterKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnRefresh(sender, e);
    }

    private void Reload()
    {
        Grid.CancelEdit(DataGridEditingUnit.Row);
        Ui.Run(LoadAsync, "Couldn't load the rows");
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        if (_data == null) return;
        var row = new EditRow(Connection.Server.DataEditor, _data.Columns, null, OnRowsChanged);
        _rows.Add(row);
        OnRowsChanged();
        Grid.ScrollIntoView(row);
        var column = _data.Columns.ToList().FindIndex(c => !c.IsReadOnly);
        if (column < 0) return;
        Grid.Focus();
        Grid.CurrentCell = new DataGridCellInfo(row, Grid.Columns[column]);
        Grid.SelectedCells.Clear();
        Grid.SelectedCells.Add(Grid.CurrentCell);
        Grid.BeginEdit();
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        Grid.CommitEdit(DataGridEditingUnit.Row, true);
        var rows = Grid.SelectedCells.Select(c => c.Item).OfType<EditRow>().Distinct().ToList();
        // Deleting again brings the rows back, as nothing has been saved yet.
        var restore = rows.Count > 0 && rows.All(r => r.IsDeleted);
        foreach (var row in rows)
        {
            if (row.IsNew) _rows.Remove(row);
            else row.IsDeleted = !restore;
        }
        OnRowsChanged();
    }

    private void OnBeginningEdit(object sender, DataGridBeginningEditEventArgs e)
    {
        if (e.Row.Item is EditRow { IsDeleted: true }) e.Cancel = true;
    }

    private void OnGridKey(object sender, KeyEventArgs e)
    {
        if (_data is not { ReadOnlyReason: null }) return;
        if (e.Key == Key.Delete && e.OriginalSource is not TextBox)
        {
            OnDelete(sender, e);
            e.Handled = true;
        }
        else if (e.Key is Key.D0 or Key.NumPad0 && Keyboard.Modifiers == ModifierKeys.Control)
        {
            Grid.CancelEdit(DataGridEditingUnit.Cell);
            foreach (var cell in Grid.SelectedCells.ToList())
            {
                var i = cell.Column.DisplayIndex;
                if (cell.Item is not EditRow row || _data.Columns[i].IsReadOnly) continue;
                if (_data.Columns[i].IsNullable) row.SetValue(i, null);
                else StatusText.Text = $"{_data.Columns[i].Name} is required, so it can't be NULL";
            }
            e.Handled = true;
        }
    }
}
