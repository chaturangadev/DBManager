using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DBManager.Core;
using DBManager.Desktop.Dialogs;
using DBManager.Desktop.Services;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Search;
using Microsoft.Win32;

namespace DBManager.Desktop.Documents;

public partial class QueryDocument : UserControl, IDocument, IQuerySink
{
    private const int MaxGrids = 100;

    private readonly ConcurrentQueue<Action> _pending = new();
    private readonly DispatcherTimer _drainTimer;
    private readonly Stopwatch _watch = new();
    private readonly BulkList<QueryMessage> _messages = [];
    private readonly List<ResultGrid> _grids = [];
    private IQuerySession? _session;
    private CancellationTokenSource? _cts;
    private CompletionWindow? _completion;
    private bool _updatingDatabase, _discardable;
    private int _lineOffset, _hiddenResults;
    private long _rowCount;
    private string _savedText;

    public QueryDocument(ServerConnection connection, string database, string title, string text)
    {
        InitializeComponent();
        Connection = connection;
        Title = title;
        _savedText = text.Length == 0 ? "" : "\0"; // text from history or a script counts as unsaved
        ColorBar.Background = connection.ColorBrush;
        ReadOnlyBadge.Visibility = connection.IsReadOnly ? Visibility.Visible : Visibility.Collapsed;
        PlanBox.Visibility = connection.Can(DbCapabilities.QueryPlans) ? Visibility.Visible : Visibility.Collapsed;
        MessageList.ItemsSource = _messages;
        ServerText.Text = $"{connection.Profile.DisplayName}  |  {connection.Info.Login}";
        SetDatabase(database);

        Editor.FontSize = AppServices.Settings.EditorFontSize;
        Editor.SyntaxHighlighting = HighlightingManager.Instance.GetDefinition("TSQL");
        Editor.Options.ConvertTabsToSpaces = true;
        Editor.Options.HighlightCurrentLine = true;
        Editor.TextArea.TextView.CurrentLineBackground = new SolidColorBrush(Color.FromRgb(0xF6, 0xF8, 0xFC));
        Editor.TextArea.TextView.CurrentLineBorder = new Pen(Brushes.Transparent, 0);
        SearchPanel.Install(Editor);
        Editor.Text = text;
        DatabaseBox.SelectionChanged += (_, _) => StateChanged?.Invoke(this, EventArgs.Empty);
        Editor.TextChanged += (_, _) => { _discardable = false; StateChanged?.Invoke(this, EventArgs.Empty); };
        Editor.TextArea.TextEntered += OnTextEntered;
        Editor.TextArea.TextEntering += OnTextEntering;
        Editor.PreviewMouseWheel += OnEditorWheel;
        PreviewKeyDown += OnKey;

        // Results arrive on a background thread. Showing them in groups keeps the window responsive.
        _drainTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
        _drainTimer.Tick += (_, _) => { Drain(); ShowRunning(); };
        Loaded += OnFirstLoaded;
    }

