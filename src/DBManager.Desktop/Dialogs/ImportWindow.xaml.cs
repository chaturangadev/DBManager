using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DBManager.Core;
using DBManager.Desktop.Services;
using Microsoft.Win32;

namespace DBManager.Desktop.Dialogs;

public partial class ImportWindow : Window
{
    private const string Separators = ",;\t|";
    private const string IdColumn = "Id";

    /// <summary>A null table means a new one.</summary>
    private sealed record TableChoice(DbObjectRef? Table, string Text);
    private sealed record TargetChoice(string? Column, string Text);

    private sealed class Row(int index, ImportProfile profile, string type, IReadOnlyList<string> types, Action changed) : INotifyPropertyChanged
    {
        private static readonly TargetChoice[] NoTargets = [new(null, "Don't import")];
        private bool _include = true;
        private string _name = profile.Name, _type = type;
        private TargetChoice _target = NoTargets[0];

        public int Index { get; } = index;
        public ImportProfile Profile { get; } = profile;
        public string Source => Profile.Name;
        public string Example { get; } = ValueFormatter.FormatForGrid(profile.Example, "nvarchar", 100);
        public IReadOnlyList<string> Types { get; } = types;
        public string SuggestedType { get; set; } = type;
        public IReadOnlyList<TargetChoice> Targets { get; private set; } = NoTargets;

        public bool Include { get => _include; set { _include = value; Changed(nameof(Include)); } }
        public string Name { get => _name; set { _name = value; Changed(nameof(Name)); } }
        public string Type { get => _type; set { _type = value; Changed(nameof(Type)); } }

        // The list briefly has no selection while its items are replaced.
        public TargetChoice? Target { get => _target; set { if (value != null) { _target = value; Changed(nameof(Target)); } } }

