using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace MRHUMedLIS.App.Services;

public sealed class IdleSignOutMonitor
{
    public static TimeSpan DefaultTimeout { get; } = TimeSpan.FromMinutes(10);
    public static string IdleLogoutDetail =>
        $"Signed out after {(int)DefaultTimeout.TotalMinutes} minutes without keyboard or mouse activity.";

    private readonly DispatcherQueueTimer _timer;
    private readonly TimeSpan _timeout;
    private readonly Func<bool> _canSignOut;
    private readonly Func<Task> _signOut;
    private readonly Action _expire;
    private ulong _startedAt;
    private bool _expired;
    private bool _signingOut;

    public IdleSignOutMonitor(Window window, TimeSpan timeout, Action expire, Func<bool> canSignOut, Func<Task> signOut)
    {
        _timeout = timeout;
        _expire = expire;
        _canSignOut = canSignOut;
        _signOut = signOut;
        _timer = window.DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(15);
        _timer.Tick += async (_, _) => await CheckAsync();
    }

    public void Start()
    {
        _startedAt = GetTickCount64();
        _timer.Start();
    }

    public void Stop() => _timer.Stop();

    private async Task CheckAsync()
    {
        if (_signingOut) return;
        try
        {
            if (!_expired)
            {
                if (GetTickCount64() - _startedAt < _timeout.TotalMilliseconds || IdleDuration() < _timeout) return;
                _expired = true;
                _expire();
            }
            if (!_canSignOut()) return;
            _signingOut = true;
            await _signOut();
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError("Idle sign-out failed: {0}", ex.GetType().Name); }
        finally { _signingOut = false; }
    }

    private static TimeSpan IdleDuration()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        // LASTINPUTINFO uses a wrapping 32-bit tick count even on 64-bit Windows.
        return TimeSpan.FromMilliseconds(unchecked((uint)GetTickCount64() - info.dwTime));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();
}