    private void OnFirstLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnFirstLoaded;
        Editor.TextArea.Focus();
        if (Database.Length == 0) Ui.Run(async () => await EnsureSessionAsync(CancellationToken.None), "Couldn't connect");
        else _ = Connection.GetSchemaAsync(Database); // so completion is ready by the time it is needed
    }

    // ---------- IDocument ----------

    public ServerConnection Connection { get; }
    public string Title { get; private set; }
    public string? FilePath { get; private set; }
    public string Database => DatabaseBox.SelectedItem as string ?? "";
    public bool IsDirty => !_discardable && Editor.Text != _savedText && !string.IsNullOrWhiteSpace(Editor.Text);
    public event EventHandler? StateChanged;

    public void MarkAsFile(string path)
    {
        FilePath = path;
        Title = Path.GetFileName(path);
        _savedText = Editor.Text;
        _discardable = false;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The app can produce this text again, so closing it untouched doesn't ask to save.</summary>
    public void MarkAsGenerated()
    {
        _discardable = true;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> SaveAsync()
    {
        var path = FilePath;
        if (path == null)
        {
            var dialog = new SaveFileDialog { Filter = "SQL files (*.sql)|*.sql|All files (*.*)|*.*", FileName = Title + ".sql" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return false;
            path = dialog.FileName;
        }
        await File.WriteAllTextAsync(path, Editor.Text, new UTF8Encoding(true));
        MarkAsFile(path);
        return true;
    }

    /// <summary>For reopening this tab next time.</summary>
    public SavedTab ToSavedTab() => new()
    {
        Engine = Connection.Profile.Engine, Server = Connection.Profile.Server, Auth = Connection.Profile.Auth, UserName = Connection.Profile.UserName,
        ServerDisplayName = Connection.Profile.DisplayName, Database = Database, Title = Title, FilePath = FilePath,
        HasChanges = Editor.Text != _savedText, IsGenerated = _discardable, Text = Editor.Text,
    };

    public void Restore(SavedTab tab, bool hasChanges)
    {
        FilePath = tab.FilePath;
        _savedText = hasChanges ? "\0" : Editor.Text;
        _discardable = tab.IsGenerated;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> CanCloseAsync()
    {
        if (!await CanStopAsync()) return false;
        if (!IsDirty) return true;
        return Ui.AskSave($"Save changes to {Title}?") switch { true => await SaveAsync(), false => true, null => false };
    }

    /// <summary>Asks about a running query or an open transaction, but not about unsaved text.</summary>
    public async Task<bool> CanStopAsync()
    {
        if (_cts != null)
        {
            if (!Ui.Confirm($"{Title} is still running. Stop it and close?", "Query running")) return false;
            _cts?.Cancel();
            while (_cts != null) await Task.Delay(50);
        }
        if (_session is { IsOpen: true })
        {
            var open = 0;
            try { open = await _session.GetOpenTransactionCountAsync(CancellationToken.None); }
            catch (Exception ex) { Log.Error("Checking for a transaction", ex); } // a dead connection has nothing to lose
            if (open > 0 && !Ui.Confirm($"{Title} has an open transaction. Closing the tab rolls it back and its changes are lost. Close anyway?", "Open transaction")) return false;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        _drainTimer.Stop();
        if (_session != null) await _session.DisposeAsync();
    }

    // ---------- Database ----------

    private void SetDatabase(string database)
    {
        if (database.Length == 0 || database == Database) return;
        _updatingDatabase = true;
        if (!DatabaseBox.Items.Contains(database)) DatabaseBox.Items.Add(database);
        DatabaseBox.SelectedItem = database;
        _updatingDatabase = false;
    }

    private void OnDatabaseOpened(object? sender, EventArgs e) => Ui.Run(async () =>
    {
        var names = (await Connection.Server.Explorer.GetDatabasesAsync(CancellationToken.None)).Where(d => d.IsOnline).Select(d => d.Name).ToList();
        if (DatabaseBox.Items.Cast<string>().SequenceEqual(names)) return;
        var current = Database;
        _updatingDatabase = true;
        DatabaseBox.Items.Clear();
        foreach (var name in names) DatabaseBox.Items.Add(name);
        if (current.Length > 0 && !names.Contains(current)) DatabaseBox.Items.Add(current);
        DatabaseBox.SelectedItem = current;
        _updatingDatabase = false;
    }, "Couldn't list databases");

    private void OnDatabaseChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingDatabase || _session is not { IsOpen: true } session || _cts != null) return;
        Ui.Run(async () =>
        {
            try { await session.ChangeDatabaseAsync(Database, CancellationToken.None); }
            finally { SetDatabase(session.Database); }
        }, "Couldn't switch database");
    }

    private async Task<IQuerySession> EnsureSessionAsync(CancellationToken ct)
    {
        if (_session is { IsOpen: true }) return _session;
        if (_session != null) await _session.DisposeAsync();
        _session = null;
        _session = await Connection.Server.OpenSessionAsync(Database, ct);
        SetDatabase(_session.Database);
        ServerText.Text = $"{Connection.Profile.DisplayName}  |  {Connection.Info.Login}  |  session {_session.SessionId}";
        return _session;
    }

    // ---------- Running ----------

    private void OnRun(object sender, RoutedEventArgs e) => Run();
    private void OnStop(object sender, RoutedEventArgs e) => Stop();

    private void Stop()
    {
        if (_cts == null) return;
        _cts.Cancel();
        StopButton.IsEnabled = false;
        StatusText.Text = "Stopping...";
    }

    public void Run() => Ui.Run(() => RunAsync(statementOnly: false), "The query couldn't run");
    private void RunStatement() => Ui.Run(() => RunAsync(statementOnly: true), "The query couldn't run");
    private void OnRunStatement(object sender, RoutedEventArgs e) => RunStatement();

    /// <summary>Selects the first place this text appears, once the tab is on screen.</summary>
    public void Find(string text)
    {
        var at = Editor.Text.IndexOf(text, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (at + text.Length > Editor.Document.TextLength) return;
            Editor.Select(at, text.Length);
            Editor.ScrollToLine(Editor.Document.GetLineByOffset(at).LineNumber);
        }, DispatcherPriority.ApplicationIdle);
    }

    private async Task RunAsync(bool statementOnly)
    {
        if (_cts != null) return;
        var (start, sql) = Editor.SelectionLength > 0 ? (Editor.SelectionStart, Editor.SelectedText) : (0, Editor.Text);
        var ranLines = "";
        if (string.IsNullOrWhiteSpace(sql)) return;
        var plan = (PlanMode)PlanBox.SelectedIndex;

        ScriptRisk risk;
        try
        {
            if (statementOnly && Editor.SelectionLength == 0)
            {
                if (Connection.Dialect.StatementAt(sql, Editor.CaretOffset) is not { } statement)
                {
                    StatusText.Text = "There's no statement on this line. Put the cursor in one to run it.";
                    return;
                }
                start = statement.Start;
                sql = sql.Substring(start, statement.Length);
                int first = Editor.Document.GetLineByOffset(start).LineNumber, last = Editor.Document.GetLineByOffset(start + sql.Length).LineNumber;
                ranLines = first == last ? $"Line {first} only" : $"Lines {first} to {last} only";
            }
            risk = Connection.Dialect.Analyze(sql);
        }
        catch (FormatException ex) { Ui.ShowError(ex, "The script can't be run"); return; }
        if (plan != PlanMode.Estimated)
        {
            if (Connection.IsReadOnly && !risk.IsReadOnly &&
                !Ui.Confirm($"{Connection.Profile.DisplayName} is marked read-only, and this script may change data or settings.\n\nRun it anyway?", "Read-only connection")) return;
            if (risk.UnfilteredWrites.Count > 0 &&
                !Ui.Confirm($"These statements have no WHERE clause, so they affect every row:\n\n{string.Join("\n", risk.UnfilteredWrites.Take(8))}\n\nRun them?", "No WHERE clause")) return;
        }

        _lineOffset = Editor.Document.GetLineByOffset(start).LineNumber - 1;
        ClearResults();
        var cts = _cts = new CancellationTokenSource();
        RunButton.IsEnabled = RunStatementButton.IsEnabled = DatabaseBox.IsEnabled = false;
        StopButton.IsEnabled = true;
        _watch.Restart();
        _drainTimer.Start();
        RunSummary? summary = null;
        try
        {
            StatusText.Text = "Connecting...";
            var session = await EnsureSessionAsync(cts.Token);
            summary = await session.ExecuteAsync(sql, new QueryOptions(AppServices.Settings.MaxRows, plan), this, cts.Token);
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested) OnMessage(new QueryMessage(MessageKind.Error, Ui.Describe(ex)));
            summary = new RunSummary(cts.IsCancellationRequested, 1, _watch.Elapsed);
        }
        finally
        {
            _drainTimer.Stop();
            Drain();
            _watch.Stop();
            RunButton.IsEnabled = RunStatementButton.IsEnabled = DatabaseBox.IsEnabled = true;
            StopButton.IsEnabled = false;
            _cts = null;
            cts.Dispose();
        }
        await FinishAsync(sql, risk, summary, ranLines);
    }

    private async Task FinishAsync(string sql, ScriptRisk risk, RunSummary summary, string ranLines)
    {
        if (_hiddenResults > 0) _messages.Add(new QueryMessage(MessageKind.Info, $"{_hiddenResults:N0} more result sets aren't shown. Only the first {MaxGrids} are displayed."));
        var time = summary.Elapsed.TotalMinutes >= 1 ? summary.Elapsed.ToString(@"h\:mm\:ss") : $"{summary.Elapsed.TotalSeconds:0.00} s";
        var outcome = summary.Cancelled ? "Stopped" : summary.ErrorCount > 0 ? $"Finished with {summary.ErrorCount} error{(summary.ErrorCount == 1 ? "" : "s")}" : "Done";
        _messages.Add(new QueryMessage(summary.ErrorCount > 0 ? MessageKind.Error : MessageKind.Info, $"{outcome} in {time}"));

        var truncated = _grids.Any(g => g.IsTruncated);
        StatusText.Text = $"{outcome}  |  {_rowCount:N0} row{(_rowCount == 1 ? "" : "s")}{(truncated ? $" (cut off at {AppServices.Settings.MaxRows:N0} per result)" : "")}  |  {time}{(ranLines.Length > 0 ? $"  |  {ranLines}" : "")}";
        StatusText.Foreground = (Brush)FindResource(summary.ErrorCount > 0 ? "DangerBrush" : truncated ? "WarningBrush" : "TextBrush");
        ResultTabs.SelectedItem = _grids.Count == 0 || summary.ErrorCount > 0 ? MessagesTab : ResultsTab;
        ExportButton.IsEnabled = _grids.Count > 0;

        if (!risk.IsReadOnly) Connection.ForgetSchemas();
        if (_session is { IsOpen: true } session)
        {
            SetDatabase(session.Database);
            try
            {
                TransactionBadge.Visibility = await session.GetOpenTransactionCountAsync(CancellationToken.None) > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex) { Log.Error("Checking for a transaction", ex); }
        }
        else TransactionBadge.Visibility = Visibility.Collapsed;

        try
        {
            AppServices.History.Add(new HistoryEntry(DateTime.Now, Connection.Profile.DisplayName, Database, sql, summary.Elapsed.TotalSeconds,
                summary is { ErrorCount: 0, Cancelled: false }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Error("Query history", ex); }
    }

    private void ShowRunning()
    {
        if (_cts is not { IsCancellationRequested: false }) return;
        StatusText.Text = $"Running...  |  {_rowCount:N0} rows  |  {_watch.Elapsed:h\\:mm\\:ss}";
    }

    private void ClearResults()
    {
        _pending.Clear();
        _grids.Clear();
        _messages.Clear();
        _hiddenResults = 0;
        _rowCount = 0;
        ResultHost.Children.Clear();
        ResultHost.RowDefinitions.Clear();
        ExportButton.IsEnabled = false;
        StatusText.Foreground = (Brush)FindResource("TextBrush");
        if (ResultTabs.Visibility == Visibility.Visible) return;
        ResultTabs.Visibility = ResultSplitter.Visibility = Visibility.Visible;
        ResultRow.Height = new GridLength(1.2, GridUnitType.Star);
        ResultRow.MinHeight = 80;
    }

    // ---------- IQuerySink: called on the query's background thread ----------

    private void Drain()
    {
        // Messages are collected so a script that prints thousands of lines updates the list once.
        _messageBatch.Clear();
        while (_pending.TryDequeue(out var action)) action();
        if (_messageBatch.Count == 0) return;
        _messages.AddRange(_messageBatch);
        MessageList.ScrollIntoView(_messages[^1]);
        if (_grids.Count == 0) ResultTabs.SelectedItem = MessagesTab;
    }

    private readonly List<QueryMessage> _messageBatch = [];

    public void OnMessage(QueryMessage message) =>
        _pending.Enqueue(() => _messageBatch.Add(message.Line is { } line ? message with { Line = line + _lineOffset } : message));

    public void OnResultSet(int index, IReadOnlyList<ResultColumn> columns) => _pending.Enqueue(() =>
    {
        if (index >= MaxGrids)
        {
            _hiddenResults++;
            return;
        }
        var result = new ResultGrid(columns);
        result.ExportRequested += () => Export(result);
        if (_grids.Count > 0)
        {
            ResultHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(5) });
            var splitter = new GridSplitter { Style = (Style)FindResource("Splitter") };
            Grid.SetRow(splitter, ResultHost.RowDefinitions.Count - 1);
            ResultHost.Children.Add(splitter);
        }
        ResultHost.RowDefinitions.Add(new RowDefinition { MinHeight = 60 });
        Grid.SetRow(result.Grid, ResultHost.RowDefinitions.Count - 1);
        ResultHost.Children.Add(result.Grid);
        _grids.Add(result);
        ArrangeGrids();
        if (_grids.Count == 1) ResultTabs.SelectedItem = ResultsTab;
    });

    public void OnRows(int index, IReadOnlyList<object?[]> rows) => _pending.Enqueue(() =>
    {
        _rowCount += rows.Count;
        if (index < _grids.Count) _grids[index].Add(rows);
    });

    public void OnResultSetEnd(int index, long rowsKept, bool truncated) => _pending.Enqueue(() =>
    {
        if (index < _grids.Count) _grids[index].IsTruncated = truncated;
        if (truncated) _messageBatch.Add(new QueryMessage(MessageKind.Info, $"Result {index + 1} was cut off at {rowsKept:N0} rows. Add a filter or TOP to see other rows."));
    });

    public void OnPlan(string planXml) => _pending.Enqueue(() =>
    {
        _messageBatch.Add(new QueryMessage(MessageKind.Info, "Execution plan received."));
        var dialog = new SaveFileDialog { Filter = "Execution plan (*.sqlplan)|*.sqlplan", FileName = $"{Title}.sqlplan", Title = "Save execution plan" };
        // Shown after the run ends, so the dialog doesn't hold up the results.
        _plans.Add(planXml);
        if (_plans.Count > 1) return;
        _ = Dispatcher.BeginInvoke(async () =>
        {
            while (_cts != null) await Task.Delay(50);
            var plans = _plans.ToList();
            _plans.Clear();
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            for (var i = 0; i < plans.Count; i++)
            {
                var path = i == 0 ? dialog.FileName : Path.Combine(Path.GetDirectoryName(dialog.FileName)!, $"{Path.GetFileNameWithoutExtension(dialog.FileName)}_{i + 1}.sqlplan");
                try { await File.WriteAllTextAsync(path, plans[i], Encoding.Unicode); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Ui.ShowError(ex, "Couldn't save the plan"); return; }
            }
        }, DispatcherPriority.Background);
    });

    private readonly List<string> _plans = [];

    // ---------- Results ----------

    private void OnResultAreaResized(object sender, SizeChangedEventArgs e) => ArrangeGrids();

    /// <summary>One result fills the space. Several share it, and scroll once they would get too small.</summary>
    private void ArrangeGrids()
    {
        if (_grids.Count == 0) return;
        var available = Math.Max(120, ResultScroll.ActualHeight - (_grids.Count - 1) * 5);
        var height = Math.Max(_grids.Count == 1 ? 60 : 150, available / _grids.Count);
        for (var i = 0; i < ResultHost.RowDefinitions.Count; i += 2) ResultHost.RowDefinitions[i].Height = new GridLength(height);
    }

    private void OnExport(object sender, RoutedEventArgs e) =>
        Export(_grids.FirstOrDefault(g => g.Grid.IsKeyboardFocusWithin || g.Grid.SelectedCells.Count > 0) ?? _grids[0]);

    private void Export(ResultGrid result)
    {
        var number = _grids.Count > 1 ? $" {_grids.IndexOf(result) + 1}" : "";
        var dialog = new SaveFileDialog
        {
            Title = $"Export result{number} ({result.Rows.Count:N0} rows)", FileName = $"{Path.GetFileNameWithoutExtension(Title)}{number}",
            Filter = "Excel workbook (*.xlsx)|*.xlsx|CSV (*.csv)|*.csv|JSON (*.json)|*.json|INSERT statements (*.sql)|*.sql",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        if (result.IsTruncated && !Ui.Confirm($"This result was cut off at {result.Rows.Count:N0} rows, so the file won't hold everything.\n\nExport these rows anyway?", "Result was cut off")) return;
        var format = dialog.FilterIndex switch { 1 => ExportFormat.Xlsx, 2 => ExportFormat.Csv, 3 => ExportFormat.Json, _ => ExportFormat.Insert };
        var rows = result.Rows.ToList();
        Ui.Run(async () =>
        {
            StatusText.Text = "Exporting...";
            try
            {
                await Task.Run(() =>
                {
                    using var file = File.Create(dialog.FileName);
                    ResultExporter.Export(file, format, result.Columns, rows, Connection.Dialect);
                });
                StatusText.Text = $"Exported {rows.Count:N0} rows to {dialog.FileName}";
            }
            catch
            {
                StatusText.Text = "Export failed";
                throw;
            }
        }, "Couldn't export");
    }

    private void OnMessageDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (MessageList.SelectedItem is not QueryMessage { Line: { } line } || line > Editor.Document.LineCount) return;
        var target = Editor.Document.GetLineByNumber(line);
        Editor.Select(target.Offset, target.Length);
        Editor.ScrollToLine(line);
        Editor.TextArea.Focus();
    }

    private void OnMessageKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.C || Keyboard.Modifiers != ModifierKeys.Control || MessageList.SelectedItems.Count == 0) return;
        Clipboard.SetText(string.Join(Environment.NewLine, _messages.Where(m => MessageList.SelectedItems.Contains(m)).Select(m => m.Text)));
        e.Handled = true;
    }

    // ---------- Editor ----------

    private void OnKey(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        if (e.Key == Key.Enter && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) RunStatement();
        else if (e.Key == Key.F5 || (ctrl && e.Key == Key.Enter)) Run();
        else if (e.Key == Key.Escape && _cts != null && _completion == null) Stop();
        else if (ctrl && e.Key == Key.Space) ShowCompletion(force: true);
        else if (ctrl && e.Key == Key.OemQuestion) ToggleComment();
        else return;
        e.Handled = true;
    }

    private void OnEditorWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        Editor.FontSize = AppServices.Settings.EditorFontSize = Math.Clamp(Editor.FontSize + Math.Sign(e.Delta), 8, 32);
        try { AppServices.Store.SaveSettings(AppServices.Settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Error("Saving settings", ex); }
        e.Handled = true;
    }

    private void ToggleComment()
    {
        var first = Editor.Document.GetLineByOffset(Editor.SelectionStart).LineNumber;
        var last = Editor.Document.GetLineByOffset(Editor.SelectionStart + Editor.SelectionLength).LineNumber;
        var lines = Enumerable.Range(first, last - first + 1).Select(Editor.Document.GetLineByNumber).ToList();
        var remove = lines.All(l => Editor.Document.GetText(l).TrimStart().StartsWith("--", StringComparison.Ordinal));
        using (Editor.Document.RunUpdate())
        {
            foreach (var line in lines)
            {
                if (remove) Editor.Document.Remove(line.Offset + Editor.Document.GetText(line).IndexOf("--", StringComparison.Ordinal), 2);
                else Editor.Document.Insert(line.Offset, "--");
            }
        }
    }

    private void OnTextEntering(object sender, TextCompositionEventArgs e)
    {
        // Only Enter and Tab accept a suggestion, so ordinary typing is never replaced.
        if (_completion != null && e.Text.Length > 0 && !char.IsLetterOrDigit(e.Text[0]) && e.Text[0] is not ('_' or '@' or '#')) _completion.Close();
    }

    private void OnTextEntered(object sender, TextCompositionEventArgs e)
    {
        if (_completion != null) return;
        if (e.Text == ".") ShowCompletion(force: true);
        else if (e.Text.Length == 1 && char.IsLetter(e.Text[0])) ShowCompletion(force: false);
    }

    private void ShowCompletion(bool force)
    {
        IReadOnlyList<SchemaObject> schema = [];
        if (Database.Length > 0)
        {
            var task = Connection.GetSchemaAsync(Database);
            if (task.IsCompletedSuccessfully) schema = task.Result;
            else if (task.IsFaulted) Log.Error("Loading names for completion", task.Exception);
        }
        var offset = Editor.CaretOffset;
        var suggestions = CompletionEngine.Suggest(Editor.Text, offset, schema, Connection.Dialect, out var start);
        if (suggestions.Count == 0 || (!force && offset - start < 2)) return;
        var typed = Editor.Document.GetText(start, offset - start);
        if (typed.Length > 0 && !suggestions.Any(s => s.Text.Contains(typed, StringComparison.OrdinalIgnoreCase))) return;

        var window = new CompletionWindow(Editor.TextArea) { StartOffset = start, Width = 340, CloseWhenCaretAtBeginning = true };
        foreach (var s in suggestions.DistinctBy(s => (s.Text, s.Detail)).OrderBy(s => s.Kind == NodeKind.Column ? 0 : s.Kind != null ? 1 : 2).ThenBy(s => s.Text, StringComparer.OrdinalIgnoreCase))
            window.CompletionList.CompletionData.Add(new CompletionData(s));
        if (typed.Length > 0) window.CompletionList.SelectItem(typed);
        if (window.CompletionList.ListBox?.Items.Count == 0) return;
        window.Closed += (_, _) => _completion = null;
        _completion = window;
        window.Show();
    }

    private sealed class CompletionData(Suggestion suggestion) : ICompletionData
    {
        public ImageSource? Image => null;
        public string Text => suggestion.Text;
        public object Content => suggestion.Text;
        public object Description => suggestion.Detail;
        public double Priority => suggestion.Kind == null ? 0 : 1;
        public void Complete(TextArea textArea, ISegment completionSegment, EventArgs e) => textArea.Document.Replace(completionSegment, suggestion.Insert);
    }
}
