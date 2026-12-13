using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DBManager.Core;
using DBManager.Desktop.Services;

namespace DBManager.Desktop.Dialogs;

public partial class BackupWindow : Window
{
    private readonly ServerConnection _connection;
    private readonly string _database;
    private CancellationTokenSource? _cts;

    public BackupWindow(ServerConnection connection, string database)
    {
        InitializeComponent();
        _connection = connection;
        _database = database;
        HeadingText.Text = $"Back up {database}";
        PathNote.Text = $"The path is on {connection.Profile.Server}, not necessarily this PC. The SQL Server service needs permission to write there.";
        CompressBox.IsEnabled = connection.Info.SupportsBackupCompression;
        CompressBox.IsChecked = connection.Info.SupportsBackupCompression;
        if (!connection.Info.SupportsBackupCompression) CompressBox.Content = "Compress (not available in SQL Server Express)";
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Loaded += (_, _) => Ui.Run(async () =>
        {
            var folder = (await connection.Server.Backup.GetDefaultDirectoryAsync(CancellationToken.None)).TrimEnd('\\', '/');
            if (PathBox.Text.Length == 0) PathBox.Text = folder.Length == 0 ? FileName() : folder + Separator(folder) + FileName();
        });
    }

    private BackupType Type => (BackupType)TypeBox.SelectedIndex;
    private static string Separator(string folder) => folder.StartsWith('/') ? "/" : "\\";

    private string FileName()
    {
        var safe = string.Concat(_database.Select(c => "\\/:*?\"<>|".Contains(c) ? '_' : c));
        var suffix = Type switch { BackupType.Differential => "_diff", BackupType.Log => "_log", _ => "" };
        return $"{safe}{suffix}_{DateTime.Now:yyyyMMdd_HHmmss}.{(Type == BackupType.Log ? "trn" : "bak")}";
    }

    private void OnTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || PathBox == null) return;
        var cut = PathBox.Text.LastIndexOfAny(['\\', '/']);
        if (cut >= 0) PathBox.Text = PathBox.Text[..(cut + 1)] + FileName();
        // Differential backups depend on the regular chain, so they can't be copy-only.
        CopyOnlyBox.IsEnabled = Type != BackupType.Differential;
        CopyOnlyBox.IsChecked = Type != BackupType.Differential;
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var cut = PathBox.Text.LastIndexOfAny(['\\', '/']);
        var browser = new ServerBrowserWindow(_connection, cut > 0 ? PathBox.Text[..cut] : "", pickFolder: true) { Owner = this };
        if (browser.ShowDialog() != true) return;
        var folder = browser.SelectedPath.TrimEnd('\\', '/');
        PathBox.Text = folder + Separator(folder) + (cut >= 0 ? PathBox.Text[(cut + 1)..] : FileName());
    }

    private void OnStart(object sender, RoutedEventArgs e) => Ui.Run(async () =>
    {
        if (PathBox.Text.Trim().Length == 0) return;
        var cts = _cts = new CancellationTokenSource();
        Form.IsEnabled = StartButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        Progress.Value = 0;
        StatusText.Foreground = (Brush)FindResource("TextBrush");
        try
        {
            await _connection.Server.Backup.BackupAsync(new BackupRequest(_database, PathBox.Text.Trim())
            {
                Type = Type, CopyOnly = CopyOnlyBox.IsChecked == true, Compress = CompressBox.IsChecked == true, Checksum = ChecksumBox.IsChecked == true,
                VerifyAfter = VerifyBox.IsChecked == true, OverwriteFile = OverwriteBox.IsChecked == true,
            }, new Progress<OperationProgress>(p =>
            {
                if (_cts != cts) return;
                if (p.Percent is { } percent) Progress.Value = percent;
                StatusText.Text = p.Message;
            }), cts.Token);
            Finish("Backup completed" + (VerifyBox.IsChecked == true ? " and verified." : "."), "SuccessBrush", 100);
            CloseButton.Content = "Close";
        }
        catch (OperationCanceledException)
        {
            Finish("Stopped. The file may be incomplete, so don't use it.", "WarningBrush", 0);
        }
        catch (Exception ex)
        {
            Log.Error("Backup", ex);
            Finish(ex.Message, "DangerBrush", 0);
        }
    });

    private void Finish(string text, string brush, double progress)
    {
        _cts = null; // also makes late progress reports ignored
        Form.IsEnabled = StartButton.IsEnabled = true;
        Progress.Value = progress;
        StatusText.Text = text;
        StatusText.Foreground = (Brush)FindResource(brush);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_cts != null)
        {
            // The first close stops the backup and leaves the window open to show the outcome.
            e.Cancel = true;
            _cts.Cancel();
            StatusText.Text = "Stopping...";
        }
        base.OnClosing(e);
    }
}
