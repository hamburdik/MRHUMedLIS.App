using System.Globalization;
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
    /// <summary>How long the wording of one printed caption may be.</summary>
    public const int MaxCaptionLength = 60;

    public string TemplateId { get; set; } = string.Empty;
    public int RecordId { get; set; }
    public Dictionary<string, string> BuiltInValues { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> BuiltInOverrides { get; set; } = new(StringComparer.Ordinal);
    public List<CustomFieldDef> CustomFieldDefs { get; set; } = [];
    public Dictionary<string, string> CustomFieldValues { get; set; } = new(StringComparer.Ordinal);
    public List<ReportTableRow> TableRows { get; set; } = [];
    public ReportSignatories Signatories { get; set; } = new();
    public bool AutoFlagging { get; set; } = true;
    /// <summary>How the text of one field prints, for the fields the operator restyled. Keyed like the values.</summary>
    public Dictionary<string, ReportFieldStyle> FieldStyles { get; set; } = new(StringComparer.Ordinal);
    /// <summary>
    /// The wording the operator chose for a printed caption, such as the heading of a column or the label of a
    /// patient field. Keyed like <see cref="ReportLabelStyles"/>, so a caption keeps its identity when it is renamed.
    /// </summary>
    public Dictionary<string, string> CaptionTexts { get; set; } = new(StringComparer.Ordinal);
    /// <summary>
    /// The first printed unit that falls beyond the half of the long bond sheet, empty when the report fits. The
    /// preview measures it, so the exported sheet can colour the overflow and draw the cut line without any script.
    /// </summary>
    public string HalfSheetFrom { get; set; } = string.Empty;

    /// <summary>How many fields were changed by hand after the document was loaded.</summary>
    [JsonIgnore]
    public int OverrideCount => BuiltInOverrides.Count + Signatories.Overrides.Count;

    /// <summary>How many fields print in a typeface the operator chose instead of the one the sheet was designed with.</summary>
    [JsonIgnore]
    public int StyledFieldCount => FieldStyles.Count(pair => !pair.Value.IsEmpty);

    /// <summary>How many captions print a wording the operator typed instead of the one the sheet was designed with.</summary>
    [JsonIgnore]
    public int CaptionEditCount => CaptionTexts.Count;

    /// <summary>The wording a caption prints: the typed one when there is one, otherwise the sheet's own.</summary>
    public string CaptionText(string key, string fallback)
        => CaptionTexts.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text) ? text : fallback;

    /// <summary>Records the wording of a caption. Wording it as the sheet does, or not at all, is no edit at all.</summary>
    public void SetCaptionText(string key, string text, string fallback)
    {
        text = (text ?? string.Empty).Trim();
        if (text.Length == 0 || text == fallback) CaptionTexts.Remove(key);
        else CaptionTexts[key] = text;
    }

    public void ResetCaptionText(string key) => CaptionTexts.Remove(key);

    public void ResetAllCaptionTexts() => CaptionTexts.Clear();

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

    /// <summary>
    /// The style a printed value carries: its own when one was set, otherwise the style of the whole test row it
    /// belongs to, so one choice can format a row without writing it into every cell. A caption that has none of
    /// its own takes the style of its group, so one choice can format every heading or band.
    /// </summary>
    public ReportFieldStyle? ResolveStyle(string key)
    {
        if (FieldStyles.TryGetValue(key, out var exact) && !exact.IsEmpty) return exact;
        for (var group = ReportLabelStyles.Parent(key); group is not null; group = ReportLabelStyles.Parent(group))
            if (FieldStyles.TryGetValue(group, out var shared) && !shared.IsEmpty) return shared;
        var row = RowStyleKey(key);
        if (row is not null && FieldStyles.TryGetValue(row, out var whole) && !whole.IsEmpty) return whole;
        return null;
    }

    public void SetStyle(string key, ReportFieldStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        if (style.IsEmpty) FieldStyles.Remove(key);
        else FieldStyles[key] = style;
    }

    public void ResetStyle(string key) => FieldStyles.Remove(key);

    public void ResetAllStyles() => FieldStyles.Clear();

    /// <summary>Drops the measured overflow marker, so the next preview measures the report again.</summary>
    public void ResetHalfSheet() => HalfSheetFrom = string.Empty;

    /// <summary>The row-wide style key of one cell of a test row, or null when the key is not a table cell.</summary>
    private static string? RowStyleKey(string key)
    {
        if (!key.StartsWith("row.", StringComparison.Ordinal)) return null;
        var dot = key.IndexOf('.', "row.".Length);
        return dot < 0 ? key : key[..dot];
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

/// <summary>
/// How one report field prints: the typeface choices an operator made for its text. Every property is optional,
/// and only the listed fonts, sizes and colours can be stored, so a document can never carry free text into the
/// style of the printed sheet. A stored size is still a listed one, but it is the sheet that sets the size.
/// </summary>
public sealed class ReportFieldStyle
{
    public const double MinSizePt = 5;
    public const double MaxSizePt = 30;

    /// <summary>The families the sheet offers, all of them installed with Windows.</summary>
    public static readonly IReadOnlyList<string> FontFamilies =
        (string[])["Segoe UI", "Arial", "Times New Roman", "Georgia", "Calibri", "Tahoma", "Verdana", "Courier New"];

    public static readonly IReadOnlyList<double> FontSizesPt = (double[])[6, 7, 8, 8.5, 9, 9.5, 10, 11, 12, 14, 16, 18, 20, 24, 28];

    public static readonly IReadOnlyList<(string Label, string Hex)> Colors =
    ((string Label, string Hex)[])[
        ("Black", "#111111"), ("Red", "#D11A1A"), ("Blue", "#004ED6"), ("Green", "#107C41"),
        ("Purple", "#493D85"), ("Maroon", "#7A1F1F"), ("Grey", "#4A5361"), ("Orange", "#B26A00")
    ];

    public string? FontFamily { get; set; }
    public double? FontSizePt { get; set; }
    public bool? Bold { get; set; }
    public bool? Italic { get; set; }
    public string? ColorHex { get; set; }

    /// <summary>Whether the field prints with the sheet's own design.</summary>
    [JsonIgnore]
    public bool IsEmpty => string.IsNullOrEmpty(FontFamily) && FontSizePt is null && Bold is null
        && Italic is null && string.IsNullOrEmpty(ColorHex);

    public ReportFieldStyle Copy() => new()
    {
        FontFamily = FontFamily, FontSizePt = FontSizePt, Bold = Bold, Italic = Italic, ColorHex = ColorHex
    };

    /// <summary>The reason this style cannot print, or null when every property is one the sheet offers.</summary>
    public string? Validate()
    {
        if (!string.IsNullOrEmpty(FontFamily) && !FontFamilies.Contains(FontFamily)) return "Choose one of the listed fonts.";
        if (FontSizePt is { } size && (size < MinSizePt || size > MaxSizePt || double.IsNaN(size) || double.IsInfinity(size)))
            return $"A font size is between {MinSizePt.ToString("0.#", CultureInfo.InvariantCulture)} and " +
                $"{MaxSizePt.ToString("0.#", CultureInfo.InvariantCulture)} pt.";
        if (!string.IsNullOrEmpty(ColorHex)
            && !Colors.Any(color => color.Hex.Equals(ColorHex, StringComparison.OrdinalIgnoreCase)))
            return "Choose one of the listed colours.";
        return null;
    }

    /// <summary>
    /// The declarations written into the sheet, empty when the field prints as designed. The size of the text is not
    /// one of them: the half of the long bond sheet is measured against the sizes the form was built with, so a field
    /// printed larger than its design moves the cut line and pushes everything after it off the half. A size an older
    /// document stored stays stored and simply prints at the size the sheet was designed for.
    /// </summary>
    public string ToCss()
    {
        if (Validate() is not null) return string.Empty;
        var parts = new List<string>(4);
        if (!string.IsNullOrEmpty(FontFamily)) parts.Add("font-family:'" + FontFamily + "'");
        if (Bold is { } bold) parts.Add("font-weight:" + (bold ? "bold" : "normal"));
        if (Italic is { } italic) parts.Add("font-style:" + (italic ? "italic" : "normal"));
        if (!string.IsNullOrEmpty(ColorHex)) parts.Add("color:" + ColorHex.ToLowerInvariant());
        return string.Join(";", parts);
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

    public static readonly IReadOnlyList<string> All = (string[])[Text, Number, Date, Select, Boolean, TextArea];
}

public static class CustomFieldSections
{
    public const string Header = "header";
    public const string PatientMeta = "patient_meta";
    public const string ResultsTable = "results_table";
    public const string Remarks = "remarks";
    public const string Footer = "footer";

    public static readonly IReadOnlyList<string> All = (string[])[Header, PatientMeta, ResultsTable, Remarks, Footer];
}

public static class CustomFieldPlacements
{
    public const string LeftColumn = "left_col";
    public const string RightColumn = "right_col";
    public const string FullWidth = "full_width";
    public const string RowAppend = "row_append";

    public static readonly IReadOnlyList<string> All = (string[])[LeftColumn, RightColumn, FullWidth, RowAppend];
}

public static class CustomFieldScopes
{
    public const string Template = "template";
    public const string RecordOverride = "record_override";

    public static readonly IReadOnlyList<string> All = (string[])[Template, RecordOverride];
}
