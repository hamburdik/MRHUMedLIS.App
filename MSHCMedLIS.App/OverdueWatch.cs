using Microsoft.Data.Sqlite;
using Microsoft.UI.Xaml;
using MSHCMedLIS.App.Services;

namespace MSHCMedLIS.App;

/// <summary>
/// Connects the overdue monitor to the tray icon and to the signed-in window. Alerts arrive as balloons
/// beside the clock, closing the window hides it so monitoring continues in the background, and the tray
/// menu ends the session and stops the process. One watch exists per signed-in window.
/// </summary>
/// <remarks>Build on the UI thread: the tray's hidden window and its callbacks share that message pump.</remarks>
public sealed class OverdueWatch : IDisposable
{
    private readonly Window _window;
    private readonly LaboratoryEntriesView _entries;
    private readonly Func<Task> _revealEntries;
    private readonly OverdueTray? _tray;
    private readonly int _actorId;
    private readonly Action<IReadOnlyList<OverdueAlert>>? _onAlerts;
    private readonly Action<int>? _onCount;
    private readonly Action<string>? _onFailure;
    private bool _hidden;
    private bool _disposed;

    public event Action? Hidden;
    public event Action? Shown;

    public OverdueWatch(Window window, LaboratoryEntriesView entries, int actorId, Func<Task>? revealEntries = null)
    {
        _window = window;
        _entries = entries;
        _actorId = actorId;
        _revealEntries = revealEntries ?? (() => Task.CompletedTask);
        OverdueTray? tray = null;
        try { tray = new OverdueTray(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError("Overdue tray unavailable: {0}", ex); }
        _tray = tray;
        if (tray is null) return;
        IsActive = true;
        tray.OpenRequested += Show;
        tray.ExitRequested += ExitAsync;
        tray.EntryRequested += entryId => _ = OpenEntryAsync(entryId);
        // The monitor runs on a thread-pool timer while the tray window belongs to the UI thread, so every
        // callback is posted to this window's dispatcher before it touches the tray.
        var queue = window.DispatcherQueue;
        _onAlerts = alerts => queue.TryEnqueue(() => tray.Notify(alerts));
        _onCount = count => queue.TryEnqueue(() =>
        {
            tray.SetOverdueCount(count);
            if (!_hidden) tray.SetStatus(null);
        });
        _onFailure = error => queue.TryEnqueue(() => tray.SetStatus(error));
        OverdueMonitor.AlertsReady += _onAlerts;
        OverdueMonitor.OverdueCountChanged += _onCount;
        OverdueMonitor.CycleFailed += _onFailure;
        OverdueMonitor.Start(this, actorId);
    }

    public bool IsActive { get; }

    /// <summary>True when a window close became a hide, meaning the process and its monitoring stay alive.</summary>
    public bool HideToTray()
    {
        if (_tray is null || _disposed) return false;
        _hidden = true;
        _window.AppWindow.Hide();
        _tray.SetStatus("monitoring in the background");
        Hidden?.Invoke();
        return true;
    }

    private void Show()
    {
        if (_disposed) return;
        _hidden = false;
        _window.AppWindow.Show();
        _window.Activate();
        _tray?.SetStatus(null);
        Shown?.Invoke();
    }

    private async Task OpenEntryAsync(int entryId)
    {
        Show();
        if (_tray is null) return;
        try
        {
            await _revealEntries();
            if (!await _entries.OpenEntryAsync(entryId)) _tray.SetStatus($"Request {entryId} is no longer listed.");
        }
        catch (Exception ex) { _tray.SetStatus(ex.Message); }
    }

    private async void ExitAsync()
    {
        OverdueMonitor.Stop(this);
        _tray?.SetStatus("signing out…");
        var actorId = _actorId;
        try
        {
            using var connection = new SqliteConnection(AppConfig.ConnectionString);
            await connection.OpenAsync();
            await AuditService.RecordAsync(connection, null, actorId, "Logout",
                details: "Exited from the notification-area icon.");
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError("Tray sign-out audit failed: {0}", ex); }
        Dispose();
        // Every window can be hidden at this point, and a close handler that returns the operator to the
        // login page would keep the app alive under an orderly shutdown.
        Environment.Exit(0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        OverdueMonitor.Stop(this);
        OverdueMonitor.AlertsReady -= _onAlerts;
        OverdueMonitor.OverdueCountChanged -= _onCount;
        OverdueMonitor.CycleFailed -= _onFailure;
        _tray?.Dispose();
    }
}
