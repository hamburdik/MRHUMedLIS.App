using Microsoft.Data.Sqlite;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

namespace MRHUMedLIS.App;

/// <summary>
/// Process-wide overdue watcher: it owns the tray icon, the toast channel and the background monitor, so
/// alerting survives minimizing, closing a window, signing out and closing the login page. The account that
/// signed in first supplies the reader identity, and the tray menu is the only way to stop the monitor.
/// </summary>
/// <remarks>Build on the UI thread: the tray's hidden window and its callbacks share that message pump.</remarks>
public sealed class OverdueWatch : IDisposable
{
    public static OverdueWatch? Current { get; private set; }

    private readonly DispatcherQueue _queue;
    private readonly OverdueTray? _tray;
    private readonly Action<IReadOnlyList<OverdueAlert>>? _onAlerts;
    private readonly Action<int>? _onCount;
    private readonly Action<IReadOnlyList<LabEntryRecord>>? _onEntries;
    private readonly Action<string>? _onFailure;
    private readonly Action<int>? _onEntry;
    private Window? _presenter;
    private LaboratoryEntriesView? _entries;
    private Func<Task>? _revealEntries;
    private Action? _restored;
    private readonly DispatcherQueueTimer _tipTimer;
    private IReadOnlyList<LabEntryRecord> _tracked = [];
    private int _actorId;
    private int _pendingEntryId;
    private bool _hidden;
    private bool _disposed;

    public static OverdueWatch Start() => Current ??= new OverdueWatch();

