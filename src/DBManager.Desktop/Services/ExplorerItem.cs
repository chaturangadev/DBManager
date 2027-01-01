using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using DBManager.Core;

namespace DBManager.Desktop.Services;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

/// <summary>A node in the Object Explorer. Children load the first time it is expanded.</summary>
public sealed class ExplorerItem : Observable
{
    private bool _isExpanded, _isSelected, _isVisible = true, _loaded;
    private string _filter = "";

    public ExplorerItem(ServerConnection connection, ExplorerItem? parent, ExplorerNode? node)
    {
        Connection = connection;
        Parent = parent;
        Node = node;
        Title = node?.Title ?? connection.Profile.DisplayName;
        Detail = node != null ? node.Detail : (connection.IsReadOnly ? "read-only, " : "") + $"version {connection.Info.Version}";
        if (node == null || node.CanExpand) Children.Add(new ExplorerItem(connection, this, "Loading..."));
    }

    private ExplorerItem(ServerConnection connection, ExplorerItem parent, string message)
    {
        Connection = connection;
        Parent = parent;
        Title = message;
        IsMessage = true;
    }

    public ServerConnection Connection { get; }
    public ExplorerItem? Parent { get; }

    /// <summary>Null for the server itself and for messages.</summary>
    public ExplorerNode? Node { get; }
    public bool IsMessage { get; }
    public bool IsServer => Node == null && !IsMessage;
    public string Title { get; }
    public string? Detail { get; }
    public ObservableCollection<ExplorerItem> Children { get; } = [];
    public bool IsDimmed => IsMessage || Node?.IsUnavailable == true;
    public Brush ColorBrush => IsServer ? Connection.ColorBrush : Brushes.Transparent;

    public string Icon => IsMessage ? "" : Node?.Kind switch
    {
        null => "\uE968",
        NodeKind.Folder => "\uE8B7",
        NodeKind.Database => "\uEDA2",
        NodeKind.Table => "\uE80A",
        NodeKind.View => "\uE7B3",
        NodeKind.Procedure => "\uE943",
        NodeKind.Function => "\uE8EF",
        NodeKind.Column => "\uE8A1",
        NodeKind.Key => "\uE8D7",
        NodeKind.Index => "\uE8CB",
        NodeKind.Trigger => "\uE945",
        NodeKind.Login or NodeKind.User =>"\uE77B",
        _ => "\uE9D5",
    };

    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
    public bool IsVisible { get => _isVisible; private set => Set(ref _isVisible, value); }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (Set(ref _isExpanded, value) && value && !_loaded) _ = LoadAsync();
        }
    }

    public async Task LoadAsync()
    {
        if (IsMessage || Node is { CanExpand: false }) return;
        _loaded = true;
        try
        {
            var nodes = await Connection.Server.Explorer.GetChildrenAsync(Node, CancellationToken.None);
            Children.Clear();
            foreach (var node in nodes) Children.Add(new ExplorerItem(Connection, this, node));
            if (nodes.Count == 0) Children.Add(new ExplorerItem(Connection, this, "(none)"));
            ApplyFilter(_filter);
        }
        catch (Exception ex)
        {
            Log.Error("Object Explorer", ex);
            Children.Clear();
            Children.Add(new ExplorerItem(Connection, this, ex.Message));
            _loaded = false; // expanding again retries
        }
    }

    /// <summary>Shows only matching objects. Databases, folders and nodes not loaded yet always stay.</summary>
    public void ApplyFilter(string text)
    {
        _filter = text;
        foreach (var child in Children)
        {
            child.IsVisible = text.Length == 0 || child.Node?.Kind is not (NodeKind.Table or NodeKind.View or NodeKind.Procedure or NodeKind.Function)
                              || child.Title.Contains(text, StringComparison.CurrentCultureIgnoreCase);
            child.ApplyFilter(text);
        }
    }

    public string Database => Node?.Database ?? "";
}
