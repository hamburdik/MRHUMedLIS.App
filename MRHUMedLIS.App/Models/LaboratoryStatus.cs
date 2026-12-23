namespace MRHUMedLIS.App.Models;

public enum LaboratoryEntryGrouping
{
    MedicalTechnologist,
    LaboratoryRequest,
    Received,
    Released,
    DonePrint,
    PatientName,
    ReleasedLaboratoryType,
    // Two readings the dashboard cards need that no chart groups on its own: every record this account may list, and the
    // records a card or a row names one by one, which is how an overdue count opens exactly the requests it counted.
    All,
    EntryId
}

/// <summary>
/// Selects the records a Laboratory Entries view lists. <paramref name="Values"/> narrows to several keys at once,
/// which is how a chart mark standing for a whole day or a folded tail still opens only its own records. An empty
/// list means the mark counted nothing, so it opens nothing rather than falling back to every record.
/// </summary>
public sealed record LaboratoryEntryFilter(LaboratoryEntryGrouping Grouping, string Value, IReadOnlyList<string>? Values = null);

/// <summary>Where a dashboard click navigates, and what the entries list says the records were filtered by.</summary>
public sealed record DashboardDrillDown(LaboratoryEntryFilter Filter, string Label);

public sealed record ActivityUserFilter(int? UserId);

public sealed record LaboratoryStatusSlice(string Key, string Label, long Count)
{
    // Specimen types behind a laboratory-type slice, listed under that slice in the chart legend.
    public IReadOnlyList<LaboratoryStatusSlice> Specimens { get; init; } = [];

    // The grouped keys a rolled-up slice stands for: one calendar day, or the tail folded into "Other".
    public IReadOnlyList<string> Keys { get; init; } = [];
}

/// <summary>The wording every drill-down caption leads with, shared by the dashboard cards and their charts.</summary>
public static class LaboratoryEntryGroupingTexts
{
    public static string Label(this LaboratoryEntryGrouping grouping) => grouping switch
    {
        LaboratoryEntryGrouping.MedicalTechnologist => "Medical Technologist Name",
        LaboratoryEntryGrouping.LaboratoryRequest => "Laboratory Request",
        LaboratoryEntryGrouping.Received => "Received Date and Time",
        LaboratoryEntryGrouping.Released => "Released Date and Time",
        LaboratoryEntryGrouping.DonePrint => "Done Print — PDF generated",
        LaboratoryEntryGrouping.PatientName => "Patient Name",
        LaboratoryEntryGrouping.ReleasedLaboratoryType => "Laboratory Type (released)",
        LaboratoryEntryGrouping.All => "All saved laboratory requests",
        LaboratoryEntryGrouping.EntryId => "Laboratory Entry",
        _ => throw new ArgumentOutOfRangeException(nameof(grouping))
    };
}
