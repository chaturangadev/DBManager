using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using DBManager.Core;

namespace DBManager.Desktop.Services;

/// <summary>A list that can add many rows with a single change notification.</summary>
public sealed class BulkList<T> : ObservableCollection<T>
{
    public void AddRange(IEnumerable<T> items)
    {
        CheckReentrancy();
        foreach (var item in items) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>Rows of one result set together with the grid that shows them.</summary>
public sealed class ResultGrid
{
    private static readonly Style NullStyle = MakeNullStyle();
    private bool _sized;

    public ResultGrid(IReadOnlyList<ResultColumn> columns)
    {
        Columns = columns;
        Grid = new DataGrid
        {
            IsReadOnly = true, SelectionUnit = DataGridSelectionUnit.CellOrRowHeader, SelectionMode = DataGridSelectionMode.Extended,
            HeadersVisibility = DataGridHeadersVisibility.All, EnableColumnVirtualization = true, FontSize = 12.5,
            ClipboardCopyMode = DataGridClipboardCopyMode.ExcludeHeader,
        };
        Grid.LoadingRow += (_, e) => e.Row.Header = (e.Row.GetIndex() + 1).ToString(CultureInfo.CurrentCulture);
        Grid.Sorting += OnSorting;
        for (var i = 0; i < columns.Count; i++)
        {
            var type = columns[i].DataType;
            Grid.Columns.Add(new DataGridTextColumn
            {
                // Underscores in a header would otherwise become keyboard shortcuts.
                Header = new TextBlock { Text = columns[i].Name.Length == 0 ? "(no name)" : columns[i].Name, ToolTip = type },
                Binding = new Binding($"[{i}]") { Converter = new CellConverter(type, short_: true), Mode = BindingMode.OneWay },
                ClipboardContentBinding = new Binding($"[{i}]") { Converter = new CellConverter(type, short_: false), Mode = BindingMode.OneWay },
                ElementStyle = CellStyle(i, type), Width = 100, SortMemberPath = i.ToString(CultureInfo.InvariantCulture),
            });
        }
        Grid.ItemsSource = Rows;
        BuildMenu();
    }

    public IReadOnlyList<ResultColumn> Columns { get; }
    public BulkList<object?[]> Rows { get; } = [];
    public bool IsTruncated { get; set; }
    public DataGrid Grid { get; }
    public event Action? ExportRequested;

    public void Add(IReadOnlyList<object?[]> rows)
    {
        Rows.AddRange(rows);
        if (_sized) return;
        _sized = true;
        for (var c = 0; c < Columns.Count; c++) Grid.Columns[c].Width = WidthFor(Columns[c], rows, c);
    }

    // Measuring every cell is slow and makes columns jump while scrolling, so estimate from the first rows.
    private static double WidthFor(ResultColumn column, IReadOnlyList<object?[]> rows, int index)
    {
        var longest = column.Name.Length + 1;
        foreach (var row in rows.Take(100)) longest = Math.Max(longest, ValueFormatter.FormatForGrid(row[index], column.DataType, 60).Length);
        return Math.Clamp(longest * 7.2 + 18, 50, 380);
    }

    private static Style MakeNullStyle()
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(6, 0, 6, 0)));
        style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        return style;
    }

    internal static Style CellStyle(int index, string type, string pathPrefix = "")
    {
        var style = new Style(typeof(TextBlock), NullStyle);
        if (type is "int" or "bigint" or "smallint" or "tinyint" or "decimal" or "numeric" or "money" or "smallmoney" or "float" or "real")
            style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        var trigger = new DataTrigger { Binding = new Binding($"{pathPrefix}[{index}]"), Value = null };
        trigger.Setters.Add(new Setter(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA6))));
        trigger.Setters.Add(new Setter(TextBlock.FontStyleProperty, FontStyles.Italic));
        style.Triggers.Add(trigger);
        return style;
    }

    private void OnSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var direction = e.Column.SortDirection == ListSortDirection.Ascending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        foreach (var c in Grid.Columns) c.SortDirection = null;
        e.Column.SortDirection = direction;
        var index = int.Parse(e.Column.SortMemberPath, CultureInfo.InvariantCulture);
        ((ListCollectionView)CollectionViewSource.GetDefaultView(Rows)).CustomSort = new CellComparer(index, direction == ListSortDirection.Descending);
    }

    private void BuildMenu()
    {
        var menu = new ContextMenu();
        void Add(string header, Action action, string? keys = null)
        {
            var item = new MenuItem { Header = header, InputGestureText = keys };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("Copy", () => Copy(false), "Ctrl+C");
        Add("Copy with headers", () => Copy(true));
        Add("Select all", () => Grid.SelectAllCells(), "Ctrl+A");
        Add("View full value", ViewValue);
        menu.Items.Add(new Separator());
        Add("Export...", () => ExportRequested?.Invoke());
        Grid.ContextMenu = menu;
    }

    private void Copy(bool headers)
    {
        // The built-in copy can't put text headers on the clipboard when headers are elements, so build the text here.
        var cells = Grid.SelectedCells.Where(c => c.Item is object?[]).ToList();
        if (cells.Count == 0) return;
        var columns = cells.Select(c => c.Column.DisplayIndex).Distinct().Order().ToList();
        var sb = new StringBuilder();
        if (headers) sb.AppendLine(string.Join('\t', columns.Select(c => Columns[c].Name)));
        var chosen = cells.GroupBy(c => c.Item, ReferenceEqualityComparer.Instance)
            .ToDictionary(g => g.Key!, g => g.Select(c => c.Column.DisplayIndex).ToHashSet(), ReferenceEqualityComparer.Instance);
        foreach (var item in Grid.Items.OfType<object?[]>())
        {
            if (!chosen.TryGetValue(item, out var picked)) continue;
            sb.AppendLine(string.Join('\t', columns.Select(c => picked.Contains(c) ? ValueFormatter.Format(item[c], Columns[c].DataType) : "")));
        }
        Clipboard.SetText(sb.ToString());
    }

    private void ViewValue()
    {
        if (Grid.CurrentCell is not { IsValid: true, Item: object?[] row, Column: { } column }) return;
        var c = Columns[column.DisplayIndex];
        new Dialogs.TextWindow(c.Name, ValueFormatter.Format(row[column.DisplayIndex], c.DataType)) { Owner = Window.GetWindow(Grid) }.ShowDialog();
    }
}

public sealed class CellConverter(string dataType, bool short_) : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        short_ ? ValueFormatter.FormatForGrid(value, dataType) : ValueFormatter.Format(value, dataType);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Sorts by one cell, nulls first as SQL Server does. Values of different types compare as text.</summary>
internal sealed class CellComparer(int index, bool descending) : System.Collections.IComparer
{
    public int Compare(object? x, object? y)
    {
        var a = ((object?[])x!)[index];
        var b = ((object?[])y!)[index];
        int result;
        if (a == null || b == null) result = (a == null ? 0 : 1) - (b == null ? 0 : 1);
        else if (a is string s && b is string t) result = string.Compare(s, t, StringComparison.CurrentCultureIgnoreCase);
        else if (a.GetType() == b.GetType() && a is IComparable c) result = c.CompareTo(b);
        else result = string.CompareOrdinal(ValueFormatter.Format(a, ""), ValueFormatter.Format(b, ""));
        return descending ? -result : result;
    }
}
