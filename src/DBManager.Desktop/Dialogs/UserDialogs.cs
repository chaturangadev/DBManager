using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using DBManager.Core;
using DBManager.Desktop.Services;

namespace DBManager.Desktop.Dialogs;

/// <summary>A dialog that makes one change. It stays open and shows the reason when the server refuses.</summary>
public abstract class ActionDialog : SimpleDialog
{
    private readonly string _failed;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, MinHeight = 18, MaxHeight = 110, Margin = new Thickness(0, 12, 0, 0) };
    private readonly DockPanel _panel = new() { Margin = new Thickness(20) };
    private readonly Button _ok, _cancel;
    private FrameworkElement? _body;
    private bool _running;

    protected ActionDialog(ServerConnection connection, string title, string action, string failed, double width, double height = double.NaN) : base(title, width, height)
    {
        Connection = connection;
        _failed = failed;
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Assertive);
        _ok = MakeButton(action, "PrimaryButton", (_, _) => Apply());
        _ok.IsDefault = true;
        _ok.IsEnabled = false;
        _cancel = MakeButton("Cancel");
        _cancel.IsCancel = true;
        var row = ButtonRow(_ok, _cancel);
        DockPanel.SetDock(row, Dock.Bottom);
        DockPanel.SetDock(_status, Dock.Bottom);
        _panel.Children.Add(row);
        _panel.Children.Add(_status);
        Content = _panel;
        Closing += (_, e) => e.Cancel = _running;
    }

    protected ServerConnection Connection { get; }
    protected bool CanApply { set => _ok.IsEnabled = value && !_running; }

    protected abstract Task ApplyAsync();

    protected void SetBody(FrameworkElement body) => _panel.Children.Add(_body = body);

    protected void ShowStatus(string text, string brush = "TextBrush")
    {
        _status.Text = text;
        _status.Foreground = Res<Brush>(brush);
    }

    protected static TextBlock Paragraph(string text, double bottom = 12) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, bottom) };

    private void Apply() => Ui.Run(async () =>
    {
        if (!Ui.CheckWritable(Connection)) return;
        SetRunning(true);
        ShowStatus("Working...");
        try
        {
            await ApplyAsync();
            SetRunning(false);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            Log.Error(Title, ex);
            SetRunning(false);
            ShowStatus($"{_failed} {ex.Message}", "DangerBrush");
        }
    });

    private void SetRunning(bool running)
    {
        _running = running;
        _ok.IsEnabled = _cancel.IsEnabled = !running;
        if (_body != null) _body.IsEnabled = !running;
    }
}

internal static class RoleBoxes
{
    public static CheckBox Create(RoleInfo role, bool isChecked = false)
    {
        // A TextBlock, because a plain string would lose its first underscore as an access key.
        var text = role.Description.Length > 0 ? $"{role.Name}: {role.Description}" : role.Name;
        var box = new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, Tag = role.Name, IsChecked = isChecked, Margin = new Thickness(0, 4, 0, 4) };
        AutomationProperties.SetName(box, text);
        return box;
    }

    public static List<string> Checked(Panel panel) => panel.Children.OfType<CheckBox>().Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList();
}

/// <summary>Roles of a user in one database, or of a login on the whole server when the database is empty.</summary>
public sealed class RolesWindow : ActionDialog
{
    private readonly string _database, _user;
    private readonly StackPanel _roles = new() { Margin = new Thickness(10, 4, 10, 4) };
    private IReadOnlyList<string> _before = [];

