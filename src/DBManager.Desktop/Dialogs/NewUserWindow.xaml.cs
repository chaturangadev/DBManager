using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using DBManager.Core;
using DBManager.Desktop.Services;

namespace DBManager.Desktop.Dialogs;

/// <summary>Creates a login and, if a database is chosen, its user there.</summary>
public partial class NewUserWindow : Window
{
    private const string NoDatabase = "(none for now)";
    private readonly ServerConnection _connection;
    private bool _running;

    public NewUserWindow(ServerConnection connection, string database)
    {
        InitializeComponent();
        _connection = connection;
        DatabaseBox.Items.Add(NoDatabase);
        if (database.Length > 0) DatabaseBox.Items.Add(database);
        DatabaseBox.SelectedIndex = DatabaseBox.Items.Count - 1;
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            Ui.Run(async () =>
            {
                foreach (var d in await connection.Server.Explorer.GetDatabasesAsync(CancellationToken.None))
                    if (d.IsOnline && !d.IsSystem && d.Name != database) DatabaseBox.Items.Add(d.Name);
                var options = await connection.Server.Admin.GetLoginOptionsAsync(CancellationToken.None);
                LoginBox.ItemsSource = options.Logins;
                WindowsOnlyText.Visibility = options.AcceptsPasswords ? Visibility.Collapsed : Visibility.Visible;
            }, "Couldn't read the server's logins");
        };
    }

    /// <summary>The database the user was added to, or empty.</summary>
    public string Database => DatabaseBox.SelectedIndex > 0 ? (string)DatabaseBox.SelectedItem : "";

    private LoginSource Source => (LoginSource)SourceBox.SelectedIndex;
    private string LoginName => Source == LoginSource.Existing ? LoginBox.SelectedItem as string ?? "" : NameBox.Text.Trim();

    private void OnSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        PasswordPanel.Visibility = Source == LoginSource.NewPassword ? Visibility.Visible : Visibility.Collapsed;
        ExistingPanel.Visibility = Source == LoginSource.Existing ? Visibility.Visible : Visibility.Collapsed;
        NamePanel.Visibility = Source == LoginSource.Existing ? Visibility.Collapsed : Visibility.Visible;
        NameLabel.Text = Source == LoginSource.NewWindows ? "Windows account, for example COMPANY\\nimal" : "User name";
        AutomationProperties.SetName(NameBox, NameLabel.Text);
        Check();
    }

    private void OnInput(object sender, RoutedEventArgs e) => Check();

    private void Check()
    {
        if (!IsInitialized) return;
        var mismatch = Source == LoginSource.NewPassword && RepeatBox.Password.Length > 0 && RepeatBox.Password != PasswordBox.Password;
        Show(mismatch ? "The passwords don't match." : "", "WarningBrush");
        CreateButton.IsEnabled = !_running && LoginName.Length > 0
            && (Source != LoginSource.NewPassword || (PasswordBox.Password.Length > 0 && RepeatBox.Password == PasswordBox.Password))
            && (Source != LoginSource.Existing || Database.Length > 0);
    }

    private void OnDatabaseChanged(object sender, SelectionChangedEventArgs e)
    {
        RoleList.Children.Clear();
        var database = Database;
        RolesPanel.Visibility = database.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Check();
        if (database.Length == 0) return;
        Ui.Run(async () =>
        {
            var roles = await _connection.Server.Admin.GetRolesAsync(database, CancellationToken.None);
            if (Database != database) return; // another database was chosen meanwhile
            RoleList.Children.Clear();
            foreach (var role in roles) RoleList.Children.Add(RoleBoxes.Create(role));
        }, $"Couldn't read the roles in {database}");
    }

    private void OnCreate(object sender, RoutedEventArgs e) => Ui.Run(async () =>
    {
        if (!Ui.CheckWritable(_connection)) return;
        var request = new NewUserRequest(Source, LoginName)
        {
            Password = Source == LoginSource.NewPassword ? PasswordBox.Password : "",
            EnforcePasswordPolicy = PolicyBox.IsChecked == true,
            Database = Database,
            Roles = RoleBoxes.Checked(RoleList),
        };
        SetRunning(true);
        Show("Creating...", "TextBrush");
        try
        {
            await _connection.Server.Admin.CreateUserAsync(request, CancellationToken.None);
            SetRunning(false);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            Log.Error("New user", ex);
            SetRunning(false);
            Show($"Nothing was created. {ex.Message}", "DangerBrush");
        }
    });

    private void SetRunning(bool running)
    {
        _running = running;
        Form.IsEnabled = CreateButton.IsEnabled = CancelButton.IsEnabled = !running;
    }

    private void Show(string text, string brush)
    {
        StatusText.Text = text;
        StatusText.Foreground = (Brush)FindResource(brush);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_running) e.Cancel = true;
        base.OnClosing(e);
    }
}