        public void SetTargets(IReadOnlyList<TargetChoice> targets, TargetChoice selected)
        {
            Targets = targets;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Targets)));
            Target = selected;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Changed(string name)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            changed();
        }
    }

    private readonly ServerConnection _connection;
    private readonly string _database;
    private CancellationTokenSource? _loading, _importing;
    private IImportSource? _source;
    private ImportAnalysis? _analysis;
    private List<Row> _rows = [];
    private IReadOnlyList<ImportColumn> _columns = [];
    private bool _updating;
    private int _tableVersion;

    public ImportWindow(ServerConnection connection, string database, DbObjectRef? table = null)
    {
        _updating = true;
        InitializeComponent();
        _connection = connection;
        _database = database;
        HeadingText.Text = $"Import data into {database}";
        ShowTables(table == null ? [] : [table], table);
        _updating = false;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Loaded += (_, _) => Ui.Run(async () =>
        {
            if (table != null) LoadColumns();
            var schema = await connection.GetSchemaAsync(database);
            var selected = (TableBox.SelectedItem as TableChoice)?.Table;
            _updating = true;
            ShowTables(schema.Where(o => o.Kind == NodeKind.Table).Select(o => new DbObjectRef(database, o.Schema, o.Name, NodeKind.Table)), selected);
            _updating = false;
        }, "Couldn't list the tables");
    }

    /// <summary>True once rows were written, so the tree needs refreshing.</summary>
    public bool HasImported { get; private set; }

    private DbObjectRef? Table => (TableBox.SelectedItem as TableChoice)?.Table;
    private DateOrder Dates => (DateOrder)DateBox.SelectedIndex;

    private void ShowTables(IEnumerable<DbObjectRef> tables, DbObjectRef? selected)
    {
        List<TableChoice> choices = [new(null, "A new table"), .. tables.Select(t => new TableChoice(t, $"{t.Schema}.{t.Name}")).OrderBy(t => t.Text, StringComparer.OrdinalIgnoreCase)];
        TableBox.ItemsSource = choices;
        TableBox.SelectedItem = choices.Find(c => c.Table == selected) ?? choices[0];
        ShowMode();
    }

    private void ShowMode()
    {
        static Visibility When(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
        NewTablePanel.Visibility = IncludeColumn.Visibility = NameColumn.Visibility = TypeColumn.Visibility = When(Table == null);
        TargetColumn.Visibility = When(Table != null);
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Import data", Filter = "CSV and Excel files|*.csv;*.txt;*.tsv;*.xlsx;*.xlsm;*.xls|All files|*.*" };
        if (dialog.ShowDialog(this) == true) OpenFile(dialog.FileName);
    }

    public void OpenFile(string path)
    {
        PathBox.Text = path;
        var name = Path.GetFileNameWithoutExtension(path).Trim();
        NameBox.Text = name.Length > 100 ? name[..100] : name;
        ReadFile(isNew: true);
    }

    private void OnFileOptionChanged(object sender, RoutedEventArgs e)
    {
        if (!_updating && PathBox.Text.Length > 0) ReadFile(isNew: false);
    }

    /// <summary>Reads the whole file, so the suggested types fit every row and not just the first few.</summary>
    private void ReadFile(bool isNew) => Ui.Run(async () =>
    {
        _loading?.Cancel();
        var cts = _loading = new CancellationTokenSource();
        var path = PathBox.Text;
        var hasHeader = HeaderBox.IsChecked == true;
        var isExcel = ImportFile.IsExcel(path);
        var sheet = isNew ? null : SheetBox.SelectedItem as string;
        char? separator = isNew || SeparatorBox.SelectedIndex < 0 ? null : Separators[SeparatorBox.SelectedIndex];
        _source = null;
        _analysis = null;
        ColumnGrid.ItemsSource = _rows = [];
        StartButton.IsEnabled = false;
        FileOptions.IsEnabled = true;
        SheetPanel.Visibility = isExcel ? Visibility.Visible : Visibility.Collapsed;
        SeparatorPanel.Visibility = isExcel ? Visibility.Collapsed : Visibility.Visible;
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        ShowStatus("Reading the file...", "TextBrush");
        try
        {
            if (Path.GetExtension(path).Equals(".xls", StringComparison.OrdinalIgnoreCase))
                throw new FormatException("Old .xls files can't be read. Open it in Excel, save it as .xlsx, then choose that file.");
            var source = await Task.Run<IImportSource>(() => isExcel ? new XlsxSource(path, hasHeader, sheet) : new CsvSource(path, hasHeader, separator), cts.Token);
            if (_loading != cts) return;
            // Shown before the full read, so a wrong guess can be corrected even when the read fails.
            _updating = true;
            if (source is XlsxSource workbook)
            {
                SheetBox.ItemsSource = workbook.Sheets;
                SheetBox.SelectedItem = workbook.Sheet;
            }
            else if (source is CsvSource csv) SeparatorBox.SelectedIndex = Separators.IndexOf(csv.Separator);
            _updating = false;

            var analysis = await Task.Run(() => ImportAnalysis.Of(source, cts.Token), cts.Token);
            if (_loading != cts) return;
            _source = source;
            _analysis = analysis;
            _updating = true;
            if (isNew || analysis.Dates != DateOrder.YearFirst) DateBox.SelectedIndex = (int)analysis.Dates;
            _rows = [.. analysis.Columns.Select((c, i) => new Row(i, c, _connection.Server.Import.SuggestType(c, Dates), _connection.Server.Designer.CommonDataTypes, OnRowChanged))];
            var hasId = analysis.Columns.Any(c => c.Name.Equals(IdColumn, StringComparison.OrdinalIgnoreCase));
            IdBox.IsChecked = IdBox.IsEnabled = !hasId;
            MatchColumns();
            ColumnGrid.ItemsSource = _rows;
            _updating = false;
            FinishReading();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_loading != cts) return;
            _updating = false;
            Log.Error("Reading an import file", ex);
            ShowStatus(ex is System.Xml.XmlException or InvalidDataException ? "The workbook is damaged. Open it in Excel and save a new copy." : ex.Message, "DangerBrush");
        }
        finally
        {
            if (_loading == cts)
            {
                _loading = null;
                Progress.IsIndeterminate = false;
                Progress.Visibility = Visibility.Hidden;
            }
        }
    });

    private void FinishReading()
    {
        if (_analysis is not { } analysis) return;
        StartButton.IsEnabled = analysis.RowCount > 0;
        var text = analysis.RowCount == 0 ? "There are no rows below the column names." : $"{Rows(analysis.RowCount)} ready to import.";
        var notes = new List<string>();
        if (analysis.DatesUnclear && Dates == DateOrder.YearFirst) notes.Add("Some dates could be read two ways, such as 03/04/2025. Choose how dates are written.");
        if (_source is CsvSource { EncodingGuessed: true })
            notes.Add("This file isn't saved as Unicode, so some letters may be wrong. Check the examples. If they look wrong, save it from Excel as \"CSV UTF-8\".");
        ShowStatus(string.Join(Environment.NewLine, [text, .. notes]), notes.Count > 0 || analysis.RowCount == 0 ? "WarningBrush" : "TextBrush");
    }

    private static string Rows(long count) => count == 1 ? "1 row" : $"{count:N0} rows";

    private void OnDateOrderChanged(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        foreach (var row in _rows)
        {
            var type = _connection.Server.Import.SuggestType(row.Profile, Dates);
            if (row.Type == row.SuggestedType) row.Type = type; // keep a type chosen by hand
            row.SuggestedType = type;
        }
        FinishReading();
    }

    private void OnTableChanged(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        ShowMode();
        LoadColumns();
    }

    private void LoadColumns() => Ui.Run(async () =>
    {
        var version = ++_tableVersion;
        _columns = [];
        MatchColumns();
        OnRowChanged();
        if (Table is not { } table) return;
        var columns = await _connection.Server.Import.GetColumnsAsync(table, CancellationToken.None);
        if (version != _tableVersion) return;
        _columns = columns;
        MatchColumns();
    }, "Couldn't read the table's columns");

    private static string Simplify(string name) => string.Concat(name.Where(c => !char.IsWhiteSpace(c) && c is not ('_' or '-'))).ToUpperInvariant();

    private void MatchColumns()
    {
        var writable = _columns.Where(c => c.ReadOnlyReason == null).ToList();
        var skip = new TargetChoice(null, "Don't import");
        List<TargetChoice> choices = [skip, .. writable.Select(c => new TargetChoice(c.Name, $"{c.Name} ({c.DataType}{(c.IsNullable || c.HasDefault ? "" : ", required")})"))];
        var free = choices.Skip(1).ToList();
        foreach (var row in _rows)
        {
            // Without names in the file, the order is the only clue.
            var match = HeaderBox.IsChecked == true
                ? free.Find(c => c.Column!.Equals(row.Source, StringComparison.OrdinalIgnoreCase)) ?? free.Find(c => Simplify(c.Column!) == Simplify(row.Source))
                : free.FirstOrDefault();
            if (match != null) free.Remove(match);
            row.SetTargets(choices, match ?? skip);
        }
    }

    private void OnTableNameChanged(object sender, RoutedEventArgs e) => OnRowChanged();
    private void OnIdChanged(object sender, RoutedEventArgs e) => OnRowChanged();

    /// <summary>After an import the button stays off until something changes, so the same rows aren't added twice by mistake.</summary>
    private void OnRowChanged()
    {
        if (!_updating && _importing == null && _loading == null && _analysis != null && !StartButton.IsEnabled) FinishReading();
    }

    private ImportRequest BuildRequest(IImportSource source)
    {
        if (Table is { } table)
            return new ImportRequest(table, source, [.. _rows.Where(r => r.Target?.Column != null).Select(r => new ImportMapping(r.Index, r.Target!.Column!))], Dates);

        var included = _rows.Where(r => r.Include).ToList();
        var model = new TableModel { Schema = SchemaBox.Text.Trim(), Name = NameBox.Text.Trim() };
        if (IdBox.IsChecked == true)
        {
            model.Columns.Add(new ColumnModel { Name = IdColumn, DataType = "int", IsNullable = false, IsIdentity = true });
            model.Indexes.Add(new IndexModel { Name = $"PK_{model.Name}", Kind = IndexKind.PrimaryKey, IsUnique = true, IsClustered = true, Columns = [new IndexColumn(IdColumn)] });
        }
        foreach (var row in included) model.Columns.Add(new ColumnModel { Name = row.Name.Trim(), DataType = row.Type.Trim() });
        return new ImportRequest(new DbObjectRef(_database, model.Schema, model.Name, NodeKind.Table), source,
            [.. included.Select(r => new ImportMapping(r.Index, r.Name.Trim()))], Dates) { NewTable = model };
    }

    private void OnStart(object sender, RoutedEventArgs e) => Ui.Run(async () =>
    {
        if (_source is not { } source || _analysis is not { } analysis || _importing != null || !Ui.CheckWritable(_connection)) return;
        var request = BuildRequest(source);
        var cts = _importing = new CancellationTokenSource();
        Form.IsEnabled = StartButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        Progress.Value = 0;
        ShowStatus("Checking the values...", "TextBrush");
        try
        {
            var count = await _connection.Server.Import.ImportAsync(request, new Progress<ImportProgress>(p =>
            {
                if (_importing != cts || cts.IsCancellationRequested) return;
                Progress.Value = (p.IsChecking ? p.Rows : analysis.RowCount + p.Rows) / (2.0 * analysis.RowCount);
                ShowStatus($"{(p.IsChecking ? "Checked" : "Wrote")} {p.Rows:N0} of {Rows(analysis.RowCount)}...", "TextBrush");
            }), cts.Token);
            HasImported = true;
            Finish($"Imported {Rows(count)} into {request.Table.Schema}.{request.Table.Name}.", "SuccessBrush", 1);
            CloseButton.Content = "Close";
        }
        catch (OperationCanceledException)
        {
            Finish("Stopped. Nothing was imported.", "WarningBrush", 0);
            StartButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            Log.Error("Import", ex is ImportDataException ? null : ex); // the values may be private
            Finish($"Nothing was imported.{Environment.NewLine}{Ui.Describe(ex)}", "DangerBrush", 0);
            StartButton.IsEnabled = true;
        }
    });

    private void Finish(string text, string brush, double progress)
    {
        _importing = null; // also makes late progress reports ignored
        Form.IsEnabled = true;
        Progress.Value = progress;
        ShowStatus(text, brush);
    }

    private void ShowStatus(string text, string brush)
    {
        StatusText.Text = text;
        StatusText.Foreground = (Brush)FindResource(brush);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_importing != null)
        {
            // The first close stops the import and leaves the window open to show the outcome.
            e.Cancel = true;
            _importing.Cancel();
            ShowStatus("Stopping...", "TextBrush");
        }
        else _loading?.Cancel();
        base.OnClosing(e);
    }
}