    public RolesWindow(ServerConnection connection, string database, string user)
        : base(connection, database.Length == 0 ? $"Server roles for {user}" : $"Roles for {user}", "Save", "Nothing was changed.", 540, 460)
    {
        _database = database;
        _user = user;
        var onServer = database.Length == 0;
        var body = new DockPanel();
        var intro = Paragraph(onServer
            ? $"What {user} can do on the whole of {connection.Profile.DisplayName}. Most logins need none of these. To give access to one database, use Users in that database."
            : $"What {user} can do in {database}:");
        DockPanel.SetDock(intro, Dock.Top);
        body.Children.Add(intro);
        body.Children.Add(new Border
        {
            BorderBrush = Res<Brush>("LineBrush"), BorderThickness = new Thickness(1), Background = Res<Brush>("CardBrush"),
            Child = new ScrollViewer { Content = _roles, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        });
        SetBody(body);
        Loaded += (_, _) => Ui.Run(async () =>
        {
            var admin = connection.Server.Admin;
            var all = await (onServer ? admin.GetServerRolesAsync(CancellationToken.None) : admin.GetRolesAsync(database, CancellationToken.None));
            _before = await (onServer ? admin.GetLoginRolesAsync(user, CancellationToken.None) : admin.GetUserRolesAsync(database, user, CancellationToken.None));
            foreach (var role in all)
            {
                var box = RoleBoxes.Create(role, _before.Contains(role.Name));
                box.Click += (_, _) => CanApply = !RoleBoxes.Checked(_roles).ToHashSet().SetEquals(_before);
                _roles.Children.Add(box);
            }
        }, "Couldn't read the roles");
    }

    protected override Task ApplyAsync()
    {
        var now = RoleBoxes.Checked(_roles);
        var (add, remove) = (now.Except(_before).ToList(), _before.Except(now).ToList());
        var admin = Connection.Server.Admin;
        return _database.Length == 0
            ? admin.ChangeServerRolesAsync(_user, add, remove, CancellationToken.None)
            : admin.ChangeRolesAsync(_database, _user, add, remove, CancellationToken.None);
    }
}

/// <summary>Allows or denies permissions given directly to one user. Changes to several objects are saved together.</summary>
public sealed class PermissionsWindow : ActionDialog
{
    private sealed record Row(Securable Item, string Text);
    private sealed record Choice(PermissionState State, string Text)
    {
        public override string ToString() => Text;
    }

    private readonly string _database, _user;
    private readonly TextBox _filter = new() { Margin = new Thickness(0, 0, 0, 8) };
    private readonly ListBox _list = new() { BorderThickness = new Thickness(1), DisplayMemberPath = nameof(Row.Text) };
    private readonly StackPanel _permissions = new();
    private readonly Dictionary<(SecurableRef, string), PermissionState> _saved = [], _pending = [];
    private List<Row> _rows = [];

