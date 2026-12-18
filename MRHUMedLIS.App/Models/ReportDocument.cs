using System.Text.Json.Serialization;

namespace MRHUMedLIS.App.Models;

/// <summary>
/// One editable report document. It keeps the values captured from the saved laboratory request
/// (<see cref="BuiltInValues"/>), the edits a user applied on top of them
/// (<see cref="BuiltInOverrides"/>) and the custom fields, so a printed or exported report can always be
/// reproduced without touching the saved database rows.
/// </summary>
public sealed class ReportDocument
{
    public const string SignatoryPrefix = "footer.signatory.";

    public string TemplateId { get; set; } = string.Empty;
    public int RecordId { get; set; }
    public Dictionary<string, string> BuiltInValues { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> BuiltInOverrides { get; set; } = new(StringComparer.Ordinal);
    public List<CustomFieldDef> CustomFieldDefs { get; set; } = [];
    public Dictionary<string, string> CustomFieldValues { get; set; } = new(StringComparer.Ordinal);
    public List<ReportTableRow> TableRows { get; set; } = [];
    public ReportSignatories Signatories { get; set; } = new();
    public bool AutoFlagging { get; set; } = true;

    /// <summary>How many fields were changed by hand after the document was loaded.</summary>
    [JsonIgnore]
    public int OverrideCount => BuiltInOverrides.Count + Signatories.Overrides.Count;

    /// <summary>The value the saved laboratory request carries for a built-in field.</summary>
    public string BaseValue(string key) => BuiltInValues.TryGetValue(key, out var value) ? value : string.Empty;

    /// <summary>The value that prints: the override when one exists, otherwise the saved value.</summary>
    public string Value(string key)
    {
        if (BuiltInOverrides.TryGetValue(key, out var overridden)) return overridden;
        if (TrySignatoryKey(key, out var signatoryKey)
            && Signatories.Overrides.TryGetValue(signatoryKey, out var line)) return line;
        return BaseValue(key);
    }

    public bool HasOverride(string key)
    {
        if (BuiltInOverrides.ContainsKey(key)) return true;
        return TrySignatoryKey(key, out var signatoryKey) && Signatories.Overrides.ContainsKey(signatoryKey);
    }

    /// <summary>Records a hand edit. The saved database row is never touched.</summary>
    public void SetOverride(string key, string value)
    {
        value ??= string.Empty;
        if (TrySignatoryKey(key, out var signatoryKey)) Signatories.Overrides[signatoryKey] = value;
        else BuiltInOverrides[key] = value;
    }

    /// <summary>Drops a hand edit so the saved value prints again.</summary>
    public void ResetOverride(string key)
    {
        BuiltInOverrides.Remove(key);
        if (TrySignatoryKey(key, out var signatoryKey)) Signatories.Overrides.Remove(signatoryKey);
    }

    /// <summary>Drops every hand edit, built-in and signatory alike.</summary>
    public void ResetAllOverrides()
    {
        BuiltInOverrides.Clear();
        Signatories.Overrides.Clear();
    }

    public string CustomValue(CustomFieldDef definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (CustomFieldValues.TryGetValue(definition.Key, out var value)) return value;
        return definition.DefaultValue;
    }

    public void SetCustomValue(string key, string value) => CustomFieldValues[key] = value ?? string.Empty;

    public void ResetCustomValue(string key) => CustomFieldValues.Remove(key);

    /// <summary>Signatory lines live under the signatory role, so one map keeps them apart from the other fields.</summary>
    private static bool TrySignatoryKey(string key, out string signatoryKey)
    {
        signatoryKey = string.Empty;
        if (!key.StartsWith(SignatoryPrefix, StringComparison.Ordinal)) return false;
        var rest = key[SignatoryPrefix.Length..];
        var dot = rest.IndexOf('.');
        if (dot <= 0 || dot == rest.Length - 1) return false;
        var role = rest[..dot] switch
        {
            "pathologist" => LabSignatory.Pathologist,
            "examiner" => LabSignatory.Examiner,
            "validator" or "verifier" => LabSignatory.Verifier,
            _ => string.Empty
        };
        if (role.Length == 0) return false;
        var part = rest[(dot + 1)..];
        if (part is not ("name" or "credentials" or "license")) return false;
        signatoryKey = role + "." + part;
        return true;
    }
}

/// <summary>The signatories of one report document and the lines a user changed on them.</summary>
public sealed class ReportSignatories
{
    public string Pathologist { get; set; } = string.Empty;
    public string Examiner { get; set; } = string.Empty;
    public bool IncludeValidator { get; set; } = true;
    public Dictionary<string, string> Overrides { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>One test row of the results table, as it prints after editing.</summary>
public sealed class ReportTableRow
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
    /// <summary>A hand-set flag: L, H, another letter or empty to let the automatic flag decide.</summary>
    public string Flag { get; set; } = string.Empty;
    /// <summary>Values of the custom fields that print as extra columns of this row.</summary>
    public Dictionary<string, string> CustomValues { get; set; } = new(StringComparer.Ordinal);

    public static ReportTableRow FromRow(LabTestRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return new ReportTableRow
        {
            Section = row.Section, Test = row.Test, Result = row.Result, Unit = row.Unit,
            ReferenceRange = row.ReferenceRange, LowerLimit = row.LowerLimit, UpperLimit = row.UpperLimit,
            Description = row.Description, AfbField = row.AfbField
        };
    }

    public bool HasEntry =>
        !string.IsNullOrWhiteSpace(Result) || !string.IsNullOrWhiteSpace(Description) || !string.IsNullOrWhiteSpace(AfbField);

    /// <summary>Where the saved numeric limits place this result: -1 below, 1 above, 0 inside or not numeric.</summary>
    public int ComputedRangePosition()
    {
        var probe = new LabTestRow { Result = Result, LowerLimit = LowerLimit, UpperLimit = UpperLimit };
        return probe.RangePosition;
    }
}

/// <summary>The definition of one custom field: what it is called, how it is typed and where it prints.</summary>
public sealed class CustomFieldDef
{
    public const int MaxLabelLength = 60;
    public const int MaxKeyLength = 40;
    public const int MaxValueLength = 500;

    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string Type { get; set; } = CustomFieldTypes.Text;
    public string DefaultValue { get; set; } = string.Empty;
    public bool Required { get; set; }
    public string Unit { get; set; } = string.Empty;
    public string Section { get; set; } = CustomFieldSections.PatientMeta;
    public string Placement { get; set; } = CustomFieldPlacements.LeftColumn;
    public bool Visible { get; set; } = true;
    public int Order { get; set; }
    public string Scope { get; set; } = CustomFieldScopes.Template;
    public List<string> Options { get; set; } = [];

