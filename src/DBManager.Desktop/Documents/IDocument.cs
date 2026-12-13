using DBManager.Desktop.Services;

namespace DBManager.Desktop.Documents;

/// <summary>Something shown in a main window tab.</summary>
public interface IDocument : IAsyncDisposable
{
    ServerConnection Connection { get; }
    string Title { get; }
    string Database { get; }
    bool IsDirty { get; }

    /// <summary>Raised when Title or IsDirty changes.</summary>
    event EventHandler? StateChanged;

    /// <summary>Returns false if the user cancelled.</summary>
    Task<bool> SaveAsync();

    /// <summary>Asks about unsaved work. Returns false to keep the tab open.</summary>
    Task<bool> CanCloseAsync();
}
