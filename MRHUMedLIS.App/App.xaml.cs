using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace MRHUMedLIS.App;

public partial class App : Application
{
    private const string DiaryFile = "crash.log";
    private const uint MbIconWarning = 0x30;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private Window? _window;

    public App()
    {
        // A desktop that dies inside XAML itself is the failure with nothing left to report it, so both handlers go
        // on before the component that fails has any chance to throw.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Diary($"fatal {e.ExceptionObject}");
        UnhandledException += OnUnhandledException;
        InitializeComponent();
        // Without this the XamlRoot follows the Windows theme, so hosted popups such as
        // ContentDialog resolve dark-theme resources even though every page is light.
        RequestedTheme = ApplicationTheme.Light;
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        Diary($"unhandled {e.Exception}");
    }

    /// <summary>
    /// Appends one line to the launch record of this workstation. The logger runs while the application is already
    /// failing, so it never throws: it tries the data folder, the installation folder, then Temp, because the folder
    /// that cannot be written is often the reason the launch failed. The login page writes its offer decisions here
    /// too, since a workstation that shows no takeover button is otherwise undiagnosable from the other end.
    /// </summary>
    internal static void Diary(string line)
    {
        var text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}";
        foreach (var folder in DiaryFolders())
        {
            try
            {
                File.AppendAllText(Path.Combine(folder, DiaryFile), text);
                return;
            }
            catch (Exception) { }
        }
    }

    private static IEnumerable<string> DiaryFolders()
    {
        var data = Services.AppConfig.DataDirectory;
        if (!string.IsNullOrEmpty(data)) yield return data;
        yield return AppContext.BaseDirectory;
        yield return Path.GetTempPath();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        Diary($"launch {Environment.ProcessPath}");
        var command = Environment.GetCommandLineArgs()[1..];
        if (Services.PasswordCommand.IsRequested(command))
        {
            // OnLaunched runs on the UI thread, whose synchronization context would deadlock the
            // blocking wait inside the command, so run it on a thread-pool thread instead.
            Environment.Exit(Task.Run(() => Services.PasswordCommand.Run(command)).GetAwaiter().GetResult());
        }

        // A second launch must not open another window over the session already on this workstation, so it wakes the
        // running instance instead. The lease is released when this process ends. A hand-off that nobody reports is
        // what an operator on a new desktop reads as an installation that will not start.
        if (!Services.SingleInstance.TryClaim())
        {
            if (!Services.SingleInstance.SignalRunningInstance())
                MessageBoxW(IntPtr.Zero,
                    "MRHUMedLIS is already running on this computer, but no window answered this request.\n\n"
                    + "Wait a few seconds and try again, or open the laboratory icon in the notification area at the "
                    + "bottom right of the screen. If no window appears, end MRHUMedLIS.App.exe in Task Manager and "
                    + "start the program again.",
                    "MRHUMedLIS is already running", MbIconWarning);
            Environment.Exit(0);
            return;
        }

        // The first touch of the database prepares the schema and reads the wordings every window prints, so it runs
        // away from the UI thread: the login window is built against what is already known instead of waiting on SQLite.
        // A database this workstation cannot open yet is left for sign-in to name, exactly as before, so a window always
        // appears and carries the setup instruction instead of the process failing at launch.
        try { await Task.Run(Services.AppWordingSettingsService.PrepareForWindows); }
        catch (Exception ex)
        {
            // The login page prints this reason when it asks for the workstation license, so the record is for the
            // desktop that never gets that far.
            Diary($"database not ready {Services.AppConfig.Explain(ex)}");
        }
        // The tray and the overdue monitor belong to the process, not to a signed-in window.
        OverdueWatch.Start();
        try
        {
            _window = new MainWindow();
            _window.Activate();
        }
        catch (Exception ex)
        {
            // This method is async void, so the failure below takes the process with it. The record has to say why.
            Diary($"login window failed {Services.AppConfig.Explain(ex)}");
            throw;
        }
        Diary("login window shown");
        Services.SingleInstance.WatchForShowRequests(() => OverdueWatch.Current?.PresentFromNewLaunch());
    }
}
