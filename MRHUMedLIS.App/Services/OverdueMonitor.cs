using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

/// <summary>
/// Watches unreleased laboratory requests on a background timer and raises one alert per request as it
/// passes the turnaround target. The alert set is stored per machine so a restart does not repeat
/// notifications the operator has already seen.
/// </summary>
public static class OverdueMonitor
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(1);

    private static readonly object Gate = new();
    private static readonly HashSet<object> Owners = [];
    private static Timer? _timer;
    private static int _actorId;
    private static int _cycleRunning;

    public static event Action<IReadOnlyList<OverdueAlert>>? AlertsReady;
    public static event Action<int>? OverdueCountChanged;
    public static event Action<IReadOnlyList<LabEntryRecord>>? OverdueEntriesChanged;
    public static event Action<string>? CycleFailed;

    public static bool IsRunning { get { lock (Gate) return _timer is not null; } }

    // The last failure is shown in the tray tooltip instead of thrown: a timer callback that escapes here
    // would take the whole process down.
    public static string? LastError { get; private set; }

    // Switching between the entry and administration windows builds the replacement before the old window
    // closes, so each owner keeps the loop alive for its own lifetime rather than the last caller winning.
    public static void Start(object owner, int actorId, TimeSpan? interval = null)
    {
        if (actorId <= 0) throw new ArgumentException("A signed-in account is required.", nameof(actorId));
        lock (Gate)
        {
            Owners.Add(owner);
            if (_timer is not null && _actorId == actorId) return;
            _timer?.Dispose();
            _actorId = actorId;
            // The tray must show the overdue state as soon as the operator signs in, so the first cycle does not wait.
            _timer = new Timer(_ => _ = RunCycleAsync(), null, TimeSpan.Zero, interval ?? DefaultInterval);
        }
    }

    public static void Stop(object owner)
    {
        lock (Gate)
        {
            if (!Owners.Remove(owner) || Owners.Count > 0) return;
            _timer?.Dispose();
            _timer = null;
        }
    }

    public static async Task RunCycleAsync()
    {
        if (Interlocked.CompareExchange(ref _cycleRunning, 1, 0) != 0) return;
        int actorId;
        lock (Gate)
        {
            if (_timer is null)
            {
                // A stop that lands here must not latch the guard, or the next start would never run a cycle.
                Interlocked.Exchange(ref _cycleRunning, 0);
                return;
            }
            actorId = _actorId;
        }
        try
        {
            var now = DateTime.Now;
            var alerted = await AdministratorSettingsService.GetOverdueAlertedEntriesAsync(actorId);
            var unreleased = await LabAdminService.GetUnreleasedEntriesAsync(actorId);
            var overdue = unreleased.Where(entry => OverdueAlerts.IsOverdue(entry, now)).ToList();
            var fresh = OverdueAlerts.NotYetAlerted(overdue, alerted);
            var tracked = OverdueAlerts.TrackedIds(overdue);
            var firing = fresh.Take(OverdueAlerts.MaxAlertsPerCycle).ToList();
            var ledger = OverdueAlerts.LedgerIds(tracked, alerted, firing.Select(entry => entry.EntryId));
            // Ledger first: a crash while notifying must not produce a duplicate alert later. Only the requests this
            // cycle actually banners are written off, so the ones past the cap keep their turn in the next minute.
            if (!ledger.SequenceEqual(alerted)) await AdministratorSettingsService.SaveOverdueAlertedEntriesAsync(actorId, ledger);
            OverdueCountChanged?.Invoke(overdue.Count);
            // Oldest first: the tray hover shows the request that has waited longest, and its clock is ticked
            // between cycles so the elapsed time keeps counting.
            OverdueEntriesChanged?.Invoke(overdue.OrderBy(entry => entry.DateTimeReceived).ToList());
            if (firing.Count > 0)
                AlertsReady?.Invoke(firing.Select(OverdueAlerts.ToAlert).ToList());
            LastError = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LastError = ex.Message;
            CycleFailed?.Invoke(ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _cycleRunning, 0);
        }
    }
}