    private OverdueWatch()
    {
        _queue = DispatcherQueue.GetForCurrentThread();
        // A tray that fails to register must not make the running session unreachable: this window is the only
        // laboratory session on the workstation, so a second launch still has to find it.
        Current = this;
        _tipTimer = _queue.CreateTimer();
        _tipTimer.Interval = TimeSpan.FromSeconds(1);
        _tipTimer.Tick += (_, _) => RefreshTip();
        OverdueTray? tray = null;
        try { tray = new OverdueTray(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError("Overdue tray unavailable: {0}", ex); }
        _tray = tray;
        if (tray is null) return;
        // The monitor runs on a thread-pool timer while the tray window belongs to this UI thread, so every
        // callback is posted to the dispatcher before it touches the tray or a window.
        try { OverdueToasts.EnsureRegistered(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError("Overdue toasts unavailable: {0}", ex); }
        tray.OpenRequested += Show;
        tray.ExitRequested += ExitAsync;
        _onEntry = entryId => _queue.TryEnqueue(() => _ = OpenEntryAsync(entryId));
        OverdueToasts.EntryRequested += _onEntry;
        _onAlerts = alerts => _queue.TryEnqueue(() =>
        {
            try { OverdueToasts.Show(alerts); }
            catch (Exception ex) { tray.SetStatus(ex.Message); }
        });
        _onCount = count => _queue.TryEnqueue(() =>
        {
            tray.SetOverdueCount(count);
            if (!_hidden) tray.SetStatus(null);
        });
        _onFailure = error => _queue.TryEnqueue(() => tray.SetStatus(error));
        _onEntries = entries => _queue.TryEnqueue(() =>
        {
            _tracked = entries;
            if (entries.Count == 0) { _tipTimer.Stop(); tray.SetTip(null); return; }
            RefreshTip();
            _tipTimer.Start();
        });
        OverdueMonitor.AlertsReady += _onAlerts;
        OverdueMonitor.OverdueCountChanged += _onCount;
        OverdueMonitor.OverdueEntriesChanged += _onEntries;
        OverdueMonitor.CycleFailed += _onFailure;
    }

    // The monitor only reports once a minute, so the hover line is reticked here to keep the clock moving.
    private void RefreshTip()
    {
        if (_tray is null || _disposed || _tracked.Count == 0) return;
        _tray.SetTip(OverdueAlerts.Tooltip(_tracked, DateTime.Now));
    }

    public bool IsActive => _tray is not null && !_disposed;

    /// <summary>Begins, or keeps, background monitoring under the identity of a signed-in account.</summary>
    public void Monitor(int actorId)
    {
        if (_tray is null || _disposed || actorId <= 0 || _actorId == actorId) return;
        _actorId = actorId;
        OverdueMonitor.Start(this, actorId);
    }

    /// <summary>
    /// Re-labels the icon that is already standing after the vendor renamed it. The card that stores the wording has
    /// no hand in the tray, so the rename is announced here where the icon lives, and on the thread that owns its
    /// hidden window. A watch with no tray leaves the wording for the windows that open next.
    /// </summary>
    public static void AnnounceIdentityChange()
    {
        var watch = Current;
        if (watch is null || watch._disposed) return;
        watch._queue.TryEnqueue(() => watch._tray?.Rename(OverdueTray.CurrentIdentity()));
    }

    /// <summary>Names the window that overdue alerts and tray clicks should bring forward.</summary>
    public void Present(Window window, LaboratoryEntriesView entries, Func<Task>? revealEntries = null, Action? restored = null)
    {
        _presenter = window;
        _entries = entries;
        _revealEntries = revealEntries ?? (() => Task.CompletedTask);
        _restored = restored;
        _hidden = false;
        if (_pendingEntryId <= 0) return;
        var pending = _pendingEntryId;
        _pendingEntryId = 0;
        _ = OpenEntryAsync(pending);
    }

    /// <summary>Forgets a window that is gone for real, leaving the monitor and the tray running.</summary>
    public void Retire(Window window)
    {
        if (!ReferenceEquals(_presenter, window)) return;
        _presenter = null;
        _entries = null;
        _revealEntries = null;
        _restored = null;
        // The signed-in identity belonged to this window, so an exit from the login page that follows has no
        // sign-out left to record. A window switch re-presents before the old window closes and keeps the actor.
        _actorId = 0;
    }

    /// <summary>True when a window close became a hide, meaning the process and its monitoring stay alive.</summary>
    public bool HideToTray(Window window)
    {
        if (_tray is null || _disposed) return false;
        _hidden = true;
        window.AppWindow.Hide();
        return true;
    }

    /// <summary>
    /// Brings the running window forward when another launch is detected. Safe from any thread. The launch that handed
    /// the request over waits on this answer, so it is sent by the UI thread that shows the window rather than by the
    /// thread that noticed the request: a session whose UI thread is stuck must not report itself awake.
    /// </summary>
    public void PresentFromNewLaunch() => _queue.TryEnqueue(() =>
    {
        Show();
        SingleInstance.Acknowledge();
    });

    private void Show()
    {
        if (_disposed) return;
        _hidden = false;
        if (_presenter is { } window)
        {
            // A minimized window stays minimized through Show, so a tray click would report itself done and leave
            // the session out of sight.
            if (window.AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized)
                presenter.Restore();
            window.AppWindow.Show();
            window.Activate();
        }
        else MainWindow.ShowLogin();
        _tray?.SetStatus(null);
        _restored?.Invoke();
    }

    // After sign-out no list exists to select, so the request is remembered and opened by the next sign-in.
    private async Task OpenEntryAsync(int entryId)
    {
        if (_disposed) return;
        if (_presenter is null || _entries is null)
        {
            _pendingEntryId = entryId;
            Show();
            _tray?.SetStatus($"Sign in to open request {entryId}.");
            return;
        }
        Show();
        try
        {
            await _revealEntries!();
            if (!await _entries.OpenEntryAsync(entryId)) _tray?.SetStatus($"Request {entryId} is no longer listed.");
        }
        catch (Exception ex) { _tray?.SetStatus(ex.Message); }
    }

    private async void ExitAsync()
    {
        OverdueMonitor.Stop(this);
        _tray?.SetStatus("signing out…");
        var actorId = _actorId;
        try
        {
            if (actorId <= 0) throw new InvalidOperationException("No signed-in account to record.");
            using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
            await AuditService.RecordAsync(connection, null, actorId, "Logout",
                details: "Exited from the notification-area icon.");
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError("Tray sign-out audit failed: {0}", ex); }
        // The tray can exit while an entry is still being typed, and only sign-out saved that draft until now.
        if (_presenter is LabEntryWindow entryWindow) await entryWindow.SaveDraftForExitAsync();
        // Exit is async void, so a teardown throw here would fail-fast the process instead of closing it.
        try { Dispose(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError("Overdue watch teardown failed: {0}", ex); }
        // Every window can be hidden at this point, and a close handler that returns the operator to the
        // login page would keep the app alive under an orderly shutdown.
        // This is the orderly exit, so it is where the write-ahead log is folded back into the database file: the
        // folder a technician copies to another desktop afterwards has to carry the work of this session.
        SqliteDatabase.Checkpoint();
        Environment.Exit(0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        OverdueMonitor.Stop(this);
        _tipTimer.Stop();
        OverdueMonitor.AlertsReady -= _onAlerts;
        OverdueMonitor.OverdueCountChanged -= _onCount;
        OverdueMonitor.OverdueEntriesChanged -= _onEntries;
        OverdueMonitor.CycleFailed -= _onFailure;
        if (_onEntry is not null) OverdueToasts.EntryRequested -= _onEntry;
        OverdueToasts.Unregister();
        _tray?.Dispose();
        if (ReferenceEquals(Current, this)) Current = null;
    }
}
