using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DBManager.Core;
using DBManager.Desktop.Services;

namespace DBManager.Desktop.Documents;

/// <summary>Finds text in one database: in names and code, or in the rows of every table.</summary>
public partial class SearchDocument : UserControl, IDocument
{
    private sealed record Row(SearchHit Hit, string SearchedFor)
    {
        public string Place => Hit.Place.ToString();
        public string Name => $"{Hit.Object.Schema}.{Hit.Object.Name}";
    }

    private readonly ObservableCollection<Row> _rows = [];
    private CancellationTokenSource? _cts;

    public SearchDocument(ServerConnection connection, string database)
    {
        InitializeComponent();
        Connection = connection;
        ColorBar.Background = connection.ColorBrush;
        Grid.ItemsSource = _rows;
        if (database.Length > 0)
        {
            DatabaseBox.Items.Add(database);
            DatabaseBox.SelectedItem = database;
        }
        ShowHint();
        Loaded += (_, _) => SearchBox.Focus();
    }

    public event Action<SearchHit, string>? OpenRequested;

    public ServerConnection Connection { get; }
    public string Title => "Search";
    public string Database => DatabaseBox.SelectedItem as string ?? "";
    public bool IsDirty => false;
    public event EventHandler? StateChanged { add { } remove { } }
    public Task<bool> SaveAsync() => Task.FromResult(true);
    public Task<bool> CanCloseAsync() => Task.FromResult(true);

    public ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        return ValueTask.CompletedTask;
    }

    private bool InValues => PlaceBox.SelectedIndex == 1;

    private void ShowHint()
    {
        if (_cts != null) return;
        StatusText.Text = Database.Length == 0 ? "Choose a database to search."
            : InValues ? "Text matches any part of a value. Numbers and dates (yyyy-MM-dd) must match exactly. Large databases can take a while."
            : "Finds tables, views, procedures, functions, triggers and columns, and text inside their code.";
    }

    private void OnPlaceChanged(object sender, SelectionChangedEventArgs e) { if (IsInitialized) ShowHint(); }
    private void OnDatabaseChanged(object sender, SelectionChangedEventArgs e) { if (IsInitialized) ShowHint(); }
    private void OnSearch(object sender, RoutedEventArgs e) => Search();
    private void OnSearchKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) Search(); }
    private void OnSelected(object sender, SelectionChangedEventArgs e) => OpenButton.IsEnabled = Grid.SelectedItem != null;
    private void OnOpen(object sender, RoutedEventArgs e) => Open();

    private void OnStop(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        StopButton.IsEnabled = false;
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Double-clicking a heading sorts twice and shouldn't open anything.
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is FrameworkElement { DataContext: Row }) Open();
    }

    private void OnGridKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        Open();
        e.Handled = true;
    }

    private void Open()
    {
        if (Grid.SelectedItem is Row row) OpenRequested?.Invoke(row.Hit, row.SearchedFor);
    }

    private void OnDatabaseOpened(object? sender, EventArgs e) => Ui.Run(async () =>
    {
        var names = (await Connection.Server.Explorer.GetDatabasesAsync(CancellationToken.None)).Where(d => d.IsOnline).Select(d => d.Name).ToList();
        if (DatabaseBox.Items.Cast<string>().SequenceEqual(names)) return;
        var current = Database;
        DatabaseBox.Items.Clear();
        foreach (var name in names) DatabaseBox.Items.Add(name);
        DatabaseBox.SelectedItem = names.Contains(current) ? current : null;
    }, "Couldn't list databases");

    public void Search() => Ui.Run(SearchAsync, "Couldn't search");

    private async Task SearchAsync()
    {
        var text = SearchBox.Text.Trim();
        if (_cts != null) return;
        if (Database.Length == 0 || text.Length == 0)
        {
            StatusText.Text = Database.Length == 0 ? "Choose a database to search." : "Enter something to search for.";
            return;
        }
        var cts = _cts = new CancellationTokenSource();
        _rows.Clear();
        SearchButton.IsEnabled = PlaceBox.IsEnabled = DatabaseBox.IsEnabled = false;
        StopButton.IsEnabled = true;
        StatusText.Text = "Searching...";
        var watch = Stopwatch.StartNew();
        IReadOnlyList<string> skipped = [];
        var outcome = "Search failed";
        try
        {
            if (InValues)
            {
                var progress = new Progress<ValueSearchProgress>(p =>
                {
                    foreach (var hit in p.Found) _rows.Add(new Row(hit, text));
                    // A last report can arrive after the end, and mustn't replace the summary.
                    if (_cts == cts) StatusText.Text = $"Searching table {Math.Min(p.TablesDone + 1, p.TableCount):N0} of {p.TableCount:N0}, {p.Table}  |  {_rows.Count:N0} found";
                });
                skipped = await Connection.Server.Search.FindValuesAsync(Database, text, progress, cts.Token);
            }
            else
            {
                foreach (var hit in await Connection.Server.Search.FindInCodeAsync(Database, text, cts.Token)) _rows.Add(new Row(hit, text));
            }
            outcome = "Done";
        }
        catch (Exception) when (cts.IsCancellationRequested) { outcome = "Stopped"; }
        finally
        {
            _cts = null;
            cts.Dispose();
            SearchButton.IsEnabled = PlaceBox.IsEnabled = DatabaseBox.IsEnabled = true;
            StopButton.IsEnabled = false;
            var found = _rows.Count == 0 ? "nothing found" : $"{_rows.Count:N0} found";
            var couldNot = skipped.Count == 0 ? "" : $"  |  Couldn't read {skipped.Count:N0} table{(skipped.Count == 1 ? "" : "s")}. Point here to see why.";
            StatusText.Text = $"{outcome}, {found}  |  {watch.Elapsed.TotalSeconds:0.0} s{couldNot}";
            StatusText.ToolTip = skipped.Count == 0 ? null : string.Join("\n", skipped.Take(20));
        }
    }
}
