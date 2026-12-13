using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DBManager.Core;
using DBManager.Desktop.Services;

namespace DBManager.Desktop.Dialogs;

public partial class ConnectWindow : Window
{
    private static readonly (string Name, string? Value)[] Colors =
        [("None", null), ("Red", "#DC2626"), ("Orange", "#EA580C"), ("Green", "#16A34A"), ("Blue", "#2563EB"), ("Purple", "#9333EA")];

    private readonly List<ConnectionProfile> _profiles;
    private ConnectionProfile _editing = new();
    private CancellationTokenSource? _cts;

    public ConnectWindow()
    {
        InitializeComponent();
        foreach (var c in Colors) ColorBox.Items.Add(new ComboBoxItem { Content = c.Name });
        _profiles = AppServices.Store.LoadProfiles();
        RefreshList();
        if (_profiles.Count > 0) ProfileList.SelectedIndex = 0;
        else Load(new ConnectionProfile { Server = "localhost" });
        Loaded += (_, _) => ServerBox.Focus();
    }

    public ServerConnection? Result { get; private set; }

    private void RefreshList()
    {
        ProfileList.ItemsSource = null;
        ProfileList.ItemsSource = _profiles;
        DeleteButton.IsEnabled = ProfileList.SelectedItem != null;
    }

    private void Load(ConnectionProfile p)
    {
        _editing = p.Clone();
        ServerBox.Text = p.Server;
        AuthBox.SelectedIndex = (int)p.Auth;
        UserBox.Text = p.UserName;
        PasswordBox.Password = p.Password;
        SavePasswordBox.IsChecked = p.SavePassword;
        DatabaseBox.Text = p.Database;
        EncryptBox.SelectedIndex = (int)p.Encrypt;
        TrustBox.IsChecked = p.TrustServerCertificate;
        NameBox.Text = p.Name;
        ColorBox.SelectedIndex = Math.Max(0, Array.FindIndex(Colors, c => c.Value == p.Color));
        ReadOnlyBox.IsChecked = p.IsReadOnly;
        StatusText.Text = "";
    }

    private ConnectionProfile Read()
    {
        var p = _editing.Clone();
        p.Server = ServerBox.Text.Trim();
        p.Auth = (AuthMode)AuthBox.SelectedIndex;
        p.UserName = UserBox.Text.Trim();
        p.Password = PasswordBox.Password;
        p.SavePassword = SavePasswordBox.IsChecked == true;
        p.Database = DatabaseBox.Text.Trim();
        p.Encrypt = (EncryptMode)EncryptBox.SelectedIndex;
        p.TrustServerCertificate = TrustBox.IsChecked == true;
        p.Name = NameBox.Text.Trim();
        p.Color = Colors[ColorBox.SelectedIndex].Value;
        p.IsReadOnly = ReadOnlyBox.IsChecked == true;
        return p;
    }

    private void OnSelected(object sender, SelectionChangedEventArgs e)
    {
        DeleteButton.IsEnabled = ProfileList.SelectedItem != null;
        if (ProfileList.SelectedItem is ConnectionProfile p) Load(p);
    }

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ProfileList.SelectedItem != null) OnConnect(sender, e);
    }

    private void OnNew(object sender, RoutedEventArgs e)
    {
        ProfileList.SelectedItem = null;
        Load(new ConnectionProfile());
        ServerBox.Focus();
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is not ConnectionProfile p || !Ui.Confirm($"Delete the saved connection {p.DisplayName}? The server itself isn't affected.", "Delete connection")) return;
        _profiles.Remove(p);
        AppServices.Store.SaveProfiles(_profiles);
        RefreshList();
        OnNew(sender, e);
    }

    private void OnAuthChanged(object sender, SelectionChangedEventArgs e) =>
        UserBox.IsEnabled = PasswordBox.IsEnabled = SavePasswordBox.IsEnabled = AuthBox.SelectedIndex == 1;

    private void OnTest(object sender, RoutedEventArgs e) => Ui.Run(async () =>
    {
        if (await TryAsync(Read()) is { } c) Show($"Connected to {c.Info.Edition}, version {c.Info.Version}, as {c.Info.Login}.", "SuccessBrush");
    });

    private void OnConnect(object sender, RoutedEventArgs e) => Ui.Run(async () =>
    {
        var profile = Read();
        if (await TryAsync(profile) is not { } connection) return;
        if (RememberBox.IsChecked == true)
        {
            var index = _profiles.FindIndex(p => p.Id == profile.Id);
            if (index >= 0) _profiles.RemoveAt(index);
            _profiles.Insert(0, profile); // most recent first
            AppServices.Store.SaveProfiles(_profiles);
        }
        Result = connection;
        DialogResult = true;
    });

    private async Task<ServerConnection?> TryAsync(ConnectionProfile profile)
    {
        if (_cts != null) return null;
        if (profile.Server.Length == 0)
        {
            Show("Enter a server name.", "DangerBrush");
            ServerBox.Focus();
            return null;
        }
        if (profile.Auth == AuthMode.Password && profile.UserName.Length == 0)
        {
            Show("Enter a user name.", "DangerBrush");
            UserBox.Focus();
            return null;
        }
        var cts = _cts = new CancellationTokenSource();
        TestButton.IsEnabled = ConnectButton.IsEnabled = false;
        Show("Connecting...", "MutedBrush");
        try
        {
            var server = AppServices.Provider(profile.Engine).CreateServer(profile);
            // The first use of the driver does some slow loading, so keep it off the window's thread.
            var info = await Task.Run(() => server.TestAsync(cts.Token), cts.Token);
            return new ServerConnection(server, info);
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
            {
                Log.Error("Connecting", ex);
                Show(Ui.Describe(ex), "DangerBrush");
            }
            return null;
        }
        finally
        {
            _cts = null;
            cts.Dispose();
            TestButton.IsEnabled = ConnectButton.IsEnabled = true;
        }
    }

    private void Show(string text, string brush)
    {
        StatusText.Text = text;
        StatusText.Foreground = (Brush)FindResource(brush);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _cts?.Cancel();
        base.OnClosing(e);
    }
}
