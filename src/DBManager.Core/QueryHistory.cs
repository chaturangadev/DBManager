using System.Text.Json;

namespace DBManager.Core;

public sealed record HistoryEntry(DateTime Time, string Server, string Database, string Sql, double Seconds, bool Succeeded);

/// <summary>Keeps recent queries, one JSON object per line.</summary>
public sealed class QueryHistory(string folder)
{
    private const int MaxEntries = 1000;
    private readonly string _path = Path.Combine(folder, "history.jsonl");
    private readonly Lock _lock = new();

    public void Add(HistoryEntry entry)
    {
        // Scripts that mention a password (CREATE LOGIN and similar) must not end up on disk in plain text.
        if (entry.Sql.Contains("password", StringComparison.OrdinalIgnoreCase)) return;
        if (entry.Sql.Length > 100_000) return;
        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.AppendAllText(_path, JsonSerializer.Serialize(entry) + "\n");
        }
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<HistoryEntry> Load()
    {
        lock (_lock)
        {
            if (!File.Exists(_path)) return [];
            var entries = new List<HistoryEntry>();
            foreach (var line in File.ReadAllLines(_path))
            {
                try
                {
                    if (JsonSerializer.Deserialize<HistoryEntry>(line) is { } e) entries.Add(e);
                }
                catch (JsonException) { /* skip a half-written line */ }
            }
            if (entries.Count > MaxEntries)
            {
                entries.RemoveRange(0, entries.Count - MaxEntries);
                File.WriteAllLines(_path, entries.Select(e => JsonSerializer.Serialize(e)));
            }
            entries.Reverse();
            return entries;
        }
    }
}
