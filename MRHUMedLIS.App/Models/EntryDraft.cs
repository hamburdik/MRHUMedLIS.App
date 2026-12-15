using System.Collections.ObjectModel;

namespace MRHUMedLIS.App.Models;

public sealed class EntryDraft
{
    public string FirstName { get; set; } = string.Empty;
    public string MiddleName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Suffix { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public string Barangay { get; set; } = string.Empty;
    public string Municipality { get; set; } = string.Empty;
    public DateTimeOffset? DateOfBirth { get; set; }
    public string Sex { get; set; } = string.Empty;
    public string PregnancyStatus { get; set; } = string.Empty;
    public string CivilStatus { get; set; } = string.Empty;
    public string PhysicianId { get; set; } = string.Empty;
    public DateTimeOffset? ReceivedDate { get; set; }
    public TimeSpan ReceivedTime { get; set; }
    public bool ReceivedDateTimeModified { get; set; }
    public string? SelectedCode { get; set; }
    public bool ResultsVisible { get; set; }
    public List<EntryDraftLab> Labs { get; set; } = [];
}

public sealed class EntryDraftLab
{
    public string Code { get; set; } = string.Empty;
    public bool IsSelected { get; set; }
    public Guid? SubmissionId { get; set; }
    public string? Specimen { get; set; }
    public List<EntryDraftRow> Rows { get; set; } = [];

    public ObservableCollection<LabTestRow> RestoreRows(string sex)
    {
        var category = LaboratoryCategory.EntryOptions.Single(category => category.Code == Code);
        var templates = category.CreateRows();
        var restored = new ObservableCollection<LabTestRow>();
        foreach (var saved in Rows)
        {
            // Persisted drafts retain the spelling used by the original serology template.
            var templateTest = Code == "LABIMSER" && saved.Test == "Rapid Syphilisis Test" ? "Rapid Syphilis Test" : saved.Test;
            var row = saved.IsSkinSlitSmearSite && Code == "LABASSS"
                ? LaboratoryCategory.CreateAdditionalSkinSlitSmearRow()
                : saved.IsTestEditable && Code == "LABSTOE"
                    ? LaboratoryCategory.CreateAdditionalFecalSmearRow()
                    : templates.Single(row => row.Test == templateTest && row.Section == saved.Section);
            row.ApplySex(sex);
            row.Test = saved.Test;
            row.Section = saved.Section;
            row.Result = saved.Result;
            row.Unit = saved.Unit;
            row.ReferenceRange = saved.ReferenceRange;
            row.LowerLimit = saved.LowerLimit;
            row.UpperLimit = saved.UpperLimit;
            row.Description = saved.Description;
            row.AfbField = saved.AfbField;
            restored.Add(row);
        }
        if (HematologyDifferential.AppliesTo(Code)) HematologyDifferential.Track(restored);
        return restored;
    }
}

public sealed class EntryDraftRow
{
    public string Section { get; set; } = string.Empty;
    public string Test { get; set; } = string.Empty;
    public string Result { get; set; } = string.Empty;
    public string Unit { get; set; } = string.Empty;
    public string ReferenceRange { get; set; } = string.Empty;
    public string LowerLimit { get; set; } = string.Empty;
    public string UpperLimit { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string AfbField { get; set; } = string.Empty;
    public bool IsTestEditable { get; set; }
    public bool IsSkinSlitSmearSite { get; set; }

    public static EntryDraftRow Capture(LabTestRow row) => new()
    {
        Section = row.Section, Test = row.Test, Result = row.Result, Unit = row.Unit,
        ReferenceRange = row.ReferenceRange, LowerLimit = row.LowerLimit, UpperLimit = row.UpperLimit,
        Description = row.Description, AfbField = row.AfbField,
        IsTestEditable = row.IsTestEditable, IsSkinSlitSmearSite = row.IsSkinSlitSmearSite
    };
}
