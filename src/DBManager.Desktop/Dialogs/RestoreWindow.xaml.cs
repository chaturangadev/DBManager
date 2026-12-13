using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DBManager.Core;
using DBManager.Desktop.Services;

namespace DBManager.Desktop.Dialogs;

public sealed class RestoreFile(BackupFileInfo info, string target) : Observable
{
    private string _target = target;
    public string LogicalName => info.LogicalName;
    public string Type => info.Type;
    public string PhysicalName => info.PhysicalName;
    public string Target { get => _target; set => Set(ref _target, value); }
}

public partial class RestoreWindow : Window
{
    private readonly ServerConnection _connection;
    private IReadOnlyList<DatabaseInfo> _databases = [];
    private (string Data, string Log) _folders = ("", "");
    private List<RestoreFile> _files = [];
    private string _readPath = "";
    private CancellationTokenSource? _cts;

    public RestoreWindow(ServerConnection connection, string database)
    {
        InitializeComponent();
        _connection = connection;
        TargetBox.Text = database;
        PathLabel.Text = $"Backup file on {connection.Profile.Server} (the server must be able to read it)";
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Loaded += (_, _) => Ui.Run(async () =>
        {
            var backup = connection.Server.Backup;
            _databases = await connection.Server.Explorer.GetDatabasesAsync(CancellationToken.None);
            _folders = await backup.GetDefaultFileDirectoriesAsync(CancellationToken.None);
            if (PathBox.Text.Length == 0)
            {
                var folder = (await backup.GetDefaultDirectoryAsync(CancellationToken.None)).TrimEnd('\\', '/');
                if (folder.Length > 0) PathBox.Text = folder + (folder.StartsWith('/') ? "/" : "\\");
            }
            UpdateState();
        }, "Couldn't read the server's settings");
    }

    /// <summary>True when the list of databases should be refreshed.</summary>
    public bool DatabasesChanged { get; private set; }

    private BackupSetInfo? Selected => SetGrid.SelectedItem as BackupSetInfo;
    private DatabaseInfo? Existing => _databases.FirstOrDefault(d => d.Name.Equals(TargetBox.Text.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Differential and log backups continue a restore that was left waiting.</summary>
    private bool ContinuesRestore => Selected?.Type is "Differential" or "Log";

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var cut = PathBox.Text.LastIndexOfAny(['\\', '/']);
        var browser = new ServerBrowserWindow(_connection, cut > 0 ? PathBox.Text[..cut] : "", pickFolder: false) { Owner = this };
        if (browser.ShowDialog() != true) return;
        PathBox.Text = browser.SelectedPath;
        OnRead(sender, e);
    }

    private void OnPathKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnRead(sender, e);
    }

    private void OnPathChanged(object sender, TextChangedEventArgs e)
    {
        // What is shown must always match the file that would be restored.
        if (PathBox.Text.Trim() == _readPath) return;
        SetGrid.ItemsSource = null;
        _files = [];
        FileGrid.ItemsSource = null;
        _readPath = "";
        UpdateState();
    }

    private void OnRead(object sender, RoutedEventArgs e) => Ui.Run(async () =>
    {
        var path = PathBox.Text.Trim();
        if (path.Length == 0) return;
        Show("Reading the backup file...", "MutedBrush");
        try
        {
            var sets = await _connection.Server.Backup.ReadSetsAsync(path, CancellationToken.None);
            if (PathBox.Text.Trim() != path) return;
            _readPath = path;
            SetGrid.ItemsSource = sets;
            SetGrid.SelectedItem = sets.LastOrDefault(s => s.Type == "Full") ?? sets.LastOrDefault();
            Show("", "MutedBrush");
        }
        catch (Exception ex)
        {
            Log.Error("Reading a backup", ex);
            Show(ex.Message, "DangerBrush");
        }
    });

    private void OnSetSelected(object sender, SelectionChangedEventArgs e) => Ui.Run(async () =>
    {
        _files = [];
        FileGrid.ItemsSource = null;
        UpdateState();
        if (Selected is not { } set) return;
        if (TargetBox.Text.Trim().Length == 0) TargetBox.Text = set.Database;
        var files = await _connection.Server.Backup.ReadFilesAsync(_readPath, set.Position, CancellationToken.None);
        if (Selected != set) return;
        _files = files.Select(f => new RestoreFile(f, "")).ToList();
        FileGrid.ItemsSource = _files;
        SuggestTargets();
        UpdateState();
    }, "Couldn't read the files in the backup");

    private void OnTargetChanged(object sender, TextChangedEventArgs e)
    {
        SuggestTargets();
        UpdateState();
    }

