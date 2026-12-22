using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using NpcAppearanceManager.App.ViewModels;
using NpcAppearanceManager.Core.Logging;
using NpcAppearanceManager.Core.Settings;
using NpcAppearanceManager.Core.Text;

namespace NpcAppearanceManager.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        NamLog.Write($"==== NAM {version?.ToString(3)} started ====");
        Core.Environment.Mo2Detector.LogOpened(e.Args);
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            NamLog.Write("Crash: " + args.ExceptionObject);
            NamLog.WriteRepeats();
            NamLog.Flush();
        };
        TaskScheduler.UnobservedTaskException += (_, args) => NamLog.Repeated("Error in background work", "Error in background work: " + args.Exception);
        UiTrail.Start();
        HangWatch.Start(Dispatcher);
        Dispatcher.ShutdownStarted += (_, _) => HangWatch.Closing();
        var window = new MainWindow(new MainViewModel(e.Args));
        MainWindow = window;
        window.Show();
#if DEBUG
        if (NamText.YourFile != null) Editing.AltEdit.Start(); // Alt+click a text to edit it: your own copy only
#endif
    }

    protected override void OnExit(ExitEventArgs e)
    {
        HangWatch.Closing();
        NamLog.WriteRepeats();
        NamLog.Write("NAM closed.");
        NamLog.Flush();
        base.OnExit(e);
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        NamLog.Write("Error: " + e.Exception);
        NamLog.Flush();
        Views.Message.Show(NamText.Get("Pop-ups / Something went wrong", ("error", e.Exception.Message), ("log", NamLog.FileName)),
            AppSettings.AppName, MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
