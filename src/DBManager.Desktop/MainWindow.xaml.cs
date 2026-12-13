using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DBManager.Core;
using DBManager.Desktop.Dialogs;
using DBManager.Desktop.Documents;
using DBManager.Desktop.Services;
using Microsoft.Win32;

namespace DBManager.Desktop;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<ExplorerItem> _roots = [];
    private int _queryNumber;
    private bool _closeConfirmed;

    public MainWindow()
    {
        InitializeComponent();
        Tree.ItemsSource = _roots;
        Bind(Key.N, () => NewQuery());
        Bind(Key.O, OpenFile);
        Bind(Key.S, () => Ui.Run(async () => { if (Current is { } d) await d.SaveAsync(); }, "Couldn't save"));
        Bind(Key.W, () => { if (Tabs.SelectedItem is TabItem t) Ui.Run(() => CloseTabAsync(t)); });
        ShowEmptyState();
    }

    private void Bind(Key key, Action action)
    {
        var command = new RoutedCommand();
        CommandBindings.Add(new CommandBinding(command, (_, _) => action()));
        InputBindings.Add(new KeyBinding(command, key, ModifierKeys.Control));
    }

    /// <summary>Runs once the window is visible, so the app appears immediately.</summary>
    public void Start(string[] files)
    {
        Dispatcher.BeginInvoke(() =>
        {
            Connect();
            foreach (var file in files) OpenFile(file);
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    // ---------- Documents ----------

    private IDocument? Current => (Tabs.SelectedItem as TabItem)?.Content as IDocument;
    private IEnumerable<TabItem> AllTabs => Tabs.Items.Cast<TabItem>();

    private void AddTab(IDocument document)
    {
        var title = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis };
        var close = new Button
        {
            Content = new TextBlock { Text = "\uE711", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 9 },
            Style = (Style)FindResource("FlatButton"), Padding = new Thickness(4), Margin = new Thickness(8, 0, -6, 0), ToolTip = "Close (Ctrl+W)",
            Focusable = false,
        };
        System.Windows.Automation.AutomationProperties.SetName(close, "Close tab");
        var header = new StackPanel { Orientation = Orientation.Horizontal, Background = Brushes.Transparent };
        header.Children.Add(new Border { Width = 4, Height = 14, CornerRadius = new CornerRadius(2), Margin = new Thickness(-4, 0, 6, 0), Background = document.Connection.ColorBrush });
        header.Children.Add(title);
        header.Children.Add(close);
        var tab = new TabItem { Header = header, Content = document };

        void Update()
        {
            title.Text = document.Title + (document.IsDirty ? " *" : "");
            header.ToolTip = $"{document.Title}\n{document.Connection.Profile.DisplayName}";
            System.Windows.Automation.AutomationProperties.SetName(tab, title.Text);
        }
        document.StateChanged += (_, _) => Update();
        Update();
        close.Click += (_, _) => Ui.Run(() => CloseTabAsync(tab));
        header.MouseDown += (_, e) => { if (e.ChangedButton == MouseButton.Middle) Ui.Run(() => CloseTabAsync(tab)); };
        Tabs.Items.Add(tab);
        Tabs.SelectedItem = tab;
        ShowEmptyState();
    }

    private async Task<bool> CloseTabAsync(TabItem tab)
    {
        var document = (IDocument)tab.Content;
        if (document.IsDirty) Tabs.SelectedItem = tab;
        if (!await document.CanCloseAsync()) return false;
        Tabs.Items.Remove(tab);
        ShowEmptyState();
        await document.DisposeAsync();
        return true;
    }

    private void ShowEmptyState()
    {
        Tabs.Visibility = Tabs.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = Tabs.Items.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        var connected = _roots.Count > 0;
        EmptyTitle.Text = connected ? "Nothing open" : "Connect to a server to begin";
        EmptyText.Text = connected ? "Open a query, or right-click anything in the Object Explorer to see what you can do with it."
            : "Your saved connections are kept on this PC, with passwords encrypted for your Windows account.";
        EmptyButton.Content = connected ? "New query" : "Connect";
        NewQueryButton.IsEnabled = OpenButton.IsEnabled = HistoryButton.IsEnabled = connected;
        ActivityButton.IsEnabled = connected;
        SaveButton.IsEnabled = Current is not (null or ActivityDocument);
    }

    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource == Tabs) SaveButton.IsEnabled = Current is not (null or ActivityDocument);
    }

    public QueryDocument? NewQuery(ServerConnection? connection = null, string? database = null, string text = "", string? title = null, bool run = false)
    {
        // Follow the current tab first, then the selected node in the tree.
        if (connection == null)
        {
            connection = Current?.Connection ?? (Tree.SelectedItem as ExplorerItem)?.Connection ?? _roots.FirstOrDefault()?.Connection;
            database ??= Current?.Database ?? (Tree.SelectedItem as ExplorerItem)?.Database;
        }
        if (connection == null)
        {
            Connect();
            return null;
        }
        var document = new QueryDocument(connection, database ?? "", title ?? $"Query {++_queryNumber}", text);
        AddTab(document);
        if (run) document.Run();
        return document;
    }

    private void OpenFile()
    {
        var dialog = new OpenFileDialog { Filter = "SQL files (*.sql)|*.sql|All files (*.*)|*.*", Multiselect = true };
        if (dialog.ShowDialog(this) == true)
            foreach (var file in dialog.FileNames) OpenFile(file);
    }

    private void OpenFile(string path)
    {
        if (AllTabs.FirstOrDefault(t => t.Content is QueryDocument q && string.Equals(q.FilePath, path, StringComparison.OrdinalIgnoreCase)) is { } open)
        {
            Tabs.SelectedItem = open;
            return;
        }
        Ui.Run(async () =>
        {
            var text = await File.ReadAllTextAsync(path);
            NewQuery(text: text, title: Path.GetFileName(path))?.MarkAsFile(path);
        }, "Couldn't open the file");
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            foreach (var f in files.Where(f => f.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))) OpenFile(f);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closeConfirmed || e.Cancel) return;
        // Checking for open transactions is asynchronous, so cancel now and close again once every tab agrees.
        e.Cancel = true;
        Ui.Run(async () =>
        {
            foreach (var tab in AllTabs.ToList())
                if (!await CloseTabAsync(tab)) return;
            _closeConfirmed = true;
            _ = Dispatcher.BeginInvoke(Close);
        });
    }

    // ---------- Toolbar ----------

    private void OnConnect(object sender, RoutedEventArgs e) => Connect();
    private void OnNewQuery(object sender, RoutedEventArgs e) => NewQuery();
    private void OnOpen(object sender, RoutedEventArgs e) => OpenFile();
    private void OnSave(object sender, RoutedEventArgs e) => Ui.Run(async () => { if (Current is { } d) await d.SaveAsync(); }, "Couldn't save");

    private void OnEmptyAction(object sender, RoutedEventArgs e)
    {
        if (_roots.Count > 0) NewQuery(); else Connect();
    }

    private void OnHistory(object sender, RoutedEventArgs e)
    {
        var dialog = new HistoryWindow { Owner = this };
        if (dialog.ShowDialog() == true && dialog.SelectedSql is { } sql) NewQuery(text: sql);
    }

    private void OnActivity(object sender, RoutedEventArgs e)
    {
        var connection = (Tree.SelectedItem as ExplorerItem)?.Connection ?? Current?.Connection ?? _roots.FirstOrDefault()?.Connection;
        if (connection != null) ShowActivity(connection);
    }

    private void ShowActivity(ServerConnection connection)
    {
        if (AllTabs.FirstOrDefault(t => t.Content is ActivityDocument a && a.Connection == connection) is { } open) Tabs.SelectedItem = open;
        else AddTab(new ActivityDocument(connection));
    }

    private void Connect()
    {
        var dialog = new ConnectWindow { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Result is not { } connection) return;
        var root = new ExplorerItem(connection, null, (ExplorerNode?)null) { IsSelected = true };
        _roots.Add(root);
        ShowEmptyState();
        Ui.Run(async () =>
        {
            await root.LoadAsync();
            root.IsExpanded = true;
            if (root.Children.FirstOrDefault(c => c.Node?.Key == "databases") is { } databases) databases.IsExpanded = true;
        });
    }

    // ---------- Object Explorer ----------

    private void OnFilterChanged(object sender, TextChangedEventArgs e)
    {
        foreach (var root in _roots) root.ApplyFilter(FilterBox.Text.Trim());
    }

    private void OnTreeRightClick(object sender, MouseButtonEventArgs e)
    {
        // The event tunnels from the outermost item, so the last one to run is the node under the mouse.
        if (sender is TreeViewItem item) item.IsSelected = true;
    }

    private void OnTreeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5 && Tree.SelectedItem is ExplorerItem item)
        {
            Refresh(item);
            e.Handled = true;
        }
    }

    private void OnTreeDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Tree.SelectedItem is not ExplorerItem { Node: { Kind: not NodeKind.Folder, Object: { } obj } } item) return;
        if (obj.Kind is NodeKind.Table or NodeKind.View) SelectTop(item, obj);
        else if (obj.Kind is NodeKind.Procedure or NodeKind.Function or NodeKind.Trigger) Script(item, obj, ScriptAction.Alter);
        else return;
        e.Handled = true;
    }

    private static void Refresh(ExplorerItem item)
    {
        item.Connection.ForgetSchemas();
        var target = item.Node is { CanExpand: false } ? item.Parent : item;
        if (target != null) Ui.Run(target.LoadAsync);
    }

    private void RefreshDatabases(ServerConnection connection)
    {
        var folder = _roots.FirstOrDefault(r => r.Connection == connection)?.Children.FirstOrDefault(c => c.Node?.Key == "databases");
        if (folder != null) Ui.Run(folder.LoadAsync);
    }

    private void OnTreeMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = Tree.ContextMenu!;
        menu.Items.Clear();
        if (Tree.SelectedItem is ExplorerItem { IsMessage: false } item) BuildMenu(menu, item);
        if (menu.Items.Count == 0) e.Handled = true;
    }

    private void BuildMenu(ContextMenu menu, ExplorerItem item)
    {
        var connection = item.Connection;
        var server = connection.Server;
        var writable = !connection.IsReadOnly;

        void Add(string header, Action action, bool enabled = true) => AddTo(menu, header, action, enabled);
        void Line() { if (menu.Items.Count > 0 && menu.Items[^1] is not Separator) menu.Items.Add(new Separator()); }

        if (item.IsServer)
        {
            Add("New query", () => NewQuery(connection, connection.Profile.Database));
            if (connection.Can(DbCapabilities.Sessions)) Add("Activity", () => ShowActivity(connection));
            Line();
            if (connection.Can(DbCapabilities.MultipleDatabases)) Add("New database...", () => NewDatabase(connection), writable);
            if (connection.Can(DbCapabilities.BackupRestore)) Add("Restore database...", () => Restore(connection, ""), writable);
            Line();
            Add("Refresh", () => Refresh(item));
            Add("Disconnect", () => Disconnect(item));
            return;
        }

        var node = item.Node!;
        var obj = node.Object;
        switch (node.Kind)
        {
            case NodeKind.Folder when node.Key == "databases":
                Add("New database...", () => NewDatabase(connection), writable);
                if (connection.Can(DbCapabilities.BackupRestore)) Add("Restore database...", () => Restore(connection, ""), writable);
                break;
            case NodeKind.Folder when node.Key == "tables":
                if (connection.Can(DbCapabilities.TableDesigner)) Add("New table...", () => AddTab(new DesignerDocument(connection, node.Database, null)), writable);
                break;
            case NodeKind.Database:
                Add("New query", () => NewQuery(connection, node.Database), !node.IsUnavailable);
                Line();
                if (connection.Can(DbCapabilities.BackupRestore))
                {
                    Add("Back up...", () => new BackupWindow(connection, node.Database) { Owner = this }.ShowDialog(), writable && !node.IsUnavailable);
                    Add("Restore...", () => Restore(connection, node.Database), writable);
                }
                Line();
                Add("Rename...", () => RenameDatabase(connection, node.Database), writable && !node.IsUnavailable);
                Add("Delete...", () => DeleteDatabase(connection, node.Database), writable);
                Line();
                Add("Copy name", () => Clipboard.SetText(node.Database));
                Add("Properties", () => new PropertiesWindow(connection, node.Database) { Owner = this }.ShowDialog());
                break;
            case NodeKind.Table:
                Add("Select top 1000 rows", () => SelectTop(item, obj!));
                if (connection.Can(DbCapabilities.DataEditing)) Add("Edit rows", () => AddTab(new DataDocument(connection, obj!)), writable);
                if (connection.Can(DbCapabilities.TableDesigner)) Add("Design", () => AddTab(new DesignerDocument(connection, node.Database, obj)), writable);
                Line();
                AddScriptMenu(menu, item, obj!, ScriptAction.Create, ScriptAction.Drop, ScriptAction.Select, ScriptAction.Insert, ScriptAction.Update, ScriptAction.Delete);
                AddObjectItems();
                break;
            case NodeKind.View:
                Add("Select top 1000 rows", () => SelectTop(item, obj!));
                Add("Modify", () => Script(item, obj!, ScriptAction.Alter));
                Line();
                AddScriptMenu(menu, item, obj!, ScriptAction.Create, ScriptAction.Alter, ScriptAction.Drop, ScriptAction.Select);
                AddObjectItems();
                break;
            case NodeKind.Procedure or NodeKind.Function:
                Add("Modify", () => Script(item, obj!, ScriptAction.Alter));
                Add("Execute...", () => Script(item, obj!, ScriptAction.Execute));
                Line();
                AddScriptMenu(menu, item, obj!, ScriptAction.Create, ScriptAction.Alter, ScriptAction.Drop, ScriptAction.Execute);
                AddObjectItems();
                break;
            case NodeKind.Trigger:
                Add("Modify", () => Script(item, obj!, ScriptAction.Alter));
                AddScriptMenu(menu, item, obj!, ScriptAction.Create, ScriptAction.Alter, ScriptAction.Drop);
                AddObjectItems();
                break;
            default:
                Add("Copy name", () => Clipboard.SetText(node.Title));
                break;
        }
        Line();
        Add("Refresh", () => Refresh(item));

        void AddObjectItems()
        {
            Add("Copy name", () => Clipboard.SetText(connection.Dialect.QualifiedName(obj!)));
            Line();
            Add("Delete...", () => DeleteObject(item, obj!), writable);
        }
    }

    private static void AddTo(ItemsControl menu, string header, Action action, bool enabled = true)
    {
        var entry = new MenuItem { Header = header, IsEnabled = enabled };
        entry.Click += (_, _) => action();
        menu.Items.Add(entry);
    }

    private void AddScriptMenu(ContextMenu menu, ExplorerItem item, DbObjectRef obj, params ScriptAction[] actions)
    {
        var parent = new MenuItem { Header = "Script as" };
        foreach (var action in actions) AddTo(parent, action.ToString().ToUpperInvariant(), () => Script(item, obj, action));
        menu.Items.Add(parent);
    }

    private void SelectTop(ExplorerItem item, DbObjectRef obj) =>
        NewQuery(item.Connection, obj.Database, item.Connection.Dialect.SelectTop(obj, 1000), obj.Name, run: true)?.MarkAsGenerated();

    private void Script(ExplorerItem item, DbObjectRef obj, ScriptAction action) => Ui.Run(async () =>
    {
        var text = await item.Connection.Server.Scripter.ScriptAsync(obj, action, CancellationToken.None);
        NewQuery(item.Connection, obj.Database, text, obj.Name)?.MarkAsGenerated();
    }, $"Couldn't script {obj.Name}");

    private void DeleteObject(ExplorerItem item, DbObjectRef obj)
    {
        var name = $"{obj.Schema}.{obj.Name}";
        var what = obj.Kind.ToString().ToLowerInvariant();
        var message = obj.Kind == NodeKind.Table ? $"Delete table {name} and all its data? This can't be undone." : $"Delete {what} {name}? This can't be undone.";
        if (!Ui.Confirm(message, $"Delete {what}")) return;
        Ui.Run(async () =>
        {
            await item.Connection.Server.Admin.DropObjectAsync(obj, CancellationToken.None);
            item.Connection.ForgetSchemas();
            if (item.Parent != null) await item.Parent.LoadAsync();
        }, $"Couldn't delete {name}");
    }

    private void NewDatabase(ServerConnection connection)
    {
        if (PromptWindow.Ask(this, "New database", "Database name", "Create") is not { } name) return;
        Ui.Run(async () =>
        {
            await connection.Server.Admin.CreateDatabaseAsync(name, CancellationToken.None);
            RefreshDatabases(connection);
        }, $"Couldn't create {name}");
    }

    private void RenameDatabase(ServerConnection connection, string database)
    {
        if (PromptWindow.Ask(this, $"Rename {database}", "New name", "Rename", database) is not { } name || name == database) return;
        Ui.Run(async () =>
        {
            await connection.Server.Admin.RenameDatabaseAsync(database, name, CancellationToken.None);
            RefreshDatabases(connection);
        }, $"Couldn't rename {database}");
    }

    private void DeleteDatabase(ServerConnection connection, string database)
    {
        if (!PromptWindow.ConfirmByName(this, $"Delete {database}",
                $"This permanently deletes {database} and everything in it on {connection.Profile.DisplayName}. Anyone connected to it is disconnected. Back it up first if you might need it.",
                database, "Delete database")) return;
        Ui.Run(async () =>
        {
            await connection.Server.Admin.DropDatabaseAsync(database, closeConnections: true, CancellationToken.None);
            RefreshDatabases(connection);
        }, $"Couldn't delete {database}");
    }

    private void Restore(ServerConnection connection, string database)
    {
        var dialog = new RestoreWindow(connection, database) { Owner = this };
        dialog.ShowDialog();
        if (dialog.DatabasesChanged) RefreshDatabases(connection);
    }

    private void Disconnect(ExplorerItem item) => Ui.Run(async () =>
    {
        foreach (var tab in AllTabs.Where(t => ((IDocument)t.Content).Connection == item.Connection).ToList())
            if (!await CloseTabAsync(tab)) return;
        _roots.Remove(item);
        ShowEmptyState();
    });
}
