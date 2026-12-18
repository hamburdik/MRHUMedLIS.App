namespace MRHUMedLIS.App.Services;

/// <summary>
/// Keeps one laboratory session per workstation. A second launch asks the running instance to bring its window
/// forward and exits, instead of opening another window over a signed-in account or leaving a hidden tray process.
/// The lease is a mutex handle, so a crashed process releases it and the next launch becomes the first again.
/// </summary>
public static class SingleInstance
{
    // Local\ rather than Global\: two operators signed in at the console each keep their own instance.
    private const string LeaseName = @"Local\MRHUMedLIS.App.Instance";
    private const string ShowEventName = @"Local\MRHUMedLIS.App.Show";

    private static Mutex? _lease;
    private static EventWaitHandle? _show;
    private static RegisteredWaitHandle? _watch;

    /// <summary>True for the process that claims the name first; every later launch returns false.</summary>
    public static bool TryClaim()
    {
        _lease = new Mutex(initiallyOwned: false, LeaseName, out var claimed);
        if (claimed) _show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName, out _);
        return claimed;
    }

    /// <summary>Asks the running instance to show itself, and does nothing when no instance holds the lease.</summary>
    public static void SignalRunningInstance()
    {
        // Linked into the platform-neutral test harness, where the named kernel objects do not exist.
        if (!OperatingSystem.IsWindows()) return;
        if (!EventWaitHandle.TryOpenExisting(ShowEventName, out var show)) return;
        using (show) show.Set();
    }

    /// <summary>Runs <paramref name="onShow"/> on a pool thread each time another launch asks for the window.</summary>
    public static void WatchForShowRequests(Action onShow)
    {
        if (_show is not { } show) return;
        _watch = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => onShow(), state: null,
            Timeout.InfiniteTimeSpan, executeOnlyOnce: false);
    }
}
