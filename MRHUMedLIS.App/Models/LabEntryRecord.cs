using System.ComponentModel;
using System.Text.Json.Serialization;

namespace MRHUMedLIS.App.Models;

public sealed class LabEntryRecord : INotifyPropertyChanged
{
    // A request is expected out of the laboratory within an hour of being received; the entries list
    // monitors every saved request against this target.
    public static readonly TimeSpan MonitoringTarget = TimeSpan.FromHours(1);

    private DateTime _monitoredAt = DateTime.Now;

    public int EntryId { get; set; }
    public string PatientId { get; set; } = string.Empty;
    public string PatientName { get; set; } = string.Empty;
    public string FirstName { get; set; } = string.Empty;
    public string MiddleName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Suffix { get; set; } = string.Empty;
    public string LaboratoryCode { get; set; } = string.Empty;
    public string PatientAddress { get; set; } = string.Empty;
    public string Sex { get; set; } = string.Empty;
    public string PregnancyStatus { get; set; } = string.Empty;
    public string CivilStatus { get; set; } = string.Empty;
    public string PhysicianId { get; set; } = string.Empty;
    public string Specimen { get; set; } = string.Empty;
    public DateTime DateOfBirth { get; set; }
    public DateTime DateTimeReceived { get; set; }
    public DateTime? DateTimeReleased { get; set; }
    public int CreatedByUserId { get; set; }
    public string EnteredByName { get; set; } = string.Empty;
    public string EnteredByPrcLicenseNumber { get; set; } = string.Empty;
    public string EnteredByRoleName { get; set; } = string.Empty;
    public bool IsCreatorDeleted { get; set; }
    public List<LabTestRow> Results { get; set; } = new();
    public List<LabSignatory> Signatories { get; set; } = new();
    public string ResultsRevision { get; set; } = string.Empty;

    public string ReceivedText => Services.TimestampFormat.Local(DateTimeReceived);
    public string ReleasedText => DateTimeReleased is { } released
        ? Services.TimestampFormat.Local(released) : "Not Yet Released";

    public string LaboratoryName => LaboratoryCategory.All.FirstOrDefault(category => category.Code == LaboratoryCode)?.Name
        ?? "Legacy Laboratory Request";

    // Display-only monitoring reads tick with the wall clock, and the saved-entry revision digest serializes
    // this record: left in the digest they would change on every later read and make a legitimate release or
    // result save fail the concurrent-edit check a minute after the entry was loaded.
    [JsonIgnore]
    public string ElapsedText => $"{(int)MonitoringElapsed.TotalHours}:{MonitoringElapsed.Minutes:00}";

    [JsonIgnore]
    public string MonitoringStatus => DateTimeReleased is { } released
        ? Turnaround(released) <= MonitoringTarget ? "ON TIME" : "RELEASED"
        : MonitoringElapsed <= MonitoringTarget ? "PENDING" : "OVERDUE";

    [JsonIgnore]
    public bool IsOverdue => MonitoringStatus == "OVERDUE";

    public event PropertyChangedEventHandler? PropertyChanged;

    // The entries list ticks this each minute so a pending request turns overdue without a manual refresh,
    // while a released request keeps its fixed turnaround.
    public void RefreshMonitoring(DateTime? now = null)
    {
        _monitoredAt = now ?? DateTime.Now;
        foreach (var name in new[] { nameof(ElapsedText), nameof(MonitoringStatus), nameof(IsOverdue) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private TimeSpan MonitoringElapsed => DateTimeReleased is { } released ? Turnaround(released) : Turnaround(_monitoredAt);

    /// <remarks>A method rather than a property: the saved-entry revision digest serializes this record, and a
    /// wall-clock reading would change it on every load and break the concurrent-edit guard.</remarks>
    public TimeSpan ElapsedAt(DateTime now) => Turnaround(now);

    private TimeSpan Turnaround(DateTime until)
    {
        var elapsed = Local(until) - Local(DateTimeReceived);
        return elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
    }

    private static DateTime Local(DateTime value) => value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value;
}
