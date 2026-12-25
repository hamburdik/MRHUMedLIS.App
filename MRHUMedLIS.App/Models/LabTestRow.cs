using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace MRHUMedLIS.App.Models;

public sealed class LabTestRow : INotifyPropertyChanged
{
    private string _section = string.Empty;
    private string _test = string.Empty;
    private string _result = string.Empty;
    private string _unit = string.Empty;
    private string _referenceRange = string.Empty;
    private string _lowerLimit = string.Empty;
    private string _upperLimit = string.Empty;
    private string _description = string.Empty;
    private string _afbField = string.Empty;

    public string Section { get => _section; set => Set(ref _section, value); }
    public string Test { get => _test; set => Set(ref _test, value); }
    public string Result { get => _result; set => Set(ref _result, value); }
    public string Unit { get => _unit; set => Set(ref _unit, value); }
    public string ReferenceRange { get => _referenceRange; set => Set(ref _referenceRange, value); }
    public string LowerLimit { get => _lowerLimit; set => Set(ref _lowerLimit, value); }
    public string UpperLimit { get => _upperLimit; set => Set(ref _upperLimit, value); }
    public string Description { get => _description; set => Set(ref _description, value); }
    public string AfbField { get => _afbField; set => Set(ref _afbField, value); }

    public int TemplateColumn { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsBoldResult { get; init; }
    public bool IsTestEditable { get; init; }
    public bool IsTestReadOnly => !IsTestEditable;
    public bool IsSkinSlitSmearSite { get; init; }
    // Set on a fixed-name row the operator may still delete when the test was not performed.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsRemovableRow { get; init; }
    public bool IsRemovableFecalSmear => (IsTestEditable || IsRemovableRow) && !IsSkinSlitSmearSite;
    public bool IsUnitEditable { get; init; }
    public bool IsUnitReadOnly => !IsUnitEditable;
    public bool HasUnit => IsUnitEditable || !string.IsNullOrWhiteSpace(Unit);
    public IReadOnlyList<string> ResultChoices { get; init; } = [];
    public bool HasResultChoices => ResultChoices.Count > 0;
    public bool IsFreeTextResult => !HasResultChoices;
    public bool HasDescription { get; init; }
    public bool HasInlineDescription => HasDescription && IsSkinSlitSmearSite;
    public bool HasSeparateDescription => HasDescription && !HasInlineDescription;
    // Each panel prints its description in a differently meant workbook cell, so the input is labelled per panel.
    public string DescriptionHeader { get; init; } = "Description / Cell Structure";
    public bool HasAfbField { get; init; }
    public IReadOnlyList<string> DescriptionChoices { get; init; } = [];
    public IReadOnlyList<string> AfbFieldChoices { get; init; } = [];

    // The closing remarks line carries no workbook reference range, so its two boxes stack down the row
    // instead of spreading across the test/result/reference columns.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsRemarksStatement { get; init; }
    public bool HasSideBySideColumns => !IsRemarksStatement;
    public bool StacksResultBelowTest => IsRemarksStatement;
    public bool HasReferenceRangeColumn => !IsSkinSlitSmearSite && !IsRemarksStatement;

    // Half-width panels share the table with a second column, so their remarks boxes reach further out to
    // stay about as wide as the boxes in a full-width panel.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsHalfWidthTable { get; set; }
    public int RemarksBoxColumn => IsHalfWidthTable ? 1 : 3;
    public int RemarksBoxColumnSpan => IsHalfWidthTable ? 8 : 4;

    private string _differentialTotal = string.Empty;

    // Display-only; never persisted.
    public string DifferentialTotal
    {
        get => _differentialTotal;
        set
        {
            value ??= string.Empty;
            if (_differentialTotal == value) return;
            _differentialTotal = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DifferentialTotal)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasDifferentialTotal)));
        }
    }

    public bool HasDifferentialTotal => _differentialTotal.Length > 0;

    private bool _isResultReadOnly;

    // Display-only; set for calculated results such as Monocytes.
    public bool IsResultReadOnly
    {
        get => _isResultReadOnly;
        set
        {
            if (_isResultReadOnly == value) return;
            _isResultReadOnly = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsResultReadOnly)));
        }
    }

    // Predefined template limits; not persisted. Sex-specific tests have different female and male limits.
    public (string Lower, string Upper)? FemaleLimits { get; init; }
    public (string Lower, string Upper)? MaleLimits { get; init; }

    private bool _awaitingSex;

    public void ApplySex(string sex)
    {
        var limits = sex switch
        {
            "Female" => FemaleLimits,
            "Male" => MaleLimits,
            _ => FemaleLimits == MaleLimits ? FemaleLimits : null
        };
        _awaitingSex = limits is null && FemaleLimits != MaleLimits && sex is not ("Female" or "Male");
        LowerLimit = limits?.Lower ?? string.Empty;
        UpperLimit = limits?.Upper ?? string.Empty;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Comparison)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RangePosition)));
    }

    private const string BelowRange = "Below reference range";
    private const string AboveRange = "Above reference range";

    public string Comparison
    {
        get
        {
            if (!TryGetLimits(out var lower, out var upper, out var upperExclusive)) return "Check numeric limits";
            if (lower is null && upper is null) return _awaitingSex ? "Select Gender to compare" : "Not compared";
            if (string.IsNullOrWhiteSpace(Result)) return "Awaiting result";
            if (!TryNumber(Result, out var result)) return "Non-numeric result";
            if (lower is { } min && result < min) return BelowRange;
            if (upper is { } max && (upperExclusive ? result >= max : result > max)) return AboveRange;
            return "Within reference range";
        }
    }

    // -1 below the lower limit, 1 above the upper limit, 0 otherwise.
    public int RangePosition => Comparison switch { BelowRange => -1, AboveRange => 1, _ => 0 };

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Test)) return "Every row needs a test name.";
        if (Test.Length > 200 || Result.Length > 200 || ReferenceRange.Length > 1000 ||
            LowerLimit.Length > 64 || UpperLimit.Length > 64 || Unit.Length > 50 ||
            Section.Length > 100 || Description.Length > 500 || AfbField.Length > 200)
            return "A test row exceeds its field length limit.";
        if (!TryGetLimits(out _, out _, out _)) return "Enter valid numeric lower/upper limits using a decimal point, with lower not greater than upper.";
        return null;
    }

    // An upper limit written as "<200" excludes 200 itself, matching reference text such as "< 200 mg/dL".
    private bool TryGetLimits(out decimal? lower, out decimal? upper, out bool upperExclusive)
    {
        lower = null;
        upper = null;
        upperExclusive = false;
        if (!string.IsNullOrWhiteSpace(LowerLimit))
        {
            if (!TryNumber(LowerLimit, out var number)) return false;
            lower = number;
        }
        if (!string.IsNullOrWhiteSpace(UpperLimit))
        {
            var text = UpperLimit.Trim();
            upperExclusive = text.StartsWith('<');
            if (!TryNumber(upperExclusive ? text[1..] : text, out var number)) return false;
            upper = number;
        }
        return lower is null || upper is null || lower <= upper;
    }

    internal static bool TryNumber(string text, out decimal number) => decimal.TryParse(text,
        NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite |
        NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
        CultureInfo.InvariantCulture, out number);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set(ref string field, string value, [CallerMemberName] string? propertyName = null)
    {
        value ??= string.Empty;
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        if (propertyName == nameof(Unit)) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasUnit)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Comparison)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RangePosition)));
    }
}
