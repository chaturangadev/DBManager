using System.Text.Json;
using System.Text.Json.Serialization;

namespace DBManager.Core;

public interface ISecretProtector
{
    string? Protect(string? plainText);

    /// <summary>Returns null when the secret cannot be read, for example on another PC.</summary>
    string? Unprotect(string? protectedText);
}

public sealed class AppSettings
{
    public int MaxRows { get; set; } = 100_000;
    public double EditorFontSize { get; set; } = 13;
}

/// <summary>Reads and writes connections, settings and open tabs as JSON files in one folder.</summary>
public sealed class ProfileStore(string folder, ISecretProtector protector) : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private const string TabFile = "tabs.json";
    private FileStream? _tabLock;

    public string Folder { get; } = folder;

    public List<ConnectionProfile> LoadProfiles()
    {
        var profiles = Read<List<ConnectionProfile>>("connections.json") ?? [];
        foreach (var p in profiles)
            p.Password = p.SavePassword ? protector.Unprotect(p.ProtectedPassword) ?? "" : "";
        return profiles;
    }

    public void SaveProfiles(IEnumerable<ConnectionProfile> profiles)
    {
        var list = profiles.Select(p =>
        {
            var copy = p.Clone();
            copy.ProtectedPassword = p is { SavePassword: true, Auth: AuthMode.Password } ? protector.Protect(p.Password) : null;
            return copy;
        }).ToList();
        Write("connections.json", list);
    }

    public AppSettings LoadSettings() => Read<AppSettings>("settings.json") ?? new AppSettings();

    public void SaveSettings(AppSettings settings) => Write("settings.json", settings);

    /// <summary>False when another copy of the app is open. Only one may keep tabs, or each would overwrite the other's. Held until the app ends.</summary>
    public bool TryLockTabs()
    {
        if (_tabLock != null) return true;
        try
        {
            Directory.CreateDirectory(Folder);
            _tabLock = new FileStream(Path.Combine(Folder, "tabs.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose() => _tabLock?.Dispose();

    public List<SavedTab> LoadTabs()
    {
        var tabs = Read<List<SavedTab>>(TabFile) ?? [];
        foreach (var t in tabs) t.Text = protector.Unprotect(t.ProtectedText) ?? "";
        // Written by another Windows user or PC, for example on a USB stick. Keep the file, since it is still readable there.
        if (tabs.RemoveAll(t => t.Text.Length == 0) > 0) File.Copy(Path.Combine(Folder, TabFile), Path.Combine(Folder, TabFile + ".unreadable"), overwrite: true);
        return tabs;
    }

    public void SaveTabs(IReadOnlyList<SavedTab> tabs)
    {
        foreach (var t in tabs) t.ProtectedText = protector.Protect(t.Text);
        Write(TabFile, tabs);
    }

    private T? Read<T>(string file) where T : class
    {
        var path = Path.Combine(Folder, file);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json);
        }
        catch (JsonException)
        {
            // Keep the damaged file so nothing is lost, and start clean.
            File.Copy(path, path + ".damaged", overwrite: true);
            return null;
        }
    }

    private void Write<T>(string file, T value)
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, file);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Json));
        File.Move(temp, path, overwrite: true);
    }
}
