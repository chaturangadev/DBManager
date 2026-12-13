using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DBManager.Core;
using DBManager.Desktop.Services;

namespace DBManager.Desktop.Documents;

public partial class ActivityDocument : UserControl, IDocument
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _busy;

    public ActivityDocument(ServerConnection connection)
    {
        InitializeComponent();
        Connection = connection;
        ColorBar.Background = connection.ColorBrush;
        _timer.Tick += (_, _) => { if (IsVisible) Refresh(); };
        Loaded += (_, _) => Refresh();
    }

    public ServerConnection Connection { get; }
    public string Title => "Activity";
    public string Database => "";
    public bool IsDirty => false;
    public event EventHandler? StateChanged { add { } remove { } }
    public Task<bool> SaveAsync() => Task.FromResult(true);
    public Task<bool> CanCloseAsync() => Task.FromResult(true);

    public ValueTask DisposeAsync()
    {
        _timer.Stop();
        return ValueTask.CompletedTask;
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => Refresh();
    private void OnAutoChanged(object sender, RoutedEventArgs e) => _timer.IsEnabled = AutoBox.IsChecked == true;

    private void Refresh()
    {
        if (_busy) return;
        _busy = true;
        Ui.Run(async () =>
        {
            try
            {
                var selected = (Grid.SelectedItem as SessionInfo)?.Id;
                var sessions = await Connection.Server.Admin.GetSessionsAsync(CancellationToken.None);
                var shown = ActiveBox.IsChecked == true ? sessions.Where(s => s.BlockedBy != null || s.Command.Length > 0).ToList() : sessions;
                Grid.ItemsSource = shown;
                Grid.SelectedItem = shown.FirstOrDefault(s => s.Id == selected);
                var blocked = sessions.Count(s => s.BlockedBy != null);
                StatusText.Text = $"{sessions.Count:N0} sessions  |  {blocked:N0} blocked  |  {DateTime.Now:HH:mm:ss}";
            }
            catch
            {
                // Stop the timer so one lost connection doesn't open an error box every five seconds.
                AutoBox.IsChecked = false;
                _timer.Stop();
                StatusText.Text = "Couldn't load sessions";
                throw;
            }
            finally { _busy = false; }
        }, "Couldn't load sessions");
    }

    private void OnKill(object sender, RoutedEventArgs e)
    {
        if (!Ui.CheckWritable(Connection) || Grid.SelectedItem is not SessionInfo s) return;
        if (!Ui.Confirm($"End session {s.Id} ({s.Login} on {s.Host}, {s.Program})?\n\nIts current work is rolled back, which can take a while.", "End session")) return;
        Ui.Run(async () =>
        {
            await Connection.Server.Admin.KillSessionAsync(s.Id, CancellationToken.None);
            Refresh();
        }, $"Couldn't end session {s.Id}");
    }
}
