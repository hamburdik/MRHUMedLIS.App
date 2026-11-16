using Microsoft.UI.Xaml;

namespace MSHCMedLIS.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        // Without this the XamlRoot follows the Windows theme, so hosted popups such as
        // ContentDialog resolve dark-theme resources even though every page is light.
        RequestedTheme = ApplicationTheme.Light;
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

        _window = new MainWindow();
        _window.Activate();
    }
}