    public PermissionsWindow(ServerConnection connection, string database, string user)
        : base(connection, $"Permissions for {user}", "Save", "Nothing was changed.", 820, 600)
    {
        _database = database;
        _user = user;
        AutomationProperties.SetName(_filter, "Filter objects");
        AutomationProperties.SetName(_list, "Objects");
        var body = new DockPanel();
        var intro = Paragraph($"Permissions given directly to {user} in {database}. Roles can allow more, and Deny overrides them. " +
                              "To let an app run every stored procedure, allow EXECUTE on the whole database.");
        DockPanel.SetDock(intro, Dock.Top);
        body.Children.Add(intro);
        var left = new DockPanel { Width = 360, Margin = new Thickness(0, 0, 16, 0) };
        DockPanel.SetDock(_filter, Dock.Top);
        DockPanel.SetDock(left, Dock.Left);
        left.Children.Add(_filter);
        left.Children.Add(_list);
        body.Children.Add(left);
        body.Children.Add(new ScrollViewer { Content = _permissions, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        SetBody(body);

        _filter.TextChanged += (_, _) => _list.ItemsSource = _rows.Where(r => r.Text.Contains(_filter.Text.Trim(), StringComparison.CurrentCultureIgnoreCase)).ToList();
        _list.SelectionChanged += (_, _) => ShowPermissions();
        Loaded += (_, _) => Ui.Run(async () =>
        {
            var admin = connection.Server.Admin;
            var items = await admin.GetSecurablesAsync(database, CancellationToken.None);
            foreach (var p in await admin.GetPermissionsAsync(database, user, CancellationToken.None)) _saved[(p.Target, p.Permission)] = p.State;
            var used = _saved.Keys.Select(k => k.Item1).ToHashSet();
            _rows = items.Select(s => new Row(s, Describe(s) + (used.Contains(s.Ref) ? "  (set)" : ""))).ToList();
            _list.ItemsSource = _rows;
            _list.SelectedIndex = 0;
        }, "Couldn't read the permissions");
    }

    private static string Describe(Securable s) => s.Ref.Kind switch
    {
        SecurableKind.Database => s.Type,
        SecurableKind.Schema => $"{s.Type} {s.Ref.Name}",
        _ => $"{s.Type} {s.Ref.Schema}.{s.Ref.Name}",
    };

    private static string Explain(string permission) => permission switch
    {
        "CONNECT" => "open the database", "SELECT" => "read rows", "INSERT" => "add rows", "UPDATE" => "change rows", "DELETE" => "delete rows",
        "EXECUTE" => "run procedures and functions", "VIEW DEFINITION" => "see the code and structure", "SHOWPLAN" => "see execution plans",
        "VIEW DATABASE STATE" => "see performance information", "REFERENCES" => "point foreign keys at it", "ALTER" => "change its structure",
        "CONTROL" => "do anything, like an owner", _ => "",
    };

    private PermissionState Saved((SecurableRef, string) key) => _saved.GetValueOrDefault(key);

    private void ShowPermissions()
    {
        _permissions.Children.Clear();
        if (_list.SelectedItem is not Row row) return;
        _permissions.Children.Add(new TextBlock { Text = Describe(row.Item), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 10) });
        // Also show anything already set that isn't normally offered, so it can be removed.
        var extra = _saved.Keys.Where(k => k.Item1 == row.Item.Ref).Select(k => k.Item2);
        foreach (var permission in row.Item.Permissions.Union(extra))
        {
            var key = (row.Item.Ref, permission);
            var choices = new List<Choice> { new(PermissionState.NotSet, "Not set"), new(PermissionState.Allow, "Allow"), new(PermissionState.Deny, "Deny") };
            if (Saved(key) == PermissionState.AllowAndPassOn) choices.Insert(2, new(PermissionState.AllowAndPassOn, "Allow, and pass on"));
            var state = _pending.GetValueOrDefault(key, Saved(key));
            var box = new ComboBox { Width = 140, ItemsSource = choices, SelectedItem = choices.First(c => c.State == state) };
            AutomationProperties.SetName(box, permission);
            box.SelectionChanged += (_, _) =>
            {
                var chosen = ((Choice)box.SelectedItem).State;
                if (chosen == Saved(key)) _pending.Remove(key); else _pending[key] = chosen;
                CanApply = _pending.Count > 0;
                ShowStatus(_pending.Count == 0 ? "" : _pending.Count == 1 ? "1 change to save." : $"{_pending.Count} changes to save.");
            };
            var explanation = Explain(permission);
            var line = new DockPanel { Margin = new Thickness(0, 0, 8, 6) };
            DockPanel.SetDock(box, Dock.Right);
            line.Children.Add(box);
            line.Children.Add(new TextBlock { Text = explanation.Length > 0 ? $"{permission}: {explanation}" : permission, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            _permissions.Children.Add(line);
        }
    }

    protected override Task ApplyAsync() => Connection.Server.Admin.SetPermissionsAsync(_database, _user,
        _pending.Select(p => new PermissionItem(p.Key.Item1, p.Key.Item2, p.Value)).ToList(), CancellationToken.None);
}

/// <summary>Connects users to logins on this server, usually after restoring a database from another one.</summary>
public sealed class MissingLoginsWindow : ActionDialog
{
    private const string Leave = "(leave as it is)";
    private readonly string _database;
    private readonly StackPanel _rows = new();

    public MissingLoginsWindow(ServerConnection connection, string database)
        : base(connection, $"Missing logins in {database}", "Fix", "Nothing was changed.", 600, 440)
    {
        _database = database;
        var body = new DockPanel();
        var intro = Paragraph("Looking for users without a login...");
        DockPanel.SetDock(intro, Dock.Top);
        body.Children.Add(intro);
        body.Children.Add(new ScrollViewer { Content = _rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        SetBody(body);
        Loaded += (_, _) => Ui.Run(async () =>
        {
            var found = await connection.Server.Admin.GetMissingLoginsAsync(database, CancellationToken.None);
            if (found.Users.Count == 0)
            {
                intro.Text = $"Every user in {database} has a login. There's nothing to fix.";
                return;
            }
            intro.Text = "These users can't sign in, because their login isn't on this server. This is normal after restoring from another server. " +
                         "Choose a login for each one. If it isn't listed, create it under Logins without choosing a database, then come back.";
            foreach (var user in found.Users)
            {
                var box = new ComboBox { Width = 260, ItemsSource = found.Logins.Prepend(Leave).ToList(), Tag = user };
                box.SelectedItem = found.Logins.FirstOrDefault(l => string.Equals(l, user, StringComparison.OrdinalIgnoreCase)) ?? Leave;
                AutomationProperties.SetName(box, $"Login for {user}");
                box.SelectionChanged += (_, _) => CanApply = Choices().Count > 0;
                var line = new DockPanel { Margin = new Thickness(0, 0, 8, 8) };
                DockPanel.SetDock(box, Dock.Right);
                line.Children.Add(box);
                line.Children.Add(new TextBlock { Text = user, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
                _rows.Children.Add(line);
            }
            CanApply = Choices().Count > 0;
        }, "Couldn't look for missing logins");
    }

    private List<(string User, string Login)> Choices() => _rows.Children.OfType<DockPanel>().Select(p => p.Children.OfType<ComboBox>().Single())
        .Where(b => (string)b.SelectedItem != Leave).Select(b => ((string)b.Tag, (string)b.SelectedItem)).ToList();

    protected override Task ApplyAsync() => Connection.Server.Admin.AssignLoginsAsync(_database, Choices(), CancellationToken.None);
}
