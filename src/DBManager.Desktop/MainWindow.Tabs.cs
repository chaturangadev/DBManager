using System.IO;
using System.Windows.Controls;
using System.Windows.Threading;
using DBManager.Core;
using DBManager.Desktop.Documents;
using DBManager.Desktop.Services;

namespace DBManager.Desktop;

/// <summary>
/// Keeps the open query tabs on disk, so closing the app or a crash never loses them. They come back after connecting to their server
/// again, because a tab can't run without a connection and the password may not be saved.
/// </summary>
public partial class MainWindow
{
    private readonly SemaphoreSlim _savingTabs = new(1, 1);
    private DispatcherTimer? _tabTimer;
    private List<SavedTab> _waitingTabs = [];
    private bool _keepsTabs, _tabsChanged;

    private void StartKeepingTabs()
    {
        try
        {
            if (!AppServices.Store.TryLockTabs()) return; // another copy of the app has them
            _waitingTabs = AppServices.Store.LoadTabs();
            _keepsTabs = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Saving now could overwrite tabs that couldn't be read, so ask about unsaved work on closing instead.
            Log.Error("Reading the saved tabs", ex);
            return;
        }
        _tabTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _tabTimer.Tick += async (_, _) => { if (_tabsChanged) await SaveTabsAsync(); };
        _tabTimer.Start();
        ShowEmptyState();
    }

    /// <summary>Returns false, and logs why, when the tabs couldn't be written.</summary>
    private async Task<bool> SaveTabsAsync()
    {
        await _savingTabs.WaitAsync();
        try
        {
            _tabsChanged = false;
            var tabs = new List<SavedTab>(_waitingTabs);
            foreach (var tab in AllTabs)
            {
                if (tab.Content is not QueryDocument document) continue;
                var saved = document.ToSavedTab();
                if (string.IsNullOrWhiteSpace(saved.Text)) continue;
                saved.IsSelected = tab.IsSelected;
                tabs.Add(saved);
            }
            await Task.Run(() => AppServices.Store.SaveTabs(tabs));
            return true;
        }
        catch (Exception ex)
        {
            _tabsChanged = true;
            Log.Error("Saving the open tabs", ex);
            return false;
        }
        finally { _savingTabs.Release(); }
    }

    private async Task ReopenTabsAsync(ServerConnection connection)
    {
        TabItem? selected = null;
        foreach (var tab in _waitingTabs.Where(t => t.Matches(connection.Profile)).ToList())
        {
            var (text, hasChanges) = (tab.Text, tab.HasChanges);
            if (tab is { FilePath: { } path, HasChanges: false })
            {
                try { text = await File.ReadAllTextAsync(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Error("Reopening a file", ex);
                    hasChanges = true; // the file is gone, so this is the only copy
                }
            }
            if (!_waitingTabs.Remove(tab)) continue;
            NewQuery(connection, tab.Database, text, tab.Title)?.Restore(tab, hasChanges);
            if (tab.IsSelected) selected = (TabItem)Tabs.SelectedItem;
            if (tab.Title.StartsWith("Query ", StringComparison.Ordinal) && int.TryParse(tab.Title.AsSpan(6), out var number)) _queryNumber = Math.Max(_queryNumber, number);
        }
        if (selected != null) Tabs.SelectedItem = selected;
    }
}
