namespace MSHCMedLIS.App.Models;

public sealed class LabEntryRecord
{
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
}
