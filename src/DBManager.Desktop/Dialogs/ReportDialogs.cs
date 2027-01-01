using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using DBManager.Core;
using DBManager.Desktop.Services;

namespace DBManager.Desktop.Dialogs;

/// <summary>A heading line above a grid. Columns sort on the real value, not on its text.</summary>
public abstract class ReportDialog : SimpleDialog
{
    protected readonly TextBlock Intro = new() { Text = "Reading...", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
    protected readonly DataGrid Grid = new()
    {
        IsReadOnly = true, SelectionMode = DataGridSelectionMode.Single, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, BorderThickness = new Thickness(1),
    };

    protected ReportDialog(string title, double width, double height, string? action = null) : base(title, width, height)
    {
        AutomationProperties.SetName(Grid, title);
        var close = MakeButton("Close");
        close.IsCancel = true;
        var row = action == null ? ButtonRow(close) : ButtonRow(MakeButton(action, "PrimaryButton", (_, _) => OnAction()), close);
        var panel = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(Intro, Dock.Top);
        DockPanel.SetDock(row, Dock.Bottom);
        panel.Children.Add(Intro);
        panel.Children.Add(row);
        panel.Children.Add(Grid);
        Content = panel;
    }

    protected virtual void OnAction() { }

    protected void TextColumn(string header, string path, double width, IValueConverter? converter = null) => Grid.Columns.Add(new DataGridTextColumn
    {
        Header = header, Binding = new Binding(path) { Converter = converter },
        Width = width > 0 ? width : new DataGridLength(1, DataGridLengthUnitType.Star),
    });

    protected void NumberColumn(string header, string path, string? format = null)
    {
        var right = new Style(typeof(TextBlock));
        right.Setters.Add(new Setter(HorizontalAlignmentProperty, HorizontalAlignment.Right));
        var binding = new Binding(path) { ConverterCulture = CultureInfo.InvariantCulture };
        if (format == null) binding.Converter = new SizeConverter(); else binding.StringFormat = format;
        Grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = binding, ElementStyle = right, Width = 105 });
    }

    private sealed class SizeConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is long bytes ? ValueFormatter.FormatSize(bytes) : "";
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}

public sealed class DependenciesWindow : ReportDialog
{
    private sealed record Row(string Direction, string Name, string Type, string Detail);

    public DependenciesWindow(ServerConnection connection, DbObjectRef obj) : base($"Dependencies of {obj.Schema}.{obj.Name}", 820, 520)
    {
        TextColumn("Direction", nameof(Row.Direction), 110);
        TextColumn("Name", nameof(Row.Name), 300);
        TextColumn("Type", nameof(Row.Type), 130);
        TextColumn("Through", nameof(Row.Detail), 0);
        Loaded += (_, _) => Ui.Run(async () =>
        {
            var found = await connection.Server.Reports.GetDependenciesAsync(obj, CancellationToken.None);
            Intro.Text = (found.Count == 0 ? "Nothing in this database uses it, and it uses nothing else. "
                             : $"{found.Count(d => d.UsesThis)} used by, {found.Count(d => !d.UsesThis)} uses. ")
                         + "Apps, other databases and SQL built as text can't be seen here.";
            Grid.ItemsSource = found.Select(d => new Row(d.UsesThis ? "Used by" : "Uses", d.Name, d.Type, d.Detail)).ToList();
        }, "Couldn't read the dependencies");
    }
}

/// <summary>Shows what mentions the old name before renaming, since that code isn't updated.</summary>
public sealed class RenameWindow : ActionDialog
{
    private readonly DbObjectRef _object;
    private readonly TextBox _name = new() { MaxLength = 128 };

    public RenameWindow(ServerConnection connection, DbObjectRef obj)
        : base(connection, $"Rename {obj.Schema}.{obj.Name}", "Rename", "Nothing was changed.", 520)
    {
        _object = obj;
        _name.Text = obj.Name;
        AutomationProperties.SetName(_name, "New name");
        _name.TextChanged += (_, _) => CanApply = NewName.Length > 0 && NewName != obj.Name;
        var users = Paragraph("Checking what uses it...", 0);
        var body = new StackPanel();
        body.Children.Add(Paragraph("New name", 5));
        body.Children.Add(_name);
        body.Children.Add(new ScrollViewer { Content = users, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 14, 0, 0) });
        SetBody(body);
        Loaded += (_, _) =>
        {
            _name.Focus();
            _name.SelectAll();
            Ui.Run(async () =>
            {
                try
                {
                    var found = (await connection.Server.Reports.GetDependenciesAsync(obj, CancellationToken.None)).Where(d => d.UsesThis && d.ByName).ToList();
                    users.Text = found.Count == 0
                        ? "Nothing in this database mentions it. Apps and other databases that use the old name will stop working."
                        : "These mention the old name and stop working until you update them:\n\n"
                          + string.Join("\n", found.Select(d => $"•  {d.Name} ({(d.Detail.Length > 0 ? d.Detail : d.Type)})"))
                          + "\n\nSo will apps and other databases that use it.";
                }
                catch (Exception ex)
                {
                    Log.Error("Rename", ex);
                    users.Text = $"Couldn't check what uses it, so be careful. {ex.Message}";
                }
            });
        };
    }

    private string NewName => _name.Text.Trim();

    protected override Task ApplyAsync() => Connection.Server.Admin.RenameObjectAsync(_object, NewName, CancellationToken.None);
}

