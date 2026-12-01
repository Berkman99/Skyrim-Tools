using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using NpcAppearanceManager.App.ViewModels;
using NpcAppearanceManager.Core.Logging;
using NpcAppearanceManager.Core.Settings;

namespace NpcAppearanceManager.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        NamLog.Write($"==== NAM {version?.ToString(3)} started ====");
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            NamLog.Write("Crash: " + args.ExceptionObject);
            NamLog.WriteRepeats();
            NamLog.Flush();
        };
        TaskScheduler.UnobservedTaskException += (_, args) => NamLog.Repeated("Error in background work", "Error in background work: " + args.Exception);
        var window = new MainWindow(new MainViewModel(e.Args));
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        NamLog.WriteRepeats();
        NamLog.Write("NAM closed.");
        NamLog.Flush();
        base.OnExit(e);
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        NamLog.Write("Error: " + e.Exception);
        NamLog.Flush();
        MessageBox.Show("Something went wrong:\n\n" + e.Exception.Message + $"\n\nDetails were saved to {NamLog.FileName} in NAM's saved-files folder (Settings, Location of saved files).",
            AppSettings.AppName, MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