    public CustomFieldDef Copy() => new()
    {
        Id = Id, Label = Label, Key = Key, Type = Type, DefaultValue = DefaultValue, Required = Required,
        Unit = Unit, Section = Section, Placement = Placement, Visible = Visible, Order = Order,
        Scope = Scope, Options = [.. Options]
    };

    /// <summary>The reason this definition cannot be used, or null when it is valid.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Label)) return "Every custom field needs a label.";
        if (Label.Length > MaxLabelLength) return $"A custom field label may contain up to {MaxLabelLength} characters.";
        if (string.IsNullOrWhiteSpace(Key)) return "Every custom field needs a key.";
        if (Key.Length > MaxKeyLength) return $"A custom field key may contain up to {MaxKeyLength} characters.";
        if (Key.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
            return "A custom field key may use letters, digits, dashes and underscores only.";
        if (!CustomFieldTypes.All.Contains(Type)) return "Choose a custom field type.";
        if (!CustomFieldSections.All.Contains(Section)) return "Choose a section for the custom field.";
        if (!CustomFieldPlacements.All.Contains(Placement)) return "Choose a placement for the custom field.";
        if (!CustomFieldScopes.All.Contains(Scope)) return "Choose a scope for the custom field.";
        if (DefaultValue.Length > MaxValueLength) return $"A custom field value may contain up to {MaxValueLength} characters.";
        if (Unit.Length > 50) return "A custom field unit may contain up to 50 characters.";
        if (Type == CustomFieldTypes.Select && Options.Count == 0)
            return "A choice field needs at least one option.";
        return null;
    }

    /// <summary>Turns a label into a key that may be used as a column and a stored value.</summary>
    public static string SlugFrom(string label)
    {
        var slug = new string((label ?? string.Empty).Trim().ToLowerInvariant()
            .Select(character => char.IsAsciiLetterOrDigit(character) ? character : '-')
            .ToArray());
        while (slug.Contains("--", StringComparison.Ordinal)) slug = slug.Replace("--", "-", StringComparison.Ordinal);
        slug = slug.Trim('-');
        if (slug.Length == 0) slug = "custom-field";
        return slug.Length > MaxKeyLength ? slug[..MaxKeyLength] : slug;
    }
}

public static class CustomFieldTypes
{
    public const string Text = "text";
    public const string Number = "number";
    public const string Date = "date";
    public const string Select = "select";
    public const string Boolean = "boolean";
    public const string TextArea = "textarea";

    public static readonly IReadOnlyList<string> All = [Text, Number, Date, Select, Boolean, TextArea];
}

public static class CustomFieldSections
{
    public const string Header = "header";
    public const string PatientMeta = "patient_meta";
    public const string ResultsTable = "results_table";
    public const string Remarks = "remarks";
    public const string Footer = "footer";

    public static readonly IReadOnlyList<string> All = [Header, PatientMeta, ResultsTable, Remarks, Footer];
}

public static class CustomFieldPlacements
{
    public const string LeftColumn = "left_col";
    public const string RightColumn = "right_col";
    public const string FullWidth = "full_width";
    public const string RowAppend = "row_append";

    public static readonly IReadOnlyList<string> All = [LeftColumn, RightColumn, FullWidth, RowAppend];
}

public static class CustomFieldScopes
{
    public const string Template = "template";
    public const string RecordOverride = "record_override";

    public static readonly IReadOnlyList<string> All = [Template, RecordOverride];
}
