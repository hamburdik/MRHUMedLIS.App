using MSHCMedLIS.App.Services;

internal static class IdleMonitorTests
{
    public static Task ExpiryWaitsForBusyWorkAsync()
    {
        var window = new Microsoft.UI.Xaml.Window();
        var busy = true;
        var expired = 0;
        var signedOut = 0;
        var monitor = new IdleSignOutMonitor(window, TimeSpan.Zero, () => expired++, () => !busy, () =>
        {
            signedOut++;
            return Task.CompletedTask;
        });
        monitor.Start();
        window.DispatcherQueue.Timer.RaiseTick();
        Require(expired == 1 && signedOut == 0, "Busy sessions must expire immediately without interrupting pending writes.");
        window.DispatcherQueue.Timer.RaiseTick();
        Require(expired == 1 && signedOut == 0, "Expiration must stay latched while work finishes.");
        busy = false;
        window.DispatcherQueue.Timer.RaiseTick();
        Require(expired == 1 && signedOut == 1, "The latched session must sign out after work finishes.");
        monitor.Stop();
        Require(!window.DispatcherQueue.Timer.IsRunning, "Closing the session must stop its timer.");
        return Task.CompletedTask;
    }

    public static Task FailedSignOutRetriesAsync()
    {
        var window = new Microsoft.UI.Xaml.Window();
        var expired = 0;
        var attempts = 0;
        var monitor = new IdleSignOutMonitor(window, TimeSpan.Zero, () => expired++, () => true, () =>
        {
            attempts++;
            if (attempts == 1) throw new IOException("Synthetic draft write failure");
            return Task.CompletedTask;
        });
        monitor.Start();
        window.DispatcherQueue.Timer.RaiseTick();
        Require(attempts == 1 && window.DispatcherQueue.Timer.IsRunning, "A failed save must not disable future logout attempts.");
        window.DispatcherQueue.Timer.RaiseTick();
        Require(attempts == 2 && expired == 1, "Failed logout must retry without reopening or expiring the session again.");
        monitor.Stop();
        return Task.CompletedTask;
    }

    public static async Task SignOutDoesNotOverlapAsync()
    {
        var window = new Microsoft.UI.Xaml.Window();
        var pendingSave = new TaskCompletionSource();
        var attempts = 0;
        var monitor = new IdleSignOutMonitor(window, TimeSpan.Zero, () => { }, () => true, async () =>
        {
            attempts++;
            await pendingSave.Task;
        });
        monitor.Start();
        window.DispatcherQueue.Timer.RaiseTick();
        window.DispatcherQueue.Timer.RaiseTick();
        Require(attempts == 1, "Repeated ticks must not start concurrent saves or duplicate login windows.");
        monitor.Stop();
        pendingSave.SetResult();
        await pendingSave.Task;
    }

    public static Task ProductionTimingAsync()
    {
        Require(IdleSignOutMonitor.DefaultTimeout == TimeSpan.FromMinutes(10), "Production timeout must be ten minutes.");
        var window = new Microsoft.UI.Xaml.Window();
        var expired = false;
        var monitor = new IdleSignOutMonitor(window, IdleSignOutMonitor.DefaultTimeout, () => expired = true, () => true, () => Task.CompletedTask);
        Require(window.DispatcherQueue.Timer.Interval == TimeSpan.FromSeconds(15), "Idle checks must run every fifteen seconds.");
        monitor.Start();
        window.DispatcherQueue.Timer.RaiseTick();
        Require(!expired, "A new sign-in must not inherit idle time from before the session began.");
        monitor.Stop();
        return Task.CompletedTask;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

// Only the dispatcher's tick delivery is substituted; the linked production monitor and native input clock run unchanged.
namespace Microsoft.UI.Dispatching
{
    public sealed class DispatcherQueueTimer
    {
        public TimeSpan Interval { get; set; }
        public bool IsRunning { get; private set; }
        public event EventHandler? Tick;
        public void Start() => IsRunning = true;
        public void Stop() => IsRunning = false;
        public void RaiseTick()
        {
            if (IsRunning) Tick?.Invoke(this, EventArgs.Empty);
        }
    }

    public sealed class DispatcherQueue
    {
        public DispatcherQueueTimer Timer { get; } = new();
        public DispatcherQueueTimer CreateTimer() => Timer;
    }
}

namespace Microsoft.UI.Xaml
{
    public sealed class Window
    {
        public Microsoft.UI.Dispatching.DispatcherQueue DispatcherQueue { get; } = new();
    }
}
