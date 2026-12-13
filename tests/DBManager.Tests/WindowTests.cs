using System.Windows;
using DBManager.Core;
using DBManager.Desktop;
using DBManager.Desktop.Dialogs;
using DBManager.Desktop.Documents;
using DBManager.Desktop.Services;
using DBManager.SqlServer;
using ICSharpCode.AvalonEdit.CodeCompletion;

namespace DBManager.Tests;

/// <summary>XAML mistakes only appear when a window is created, so create every one of them.</summary>
public class WindowTests
{
    [Fact]
    public void Every_window_loads()
    {
        var failures = new List<string>();
        var thread = new Thread(() =>
        {
            var app = new App();
            app.InitializeComponent();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var server = new SqlServerProvider().CreateServer(new ConnectionProfile { Server = "none" });
            var connection = new ServerConnection(server, new ServerInfo("16.0", "Test", "me", true, true));
            var table = new DbObjectRef("db", "dbo", "T", NodeKind.Table);
            void Try(string name, Action create)
            {
                try { create(); }
                catch (Exception ex) { failures.Add($"{name}: {ex.GetBaseException().Message} {(ex as System.Windows.Markup.XamlParseException)?.LineNumber}"); }
            }
            Try("Connect", () => _ = new ConnectWindow());
            Try("Main", () => _ = new MainWindow());
            Try("Backup", () => _ = new BackupWindow(connection, "db"));
            Try("Restore", () => _ = new RestoreWindow(connection, "db"));
            Try("Properties", () => _ = new PropertiesWindow(connection, "db"));
            Try("Browser", () => _ = new ServerBrowserWindow(connection, "", true));
            Try("Text", () => _ = new TextWindow("a", "b"));
            Try("Script", () => _ = new ScriptWindow(new DesignScript("x", ["a"], ["b"]), () => Task.CompletedTask));
            Try("Query", () => _ = new QueryDocument(connection, "db", "q", "SELECT 1"));
            Try("Data", () => _ = new DataDocument(connection, table));
            Try("Designer", () => _ = new DesignerDocument(connection, "db", null));
            Try("Activity", () => _ = new ActivityDocument(connection));
            Try("Completion popup", () =>
            {
                var document = new QueryDocument(connection, "db", "q", "");
                var window = new Window { Content = document, Left = -5000, ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
                window.Show();
                var editor = (ICSharpCode.AvalonEdit.TextEditor)document.FindName("Editor");
                editor.TextArea.PerformTextInput("S");
                Assert.Empty(app.Windows.OfType<CompletionWindow>()); // one letter is too little to interrupt typing
                editor.TextArea.PerformTextInput("E");
                var popup = Assert.Single(app.Windows.OfType<CompletionWindow>());
                Assert.Contains(popup.CompletionList.CompletionData, d => d.Text == "SELECT");
                editor.TextArea.PerformTextInput(" ");
                Assert.Equal("SE ", editor.Text); // a space never accepts a suggestion
                window.Close();
            });
            app.Shutdown();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Empty(failures);
    }
}

public class ColumnListTests
{
    [Fact]
    public void Round_trips()
    {
        var parsed = ColumnList.Parse("A, [B, C] DESC,User asc");
        Assert.Equal([new IndexColumn("A"), new IndexColumn("B, C", true), new IndexColumn("User")], parsed);
        Assert.Equal("A, [B, C] DESC, [User]", ColumnList.Format(parsed, new TsqlDialect()));
    }
}
