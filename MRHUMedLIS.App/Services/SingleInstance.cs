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
    private const string AcknowledgeEventName = @"Local\MRHUMedLIS.App.ShowAck";
    private const int WaitMilliseconds = 6_000;
    private const int PollMilliseconds = 250;

    private static Mutex? _lease;
    private static EventWaitHandle? _show;
    private static EventWaitHandle? _acknowledge;
    private static RegisteredWaitHandle? _watch;

    /// <summary>True for the process that claims the name first; every later launch returns false.</summary>
    public static bool TryClaim()
    {
        _lease = new Mutex(initiallyOwned: false, LeaseName, out var claimed);
        if (!claimed) return false;
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName, out _);
        _acknowledge = new EventWaitHandle(false, EventResetMode.AutoReset, AcknowledgeEventName, out _);
        return true;
    }

    /// <summary>
    /// Asks the running instance to show itself, and reports whether its window answered. A launch that leaves quietly
    /// while the session it woke is stuck looks exactly like an application that will not start, so the wait is what
    /// turns that dead end into a message. The answer comes from the UI thread of the running instance, which is the
    /// thread that has to be alive for a window to appear.
    /// </summary>
    public static bool SignalRunningInstance()
    {
        // Linked into the platform-neutral test harness, where the named kernel objects do not exist.
        if (!OperatingSystem.IsWindows()) return true;
        if (!EventWaitHandle.TryOpenExisting(ShowEventName, out var show)) return true;
        using (show)
        {
            // An instance of an older build wakes its window but never answers, so waiting on it would report a
            // failure that did not happen.
            if (!EventWaitHandle.TryOpenExisting(AcknowledgeEventName, out var acknowledge))
            {
                show.Set();
                return true;
            }
            using (acknowledge)
            {
                for (var waited = 0; waited < WaitMilliseconds; waited += PollMilliseconds)
                {
                    show.Set();
                    if (acknowledge.WaitOne(PollMilliseconds)) return true;
                }
            }
        }
        return false;
    }

    /// <summary>Answers a waiting launch once this instance is bringing its window forward.</summary>
    public static void Acknowledge()
    {
        if (_acknowledge is { } acknowledge) acknowledge.Set();
    }

    /// <summary>Runs <paramref name="onShow"/> on a pool thread each time another launch asks for the window.</summary>
    public static void WatchForShowRequests(Action onShow)
    {
        if (_show is not { } show) return;
        _watch = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => onShow(), state: null,
            Timeout.InfiniteTimeSpan, executeOnlyOnce: false);
    }
}
