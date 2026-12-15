using MSHCMedLIS.App.Models;

namespace MSHCMedLIS.App.Services;

public sealed record OverdueAlert(int EntryId, string Title, string Body);

// The alert decision is kept free of Win32 and database calls so the desktop harness can assert on it directly.
public static class OverdueAlerts
{
    public const string OverdueRemark = "OVERDUE – if Exceeded 1 hour without release";
    public const int MaxAlertsPerCycle = 8;
    public const int MaxTrackedEntries = 500;
    private const int MaxTitleLength = 63;

    public static string PatientDisplayName(LabEntryRecord entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.PatientName)) return entry.PatientName.Trim();
        var given = string.Join(' ', new[] { entry.FirstName, entry.MiddleName }.Where(part => !string.IsNullOrWhiteSpace(part)));
        return string.Join(", ", new[] { entry.LastName, given }.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    public static string Title(LabEntryRecord entry)
    {
        var name = PatientDisplayName(entry);
        return name.Length <= MaxTitleLength ? name : name[..MaxTitleLength];
    }

    public static string Body(LabEntryRecord entry) =>
        $"Patient ID: {entry.PatientId} • Elapsed: {entry.ElapsedText}\r\nRemarks: {OverdueRemark}";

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
