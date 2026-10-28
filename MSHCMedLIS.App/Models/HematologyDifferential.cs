using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;

namespace MSHCMedLIS.App.Models;

public static class HematologyDifferential
{
    public const string LaboratoryCode = "LABHEMA";
    public static bool AppliesTo(string code) => code is LaboratoryCode or "LABHGB";
    private static readonly string[] Tests = ["SEGMENTERS", "LYMPHOCYTES", "MONOCYTES"];
    private const string TotalRowTest = "LYMPHOCYTES";

    // A differential with no result entered in any of the three rows was not performed and is not validated.
    public static string? Validate(IEnumerable<LabTestRow> rows)
    {
        var list = rows.ToList();
        var found = Tests.Select(test => Find(list, test)).ToArray();
        if (found.All(row => row is null || string.IsNullOrWhiteSpace(row.Result))) return null;
        var values = new decimal[Tests.Length];
        for (var i = 0; i < Tests.Length; i++)
        {
            var name = Label(Tests[i]);
            if (found[i] is not { } row)
                return $"The {Tests[i]} row is missing. Segmenters, Lymphocytes and Monocytes must total 1.00.";
            if (i == 2 && values[0] + values[1] > 1m)
                return $"Segmenters ({Format(values[0])}) + Lymphocytes ({Format(values[1])}) = {Format(values[0] + values[1])}, which exceeds 1.00, so Monocytes cannot be calculated.";
            if (!LabTestRow.TryNumber(row.Result, out values[i]))
                return $"Enter {name} as a decimal (e.g. 0.62). Segmenters, Lymphocytes and Monocytes must total 1.00.";
            if (values[i] is < 0m or > 1m)
                return $"{name} must be between 0.00 and 1.00.";
        }
        var total = values.Sum();
        return total == 1m
            ? null
            : $"Segmenters ({Format(values[0])}) + Lymphocytes ({Format(values[1])}) + Monocytes ({Format(values[2])}) = {Format(total)}. The total must equal exactly 1.00.";
    }

    public static void Track(ObservableCollection<LabTestRow> rows, bool calculateOnLoad = true)
    {
        void RowChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(LabTestRow.Test)
                || (e.PropertyName == nameof(LabTestRow.Result) && sender is LabTestRow row
                    && Tests.Contains(row.Test.Trim(), StringComparer.OrdinalIgnoreCase))) Refresh(rows);
        }
        foreach (var row in rows) row.PropertyChanged += RowChanged;
        rows.CollectionChanged += (_, e) =>
        {
            foreach (LabTestRow row in e.OldItems ?? Array.Empty<LabTestRow>()) row.PropertyChanged -= RowChanged;
            foreach (LabTestRow row in e.NewItems ?? Array.Empty<LabTestRow>()) row.PropertyChanged += RowChanged;
            Refresh(rows);
        };
        Refresh(rows, calculateOnLoad);
    }

    private static void Refresh(IList<LabTestRow> rows, bool calculate = true)
    {
        var monocytes = Find(rows, Tests[2]);
        if (calculate && monocytes is not null) monocytes.Result = CalculateMonocytes(rows);
        var totalRow = Find(rows, TotalRowTest);
        foreach (var row in rows)
        {
            row.IsResultReadOnly = ReferenceEquals(row, monocytes);
            if (!ReferenceEquals(row, totalRow)) row.DifferentialTotal = string.Empty;
        }
        if (totalRow is not null) totalRow.DifferentialTotal = Summary(rows);
    }

    // Monocytes = 1.00 − (Segmenters + Lymphocytes); blank until both are valid and their sum does not exceed 1.00.
    private static string CalculateMonocytes(IList<LabTestRow> rows)
    {
        if (Find(rows, Tests[0]) is not { } segmenters || Find(rows, Tests[1]) is not { } lymphocytes
            || !LabTestRow.TryNumber(segmenters.Result, out var s) || !LabTestRow.TryNumber(lymphocytes.Result, out var l)
            || s is < 0m or > 1m || l is < 0m or > 1m || s + l > 1m)
            return string.Empty;
        return Format(1m - (s + l));
    }

    private static string Summary(IList<LabTestRow> rows)
    {
        decimal total = 0;
        var entered = false;
        foreach (var test in Tests)
        {
            if (Find(rows, test) is not { } row || string.IsNullOrWhiteSpace(row.Result)) continue;
            if (!LabTestRow.TryNumber(row.Result, out var value)) return "— enter decimals (e.g. 0.62)";
            total += value;
            entered = true;
        }
        if (!entered) return "— enter Segmenters and Lymphocytes";
        return Validate(rows) is null ? $"{Format(total)} (valid)" : $"{Format(total)} (must equal 1.00)";
    }

    private static LabTestRow? Find(IEnumerable<LabTestRow> rows, string test) =>
        rows.FirstOrDefault(row => string.Equals(row.Test.Trim(), test, StringComparison.OrdinalIgnoreCase));

    private static string Label(string test) => test[0] + test[1..].ToLowerInvariant();

    private static string Format(decimal value) => value.ToString("0.00##", CultureInfo.InvariantCulture);
}
