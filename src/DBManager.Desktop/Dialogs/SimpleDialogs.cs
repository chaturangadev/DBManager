using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using DBManager.Core;
using DBManager.Desktop.Services;

namespace DBManager.Desktop.Dialogs;

/// <summary>Small dialogs built in code, since each is only a few controls.</summary>
public abstract class SimpleDialog : Window
{
    protected SimpleDialog(string title, double width, double height = double.NaN)
    {
        Title = title;
        Width = width;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)Application.Current.FindResource("DialogStyle");
        if (double.IsNaN(height))
        {
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
        }
        else Height = height;
    }

    protected T Res<T>(string key) => (T)FindResource(key);

    protected static Button MakeButton(string text, string? style = null, RoutedEventHandler? click = null)
    {
        var b = new Button { Content = text, Margin = new Thickness(8, 0, 0, 0) };
        if (style != null) b.Style = (Style)Application.Current.FindResource(style);
        if (click != null) b.Click += click;
        return b;
    }

    protected static StackPanel ButtonRow(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        foreach (var b in buttons) row.Children.Add(b);
        return row;
    }

    protected TextBox CodeBox(string text) => new()
    {
        Text = text, IsReadOnly = true, AcceptsReturn = true, FontFamily = Res<FontFamily>("CodeFont"), VerticalContentAlignment = VerticalAlignment.Top,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(8),
    };
}

/// <summary>Asks for a name, or asks the user to type a name to confirm something destructive.</summary>
public sealed class PromptWindow : SimpleDialog
{
    private readonly TextBox _box = new();

    private PromptWindow(string title, string label, string button, string value, string? mustMatch, string? message) : base(title, 440)
    {
        var panel = new StackPanel { Margin = new Thickness(20) };
        if (message != null) panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) });
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 5), TextWrapping = TextWrapping.Wrap });
        AutomationProperties.SetName(_box, label);
        _box.Text = value;
        panel.Children.Add(_box);
        var ok = MakeButton(button, mustMatch == null ? "PrimaryButton" : "DangerButton", (_, _) => DialogResult = true);
        ok.IsDefault = true;
        void Check() => ok.IsEnabled = mustMatch == null ? _box.Text.Trim().Length > 0 : _box.Text == mustMatch;
        _box.TextChanged += (_, _) => Check();
        Check();
        var cancel = MakeButton("Cancel");
        cancel.IsCancel = true;
        panel.Children.Add(ButtonRow(ok, cancel));
        Content = panel;
        Loaded += (_, _) => { _box.Focus(); _box.SelectAll(); };
    }

    public static string? Ask(Window owner, string title, string label, string button, string value = "")
    {
        var w = new PromptWindow(title, label, button, value, null, null) { Owner = owner };
        return w.ShowDialog() == true ? w._box.Text.Trim() : null;
    }

    public static bool ConfirmByName(Window owner, string title, string message, string name, string button) =>
        new PromptWindow(title, $"Type {name} to confirm", button, "", name, message) { Owner = owner }.ShowDialog() == true;
}

