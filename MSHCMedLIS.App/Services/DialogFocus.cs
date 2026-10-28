using System.Runtime.InteropServices;
using System.Text;

namespace MSHCMedLIS.App.Services;

/// <summary>
/// Works around WebView2 in WinUI 3 opening the system print dialog behind the app window
/// (https://github.com/MicrosoftEdge/WebView2Feedback/issues/5743).
/// </summary>
public static class DialogFocus
{
    private const int AsfwAny = -1;

    public static HashSet<nint> VisibleWindows()
    {
        var windows = new HashSet<nint>();
        EnumWindows((window, _) =>
        {
            if (IsWindowVisible(window)) windows.Add(window);
            return true;
        }, 0);
        return windows;
    }

    /// <summary>Call from the foreground app just before the dialog opens so its process may take the foreground.</summary>
    public static void AllowAnyForeground() => AllowSetForegroundWindow(AsfwAny);

    public static async Task<bool> BringNewWindowToFrontAsync(HashSet<nint> before, string titleContains, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
            var dialog = VisibleWindows().FirstOrDefault(window => !before.Contains(window)
                && Title(window).Contains(titleContains, StringComparison.OrdinalIgnoreCase));
            if (dialog == 0) continue;
            BringWindowToTop(dialog);
            SetForegroundWindow(dialog);
            return true;
        }
        return false;
    }

    private static string Title(nint window)
    {
        var text = new StringBuilder(256);
        GetWindowText(window, text, text.Capacity);
        return text.ToString();
    }

    private delegate bool EnumWindowsProc(nint window, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);
}