    /// <summary>Names files after the target database, so a copy never points at the original's files.</summary>
    private void SuggestTargets()
    {
        var name = string.Concat(TargetBox.Text.Trim().Select(c => "\\/:*?\"<>|".Contains(c) ? '_' : c));
        if (name.Length == 0) return;
        int data = 0, log = 0, other = 0;
        foreach (var f in _files)
        {
            f.Target = f.Type switch
            {
                "Data" => _folders.Data + name + (data++ == 0 ? ".mdf" : $"_{data}.ndf"),
                "Log" => _folders.Log + name + (log++ == 0 ? "_log.ldf" : $"_log{log}.ldf"),
                _ => _folders.Data + name + $"_{f.Type.ToLowerInvariant()}{++other}",
            };
        }
    }

    private void UpdateState()
    {
        if (!IsInitialized) return;
        FileGrid.IsEnabled = !ContinuesRestore;
        StartButton.IsEnabled = _cts == null && Selected != null && TargetBox.Text.Trim().Length > 0 && _files.Count > 0;
        var replaces = Existing != null && !ContinuesRestore;
        StartButton.Content = replaces ? "Replace and restore..." : "Restore";
        StartButton.Style = (Style)FindResource(replaces ? "DangerButton" : "PrimaryButton");
        TargetNote.Text = TargetBox.Text.Trim().Length == 0 ? "" : ContinuesRestore
            ? "This type of backup continues a restore that was left waiting for more backups."
            : Existing != null ? $"{Existing.Name} already exists. Restoring replaces everything in it." : "A new database will be created.";
        TargetNote.Foreground = (Brush)FindResource(replaces ? "DangerBrush" : "MutedBrush");
    }

    private void OnStart(object sender, RoutedEventArgs e) => Ui.Run(async () =>
    {
        FileGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (Selected is not { } set) return;
        // Check again: someone may have created the database since this window opened.
        _databases = await _connection.Server.Explorer.GetDatabasesAsync(CancellationToken.None);
        UpdateState();
        var target = Existing?.Name ?? TargetBox.Text.Trim();
        var replace = Existing != null && !ContinuesRestore;
        if (replace && !PromptWindow.ConfirmByName(this, $"Replace {target}",
                $"Everything now in {target} on {_connection.Profile.DisplayName} will be replaced by the backup from {set.Finished:yyyy-MM-dd HH:mm}. This can't be undone.", target, "Replace database")) return;

        var cts = _cts = new CancellationTokenSource();
        Form.IsEnabled = false;
        StartButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        Progress.Value = 0;
        try
        {
            await _connection.Server.Backup.RestoreAsync(new RestoreRequest(_readPath, set.Position, target)
            {
                Files = ContinuesRestore ? [] : _files.Select(f => (f.LogicalName, f.Target.Trim())).ToList(),
                IsLog = set.Type == "Log", ReplaceExisting = replace, LeaveRestoring = NoRecoveryBox.IsChecked == true,
                CloseConnections = CloseConnectionsBox.IsChecked == true,
            }, new Progress<OperationProgress>(p =>
            {
                if (_cts != cts) return;
                if (p.Percent is { } percent) Progress.Value = percent;
                Show(p.Message, "TextBrush");
            }), cts.Token);
            DatabasesChanged = true;
            CloseButton.Content = "Close";
            Finish(NoRecoveryBox.IsChecked == true ? $"Restored. {target} is waiting for more backups." : $"{target} was restored.", "SuccessBrush", 100);
        }
        catch (OperationCanceledException)
        {
            DatabasesChanged = true; // the tree must show the database's new state
            Finish($"Stopped. {target} may be unusable until a restore completes.", "WarningBrush", 0);
        }
        catch (Exception ex)
        {
            Log.Error("Restore", ex);
            Finish(ex.Message, "DangerBrush", 0);
        }
        _databases = await _connection.Server.Explorer.GetDatabasesAsync(CancellationToken.None);
        UpdateState();
    }, "Couldn't restore");

    private void Finish(string text, string brush, double progress)
    {
        _cts = null;
        Form.IsEnabled = true;
        Progress.Value = progress;
        Show(text, brush);
    }

    private void Show(string text, string brush)
    {
        StatusText.Text = text;
        StatusText.Foreground = (Brush)FindResource(brush);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_cts != null)
        {
            e.Cancel = true;
            if (Ui.Confirm("Stopping now can leave the database unusable until a restore completes. Stop anyway?", "Restore running")) _cts?.Cancel();
        }
        base.OnClosing(e);
    }
}