/// <summary>Sets a new password for a login. Stays open when the server refuses the password, so another can be tried.</summary>
public sealed class PasswordWindow : SimpleDialog
{
    public PasswordWindow(ServerConnection connection, string login) : base("Reset password", 440)
    {
        var first = new PasswordBox { MaxLength = 128 };
        var second = new PasswordBox { MaxLength = 128 };
        AutomationProperties.SetName(first, "New password");
        AutomationProperties.SetName(second, "New password again");
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, MinHeight = 18, Margin = new Thickness(0, 12, 0, 0) };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Assertive);
        var ok = MakeButton("Reset password", "PrimaryButton");
        ok.IsDefault = true;
        ok.IsEnabled = false;
        var cancel = MakeButton("Cancel");
        cancel.IsCancel = true;
        var running = false;

        void Show(string text, string brush)
        {
            status.Text = text;
            status.Foreground = Res<Brush>(brush);
        }
        void Check()
        {
            ok.IsEnabled = first.Password.Length > 0 && first.Password == second.Password;
            Show(second.Password.Length > 0 && !ok.IsEnabled ? "The passwords don't match." : "", "WarningBrush");
        }
        void SetRunning(bool value)
        {
            running = value;
            first.IsEnabled = second.IsEnabled = ok.IsEnabled = cancel.IsEnabled = !value;
        }
        first.PasswordChanged += (_, _) => Check();
        second.PasswordChanged += (_, _) => Check();
        ok.Click += (_, _) => Ui.Run(async () =>
        {
            if (!Ui.CheckWritable(connection)) return;
            SetRunning(true);
            try
            {
                await connection.Server.Admin.SetPasswordAsync(login, first.Password, CancellationToken.None);
                NewPassword = first.Password;
                SetRunning(false);
                DialogResult = true;
            }
            catch (Exception ex)
            {
                Log.Error("Reset password", ex);
                SetRunning(false);
                Show($"The password wasn't changed. {ex.Message}", "DangerBrush");
            }
        });
        Closing += (_, e) => e.Cancel = running;

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = $"Set a new password for {login}. Apps that sign in with the old one stop working until you update them.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14),
        });
        panel.Children.Add(new TextBlock { Text = "New password", Margin = new Thickness(0, 0, 0, 5) });
        panel.Children.Add(first);
        panel.Children.Add(new TextBlock { Text = "New password again", Margin = new Thickness(0, 12, 0, 5) });
        panel.Children.Add(second);
        panel.Children.Add(status);
        panel.Children.Add(ButtonRow(ok, cancel));
        Content = panel;
        Loaded += (_, _) => first.Focus();
    }

    public string NewPassword { get; private set; } = "";
}

/// <summary>Shows one long value.</summary>
public sealed class TextWindow : SimpleDialog
{
    public TextWindow(string title, string text) : base(title, 760, 520)
    {
        var panel = new DockPanel { Margin = new Thickness(16) };
        var close = MakeButton("Close");
        close.IsCancel = true;
        var row = ButtonRow(MakeButton("Copy", null, (_, _) => Clipboard.SetText(text)), close);
        DockPanel.SetDock(row, Dock.Bottom);
        panel.Children.Add(row);
        var box = CodeBox(text);
        box.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(box);
        Content = panel;
    }
}

