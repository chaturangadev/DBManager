using System.IO;
using System.Windows;
using System.Windows.Threading;
using DBManager.Desktop.Services;

namespace DBManager.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log.Error("Fatal", a.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, a) => { Log.Error("Background task", a.Exception); a.SetObserved(); };

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
        window.Start(e.Args.Where(File.Exists).ToArray());
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Keep running: closing would lose unsaved queries in every tab.
        e.Handled = true;
        Log.Error("Unhandled", e.Exception);
        Ui.ShowError(e.Exception, "Something went wrong");
    }
}
