using Microsoft.UI.Xaml;

namespace MRHUMedLIS.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        // Without this the XamlRoot follows the Windows theme, so hosted popups such as
        // ContentDialog resolve dark-theme resources even though every page is light.
        RequestedTheme = ApplicationTheme.Light;
        UnhandledException += OnUnhandledException;
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        // The crash logger must never throw while the app is already failing.
        try
        {
            string directory;
            try { directory = Services.AppConfig.DataDirectory; }
            catch { directory = AppContext.BaseDirectory; }
            File.AppendAllText(Path.Combine(directory, "crash.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {e.Exception}\n\n");
        }
        catch { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var command = Environment.GetCommandLineArgs()[1..];
        if (Services.PasswordCommand.IsRequested(command))
        {
            // OnLaunched runs on the UI thread, whose synchronization context would deadlock the
            // blocking wait inside the command, so run it on a thread-pool thread instead.
            Environment.Exit(Task.Run(() => Services.PasswordCommand.Run(command)).GetAwaiter().GetResult());
        }

        // A second launch must not open another window over the session already on this workstation, so it
        // wakes the running instance instead. The lease is released when this process ends.
        if (!Services.SingleInstance.TryClaim())
        {
            Services.SingleInstance.SignalRunningInstance();
            Environment.Exit(0);
            return;
        }

        // The tray and the overdue monitor belong to the process, not to a signed-in window.
        OverdueWatch.Start();
        _window = new MainWindow();
        _window.Activate();
        Services.SingleInstance.WatchForShowRequests(() => OverdueWatch.Current?.PresentFromNewLaunch());
    }
}