/// <summary>Shows a designer script with its problems and runs it only when the user agrees.</summary>
public sealed class ScriptWindow : SimpleDialog
{
    public ScriptWindow(DesignScript script, Func<Task> apply) : base("Review changes", 820, 600)
    {
        var panel = new DockPanel { Margin = new Thickness(16) };
        var blocked = script.Blockers.Count > 0;
        if (blocked) AddNotice("Fix these first", script.Blockers, "DangerBrush", "DangerSoftBrush");
        if (script.Warnings.Count > 0) AddNotice("Check before you continue", script.Warnings, "WarningBrush", "WarningSoftBrush");

        var error = new TextBlock { Foreground = Res<Brush>("DangerBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        var cancel = MakeButton("Cancel");
        cancel.IsCancel = true;
        var run = MakeButton("Run script", "PrimaryButton");
        run.IsEnabled = !blocked;
        var running = false;
        run.Click += async (_, _) =>
        {
            running = true;
            run.IsEnabled = cancel.IsEnabled = false;
            error.Visibility = Visibility.Collapsed;
            try
            {
                await apply();
                running = false;
                DialogResult = true;
            }
            catch (Exception ex)
            {
                Log.Error("Table designer", ex);
                error.Text = $"Nothing was changed. {ex.Message}";
                error.Visibility = Visibility.Visible;
            }
            finally
            {
                running = false;
                run.IsEnabled = cancel.IsEnabled = true;
            }
        };
        Closing += (_, e) => e.Cancel = running;
        var row = ButtonRow(MakeButton("Copy", null, (_, _) => Clipboard.SetText(script.Sql)), run, cancel);
        DockPanel.SetDock(row, Dock.Bottom);
        DockPanel.SetDock(error, Dock.Bottom);
        panel.Children.Add(row);
        panel.Children.Add(error);
        panel.Children.Add(CodeBox(script.Sql));
        Content = panel;

        void AddNotice(string title, IReadOnlyList<string> lines, string color, string background)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Foreground = Res<Brush>(color) });
            foreach (var line in lines) stack.Children.Add(new TextBlock { Text = "•  " + line, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
            var border = new Border { Background = Res<Brush>(background), CornerRadius = new CornerRadius(4), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 10), Child = new ScrollViewer { Content = stack, MaxHeight = 130, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
            DockPanel.SetDock(border, Dock.Top);
            panel.Children.Add(border);
        }
    }
}

public sealed class PropertiesWindow : SimpleDialog
{
    public PropertiesWindow(ServerConnection connection, string database) : base($"{database} properties", 720, 560)
    {
        var grid = new DataGrid { IsReadOnly = true, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, CanUserSortColumns = false, BorderThickness = new Thickness(1) };
        grid.Columns.Add(new DataGridTextColumn { Header = "Group", Binding = new Binding("Group"), Width = 100 });
        grid.Columns.Add(new DataGridTextColumn { Header = "Property", Binding = new Binding("Name"), Width = 220 });
        grid.Columns.Add(new DataGridTextColumn { Header = "Value", Binding = new Binding("Value"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        var close = MakeButton("Close");
        close.IsCancel = close.IsDefault = true;
        var row = ButtonRow(close);
        DockPanel.SetDock(row, Dock.Bottom);
        var panel = new DockPanel { Margin = new Thickness(16) };
        panel.Children.Add(row);
        panel.Children.Add(grid);
        Content = panel;
        Loaded += (_, _) => Ui.Run(async () =>
            grid.ItemsSource = await connection.Server.Admin.GetDatabasePropertiesAsync(database, CancellationToken.None), "Couldn't read the properties");
    }
}

public sealed class HistoryWindow : SimpleDialog
{
    private readonly DataGrid _grid = new()
    {
        IsReadOnly = true, SelectionMode = DataGridSelectionMode.Single, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, BorderThickness = new Thickness(1),
    };

    public HistoryWindow() : base("Query history", 940, 600)
    {
        var entries = AppServices.History.Load();
        _grid.Columns.Add(new DataGridTextColumn { Header = "Time", Binding = new Binding("Time") { StringFormat = "yyyy-MM-dd HH:mm:ss" }, Width = 140 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Server", Binding = new Binding("Server"), Width = 130 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Database", Binding = new Binding("Database"), Width = 130 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Seconds", Binding = new Binding("Seconds") { StringFormat = "0.00" }, Width = 70 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Query", Binding = new Binding("Sql") { Converter = new CellConverter("", true) }, Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        _grid.ItemsSource = entries;

        var search = new TextBox { Margin = new Thickness(0, 0, 0, 10) };
        AutomationProperties.SetName(search, "Search history");
        search.TextChanged += (_, _) => _grid.ItemsSource = entries.Where(e =>
            e.Sql.Contains(search.Text, StringComparison.CurrentCultureIgnoreCase) || e.Database.Contains(search.Text, StringComparison.CurrentCultureIgnoreCase)).ToList();
        var note = new TextBlock { Text = "Search the last 1,000 queries. Scripts that mention a password are never stored.", Style = Res<Style>("Muted"), Margin = new Thickness(0, 0, 0, 8) };
        var open = MakeButton("Open in new tab", "PrimaryButton", (_, _) => Accept());
        open.IsDefault = true;
        var close = MakeButton("Close");
        close.IsCancel = true;
        var row = ButtonRow(open, close);

        var panel = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(note, Dock.Top);
        DockPanel.SetDock(search, Dock.Top);
        DockPanel.SetDock(row, Dock.Bottom);
        panel.Children.Add(note);
        panel.Children.Add(search);
        panel.Children.Add(row);
        panel.Children.Add(_grid);
        Content = panel;
        _grid.MouseDoubleClick += (_, e) => { if (e.ChangedButton == MouseButton.Left) Accept(); };
        Loaded += (_, _) => search.Focus();
    }

    public string? SelectedSql { get; private set; }

    private void Accept()
    {
        if (_grid.SelectedItem is not HistoryEntry e) return;
        SelectedSql = e.Sql;
        DialogResult = true;
    }
}

/// <summary>Browses folders as the server sees them, which may not be this PC.</summary>
public sealed class ServerBrowserWindow : SimpleDialog
{
    private readonly ServerConnection _connection;
    private readonly TextBox _path = new();
    private readonly ListBox _list = new() { BorderThickness = new Thickness(1) };
    private readonly bool _pickFolder;
    private string _folder = "";

    public ServerBrowserWindow(ServerConnection connection, string start, bool pickFolder) : base($"Files on {connection.Profile.Server}", 620, 520)
    {
        _connection = connection;
        _pickFolder = pickFolder;
        AutomationProperties.SetName(_path, "Path");
        AutomationProperties.SetName(_list, "Files");
        var up = MakeButton("Up", null, (_, _) => Navigate(ParentOf(_folder)));
        up.Margin = new Thickness(0, 0, 8, 0);
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(up, Dock.Left);
        top.Children.Add(up);
        top.Children.Add(_path);
        DockPanel.SetDock(top, Dock.Top);

        var ok = MakeButton(pickFolder ? "Use this folder" : "Select", "PrimaryButton", (_, _) => Accept());
        var cancel = MakeButton("Cancel");
        cancel.IsCancel = true;
        var row = ButtonRow(ok, cancel);
        DockPanel.SetDock(row, Dock.Bottom);
        var panel = new DockPanel { Margin = new Thickness(16) };
        panel.Children.Add(top);
        panel.Children.Add(row);
        panel.Children.Add(_list);
        Content = panel;

        var template = new FrameworkElementFactory(typeof(TextBlock));
        template.SetBinding(TextBlock.TextProperty, new Binding { Converter = new EntryConverter() });
        template.SetValue(MarginProperty, new Thickness(4, 2, 4, 2));
        _list.ItemTemplate = new DataTemplate { VisualTree = template };
        _list.MouseDoubleClick += (_, _) => Open();
        _list.SelectionChanged += (_, _) => { if (_list.SelectedItem is ServerPathEntry { IsDirectory: false } f) _path.Text = f.FullPath; };
        _path.KeyDown += (_, e) => { if (e.Key == Key.Enter) Navigate(_path.Text.Trim()); };
        Loaded += (_, _) => Navigate(start);
    }

    public string SelectedPath { get; private set; } = "";

    private static string ParentOf(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        var cut = trimmed.LastIndexOfAny(['\\', '/']);
        if (cut < 0) return "";
        var parent = trimmed[..cut];
        return parent.Length == 0 ? "/" : parent.EndsWith(':') ? parent + "\\" : parent;
    }

    private void Navigate(string path) => Ui.Run(async () =>
    {
        var entries = await _connection.Server.Backup.BrowseAsync(path, CancellationToken.None);
        _folder = path;
        _path.Text = path;
        _list.ItemsSource = _pickFolder ? entries.Where(e => e.IsDirectory).ToList() : entries;
    }, "Couldn't open the folder");

    private void Open()
    {
        if (_list.SelectedItem is not ServerPathEntry entry) return;
        if (entry.IsDirectory) Navigate(entry.FullPath); else Accept();
    }

    private void Accept()
    {
        if (!_pickFolder && _list.SelectedItem is ServerPathEntry { IsDirectory: true } folder)
        {
            Navigate(folder.FullPath);
            return;
        }
        if (_path.Text.Trim().Length == 0) return;
        SelectedPath = _path.Text.Trim();
        DialogResult = true;
    }

    private sealed class EntryConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            value is ServerPathEntry e ? (e.IsDirectory ? "📁  " : "📄  ") + e.Name : "";
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
    }
}
