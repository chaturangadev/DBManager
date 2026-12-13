using System.IO;
using System.Windows;
using System.Windows.Media;
using DBManager.Core;
using DBManager.SqlServer;

namespace DBManager.Desktop.Services;

/// <summary>Shared state. This is also the only place that names a database engine.</summary>
public static class AppServices
{
    public static IReadOnlyList<IDbProvider> Providers { get; } = [new SqlServerProvider()];

    public static string DataFolder { get; } = FindDataFolder();
    public static ProfileStore Store { get; } = new(DataFolder, new DpapiProtector());
    public static QueryHistory History { get; } = new(DataFolder);
    public static AppSettings Settings { get; } = Store.LoadSettings();

    public static IDbProvider Provider(string engine) =>
        Providers.FirstOrDefault(p => p.Engine == engine) ?? throw new NotSupportedException($"This version can't connect to {engine}.");

    // A DBManagerData folder beside the exe makes the app fully portable, for example on a USB stick.
    private static string FindDataFolder()
    {
        var portable = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? ".", "DBManagerData");
        return Directory.Exists(portable) ? portable
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DBManager");
    }
}

/// <summary>One connected server, shared by the tree and every tab opened from it.</summary>
public sealed class ServerConnection(IDbServer server, ServerInfo info)
{
    private readonly Dictionary<string, Task<IReadOnlyList<SchemaObject>>> _schemas = new(StringComparer.OrdinalIgnoreCase);

    public IDbServer Server { get; } = server;
    public ServerInfo Info { get; } = info;
    public ConnectionProfile Profile => Server.Profile;
    public ISqlDialect Dialect => Server.Provider.Dialect;
    public bool IsReadOnly => Profile.IsReadOnly;
    public bool Can(DbCapabilities capability) => Server.Provider.Capabilities.HasFlag(capability);

    public Brush ColorBrush => Profile.Color is { Length: > 0 } c ? (Brush)new BrushConverter().ConvertFromInvariantString(c)! : Brushes.Transparent;

    /// <summary>Names for code completion, loaded once per database until a script changes something.</summary>
    public Task<IReadOnlyList<SchemaObject>> GetSchemaAsync(string database)
    {
        if (_schemas.TryGetValue(database, out var task) && !task.IsFaulted && !task.IsCanceled) return task;
        return _schemas[database] = Server.Explorer.GetSchemaAsync(database, CancellationToken.None);
    }

    public void ForgetSchemas() => _schemas.Clear();
}

/// <summary>Writes one small text file per day and keeps two weeks of them.</summary>
public static class Log
{
    private static readonly Lock Gate = new();

    public static void Error(string context, Exception? ex)
    {
        try
        {
            lock (Gate)
            {
                var folder = Path.Combine(AppServices.DataFolder, "logs");
                Directory.CreateDirectory(folder);
                var file = Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd}.log");
                if (!File.Exists(file))
                    foreach (var old in Directory.GetFiles(folder, "*.log").Where(f => File.GetLastWriteTime(f) < DateTime.Now.AddDays(-14))) File.Delete(old);
                File.AppendAllText(file, $"{DateTime.Now:HH:mm:ss} {context}: {ex}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Logging must never be the thing that breaks the app.
        }
    }
}

public static class Ui
{
    private static Window? Owner => Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current.MainWindow;

    public static void ShowError(Exception ex, string title)
    {
        Log.Error(title, ex);
        Show(Describe(ex), title, MessageBoxImage.Error);
    }

    public static void ShowInfo(string message, string title) => Show(message, title, MessageBoxImage.Information);

    private static void Show(string message, string title, MessageBoxImage image)
    {
        if (Owner is { IsVisible: true } owner) MessageBox.Show(owner, message, title, MessageBoxButton.OK, image);
        else MessageBox.Show(message, title, MessageBoxButton.OK, image);
    }

    public static bool Confirm(string message, string title) =>
        MessageBox.Show(Owner!, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    /// <summary>Null means cancel.</summary>
    public static bool? AskSave(string message) =>
        MessageBox.Show(Owner!, message, "Unsaved changes", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning) switch
        {
            MessageBoxResult.Yes => true, MessageBoxResult.No => false, _ => null,
        };

    public static string Describe(Exception ex)
    {
        var text = ex.Message;
        // The most common first-connection problem, and SqlClient's own wording doesn't say what to do.
        if (text.Contains("certificate chain", StringComparison.OrdinalIgnoreCase))
            text = "The server uses a certificate this PC doesn't trust, which is normal for a local or internal server. " +
                   "If you know this server, tick \"Trust server certificate\" and try again.";
        return text;
    }

    /// <summary>Runs an async action from an event handler and shows any error.</summary>
    public static async void Run(Func<Task> action, string errorTitle = "The action failed")
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowError(ex, errorTitle); }
    }

    /// <summary>Returns false, after explaining why, when the connection is marked read-only.</summary>
    public static bool CheckWritable(ServerConnection connection)
    {
        if (!connection.IsReadOnly) return true;
        ShowInfo($"{connection.Profile.DisplayName} is marked read-only, so this action is turned off. You can change that in the connection's settings.", "Read-only connection");
        return false;
    }
}
