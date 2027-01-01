using System.Text.Json.Serialization;

namespace DBManager.Core;

/// <summary>A query tab to reopen next time. Its text is encrypted on disk, because scripts can hold passwords.</summary>
public sealed class SavedTab
{
    public string Engine { get; set; } = "";
    public string Server { get; set; } = "";
    public AuthMode Auth { get; set; }
    public string UserName { get; set; } = "";
    public string ServerDisplayName { get; set; } = "";
    public string Database { get; set; } = "";
    public string Title { get; set; } = "";
    public string? FilePath { get; set; }

    /// <summary>False when the text is the same as in the file.</summary>
    public bool HasChanges { get; set; }
    public bool IsGenerated { get; set; }
    public bool IsSelected { get; set; }
    public string? ProtectedText { get; set; }

    [JsonIgnore] public string Text { get; set; } = "";

    /// <summary>Compares the server itself, not the saved connection, which may have been pointed somewhere else since.</summary>
    public bool Matches(ConnectionProfile profile) =>
        Engine == profile.Engine && string.Equals(Server, profile.Server, StringComparison.OrdinalIgnoreCase) && Auth == profile.Auth &&
        (Auth == AuthMode.Windows || string.Equals(UserName, profile.UserName, StringComparison.OrdinalIgnoreCase));
}
