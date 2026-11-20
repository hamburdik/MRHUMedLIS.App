namespace MSHCMedLIS.App.Models;

public enum LaboratoryEntryGrouping
{
    MedicalTechnologist,
    LaboratoryRequest,
    Received,
    Released,
    DonePrint,
    PatientName,
    ReleasedLaboratoryType
}

public sealed record LaboratoryEntryFilter(LaboratoryEntryGrouping Grouping, string Value);

public sealed record ActivityUserFilter(int? UserId);

public sealed record LaboratoryStatusSlice(string Key, string Label, long Count)
{
    // Specimen types behind a laboratory-type slice, listed under that slice in the chart legend.
    public IReadOnlyList<LaboratoryStatusSlice> Specimens { get; init; } = [];
}