/// <summary>Every database on the server, or every table in one database.</summary>
public sealed class DiskUseWindow : ReportDialog
{
    public DiskUseWindow(ServerConnection connection, string database)
        : base(database.Length == 0 ? $"Disk use on {connection.Profile.DisplayName}" : $"Disk use in {database}", 860, 580)
    {
        var reports = connection.Server.Reports;
        if (database.Length == 0)
        {
            TextColumn("Database", nameof(DatabaseSize.Name), 0);
            NumberColumn("Total", nameof(DatabaseSize.TotalBytes));
            NumberColumn("Data", nameof(DatabaseSize.DataBytes));
            NumberColumn("Log", nameof(DatabaseSize.LogBytes));
            Loaded += (_, _) => Ui.Run(async () =>
            {
                var sizes = await reports.GetDatabaseSizesAsync(CancellationToken.None);
                Intro.Text = $"{sizes.Count} databases, {ValueFormatter.FormatSize(sizes.Sum(s => s.TotalBytes))} in total. " +
                             "0.0 MB can mean you don't have permission to see a database's files.";
                Grid.ItemsSource = sizes;
            }, "Couldn't read the disk use");
            return;
        }
        TextColumn("Schema", nameof(TableSize.Schema), 100);
        TextColumn("Table", nameof(TableSize.Name), 0);
        NumberColumn("Rows", nameof(TableSize.Rows), "N0");
        NumberColumn("Total", nameof(TableSize.TotalBytes));
        NumberColumn("Data", nameof(TableSize.DataBytes));
        NumberColumn("Indexes", nameof(TableSize.IndexBytes));
        NumberColumn("Unused", nameof(TableSize.UnusedBytes));
        Loaded += (_, _) => Ui.Run(async () =>
        {
            var space = await reports.GetSpaceAsync(database, CancellationToken.None);
            Grid.ItemsSource = await reports.GetTableSizesAsync(database, CancellationToken.None);
            Intro.Text = $"Data files: {ValueFormatter.FormatSize(space.DataBytes)}, {ValueFormatter.FormatSize(space.DataUsedBytes)} used.   " +
                         $"Log files: {ValueFormatter.FormatSize(space.LogBytes)}, {ValueFormatter.FormatSize(space.LogUsedBytes)} used.";
        }, "Couldn't read the disk use");
    }
}

public sealed class SlowQueriesWindow : ReportDialog
{
    public SlowQueriesWindow(ServerConnection connection) : base($"Slowest queries on {connection.Profile.DisplayName}", 1100, 620, "Open in new tab")
    {
        TextColumn("Query", nameof(SlowQuery.Sql), 0, new CellConverter("", true));
        TextColumn("Database", nameof(SlowQuery.Database), 130);
        NumberColumn("Total seconds", nameof(SlowQuery.TotalSeconds), "N1");
        NumberColumn("Average ms", nameof(SlowQuery.AverageMs), "N1");
        NumberColumn("Runs", nameof(SlowQuery.Runs), "N0");
        NumberColumn("Average reads", nameof(SlowQuery.AverageReads), "N0");
        Grid.Columns.Add(new DataGridTextColumn { Header = "Last run", Binding = new Binding(nameof(SlowQuery.LastRun)) { StringFormat = "yyyy-MM-dd HH:mm" }, Width = 130 });
        Grid.MouseDoubleClick += (_, e) => { if (e.ChangedButton == MouseButton.Left) OnAction(); };
        Loaded += (_, _) => Ui.Run(async () =>
        {
            Grid.ItemsSource = await connection.Server.Reports.GetSlowQueriesAsync(CancellationToken.None);
            Intro.Text = "The queries that took the most time in total. Click a heading to sort. " +
                         "SQL Server forgets these when it restarts or runs short of memory, so this isn't a full history.";
        }, "Couldn't read the slowest queries");
    }

    public SlowQuery? Selected { get; private set; }

    protected override void OnAction()
    {
        if (Grid.SelectedItem is not SlowQuery query) return;
        Selected = query;
        DialogResult = true;
    }
}
