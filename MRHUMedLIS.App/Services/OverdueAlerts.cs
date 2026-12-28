using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

public sealed record OverdueAlert(int EntryId, string Title, string Body);

// The alert decision is kept free of Win32 and database calls so the desktop harness can assert on it directly.
public static class OverdueAlerts
{
    public const string OverdueRemark = "OVERDUE";
    public const int MaxAlertsPerCycle = 8;
    public const int MaxTrackedEntries = 500;
    private const int MaxTitleLength = 63;
    // Shell_NotifyIcon truncates the hover tip at 127 characters, so the patient name gives way first.
    private const int MaxTipLength = 127;
    private const int MaxListedNameLength = 28;

    public static string PatientDisplayName(LabEntryRecord entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.PatientName)) return entry.PatientName.Trim();
        var given = string.Join(' ', new[] { entry.FirstName, entry.MiddleName }.Where(part => !string.IsNullOrWhiteSpace(part)));
        return string.Join(", ", new[] { entry.LastName, given }.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    public static string Title(LabEntryRecord entry)
    {
        var name = PatientDisplayName(entry);
        var label = $"Patient Name: {name}";
        return label.Length <= MaxTitleLength ? label : label[..MaxTitleLength];
    }

    // Hours keep counting past 24 so a request left for days still reads as a running clock.
    public static string ElapsedClock(LabEntryRecord entry, DateTime now)
    {
        var elapsed = entry.ElapsedAt(now);
        return $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    public static string ElapsedClock(LabEntryRecord entry) => ElapsedClock(entry, DateTime.Now);

    public static string Body(LabEntryRecord entry) =>
        $"Elapsed: {ElapsedClock(entry)}\r\nRemarks: {OverdueRemark}";

    // The hover tip repeats the balloon so the state can be read without opening the window.
    public static string TooltipLine(LabEntryRecord entry, DateTime now)
    {
        var tail = $" • Elapsed: {ElapsedClock(entry, now)} • Remarks: {OverdueRemark}";
        var prefix = "Patient Name: ";
        var room = Math.Max(8, MaxTipLength - prefix.Length - tail.Length);
        var name = PatientDisplayName(entry);
        return $"{prefix}{(name.Length <= room ? name : name[..room])}{tail}";
    }

    // The shell tip still caps at 127 characters for the whole list, so with several overdue requests each one
    // gets a short name-and-clock phrase, one remarks phrase covers them all, and "(+N more)" counts the rest.
    // The notification-area tip wraps the text itself, so the phrases are separated rather than line-broken.
    public static string Tooltip(IReadOnlyList<LabEntryRecord> entries, DateTime now)
    {
        if (entries.Count == 0) return string.Empty;
        if (entries.Count == 1) return TooltipLine(entries[0], now);
        var best = string.Empty;
        for (var take = 1; take <= entries.Count; take++)
        {
            var listed = string.Join(" • ", entries.Take(take).Select(entry => $"{ListedName(entry)} • {ElapsedClock(entry, now)}"));
            var more = take < entries.Count ? $" (+{entries.Count - take} more)" : "";
            var candidate = $"{listed}{more} • Remarks: {OverdueRemark}";
            if (candidate.Length > MaxTipLength) break;
            best = candidate;
        }
        return best.Length > 0 ? best : TooltipLine(entries[0], now);
    }

    private static string ListedName(LabEntryRecord entry)
    {
        var name = PatientDisplayName(entry);
        return name.Length <= MaxListedNameLength ? name : name[..MaxListedNameLength];
    }

    public static OverdueAlert ToAlert(LabEntryRecord entry) => new(entry.EntryId, Title(entry), Body(entry));

    public static bool IsOverdue(LabEntryRecord entry, DateTime now)
    {
        entry.RefreshMonitoring(now);
        return entry.IsOverdue;
    }

    // An entry alerts once, so the caller keeps the ids it has already alerted and only unseen ones come back.
    public static List<LabEntryRecord> NotYetAlerted(IEnumerable<LabEntryRecord> overdue, IEnumerable<int> alreadyAlerted)
    {
        var seen = new HashSet<int>(alreadyAlerted);
        return overdue.Where(entry => !seen.Contains(entry.EntryId)).OrderBy(entry => entry.EntryId).ToList();
    }

    // Tracking only what is overdue right now lets released and deleted requests fall out of the ledger by themselves.
    public static List<int> TrackedIds(IEnumerable<LabEntryRecord> overdue) =>
        overdue.Select(entry => entry.EntryId).OrderBy(id => id).Take(MaxTrackedEntries).ToList();

    // A cycle raises banners for at most MaxAlertsPerCycle requests, so only those may be written off as seen.
    // Recording every overdue id would quiet the ones past the cap for good without ever alerting about them,
    // and a request that fell out of the overdue set is dropped so it can alert again if it returns.
    public static List<int> LedgerIds(IEnumerable<int> tracked, IEnumerable<int> alerted, IEnumerable<int> notified)
    {
        var already = new HashSet<int>(alerted);
        var told = new HashSet<int>(notified);
        return tracked.Where(id => already.Contains(id) || told.Contains(id)).OrderBy(id => id).Take(MaxTrackedEntries).ToList();
    }

    public static string Serialize(IEnumerable<int> entryIds) => string.Join(',', entryIds);

    public static List<int> Parse(string? value) => string.IsNullOrWhiteSpace(value)
        ? []
        : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => int.TryParse(part, out var id) ? id : 0)
            .Where(id => id > 0)
            .Distinct()
            .OrderBy(id => id)
            .Take(MaxTrackedEntries)
            .ToList();
}
