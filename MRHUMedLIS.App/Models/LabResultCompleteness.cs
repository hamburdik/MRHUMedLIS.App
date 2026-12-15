using System.Text;

namespace MRHUMedLIS.App.Models;

public sealed record MissingLaboratoryResults(string Laboratory, IReadOnlyList<string> Tests);

// Single rule for which laboratory results must be entered before an entry is submitted.
public static class LabResultCompleteness
{
    // The leukocyte differential may legitimately be left blank when it was not performed; a
    // partially entered differential is still rejected by HematologyDifferential.Validate. REMARKS is an
    // optional annotation on every panel, so an empty one must not block submission.
    private static readonly string[] NotRequired =
    [
        "Neutrophils", "Segmenters", "Stabs", "Juveniles", "Lymphocytes",
        "Eosinophils", "Monocytes", "Basophils", "PREGNANCY TEST", LaboratoryCategory.RemarksTest
    ];

    public static bool IsRequired(LabTestRow row) =>
        !row.IsResultReadOnly && !NotRequired.Contains(row.Test.Trim(), StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<MissingLaboratoryResults> FindMissing(
        IEnumerable<(string Laboratory, IEnumerable<LabTestRow> Rows)> requests)
    {
        var missing = new List<MissingLaboratoryResults>();
        foreach (var (laboratory, rows) in requests)
        {
            var tests = rows.Where(row => IsRequired(row) && string.IsNullOrWhiteSpace(row.Result))
                .Select(row => row.Test.Trim()).ToList();
            if (tests.Count > 0) missing.Add(new MissingLaboratoryResults(laboratory, tests));
        }
        return missing;
    }

    public static string FormatMessage(IReadOnlyList<MissingLaboratoryResults> missing)
    {
        var text = new StringBuilder();
        foreach (var item in missing)
        {
            text.AppendLine($"- {item.Laboratory}");
            foreach (var test in item.Tests) text.AppendLine($"    - {test}");
            text.AppendLine();
        }
        text.Append("Please complete all missing laboratory results before submitting.");
        return text.ToString();
    }
}
