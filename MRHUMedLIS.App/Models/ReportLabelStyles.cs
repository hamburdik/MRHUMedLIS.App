namespace MRHUMedLIS.App.Models;

/// <summary>
/// The keys of the captions the sheet prints around its values: the field names of the patient grid, the column
/// headings of the results table, the section bands, the note and signatory labels. A caption is styled under its
/// own key and falls back to the key of its group, so one choice can format every heading or only one of them.
/// Keys are built here alone, so the renderer and the drawer cannot drift apart.
/// </summary>
public static class ReportLabelStyles
{
    public const string Prefix = "label.";

    public const string PatientGroup = Prefix + "patient";
    public const string Headings = Prefix + "head";
    public const string Bands = Prefix + "band";
    public const string Details = Prefix + "detail";
    public const string Notes = Prefix + "note";
    public const string Signatories = Prefix + "signatory";
    public const string CustomFields = Prefix + "custom";
    public const string Clinical = Prefix + "clinical";

    /// <summary>The "PRC License No." line that leads the licence number of every signatory.</summary>
    public const string LicenseCaption = Signatories + ".license";

    /// <summary>The caption of one printed field, styled apart from the value it names.</summary>
    public static string Of(string fieldKey) => Prefix + fieldKey;

    /// <summary>One column heading of the results table: test, result, unit, reference or flag.</summary>
    public static string Head(string column) => Headings + "." + column;

    /// <summary>The band of one printed section, named after the section title itself.</summary>
    public static string Band(string title) => Bands + "." + CustomFieldDef.SlugFrom(title);

    /// <summary>The caption of one saved note, such as REMARKS or PREGNANCY TEST.</summary>
    public static string Note(string caption) => Notes + "." + CustomFieldDef.SlugFrom(caption);

    /// <summary>The caption of one sub-line of a test row, such as Description or AFB Field.</summary>
    public static string Detail(string caption) => Details + "." + CustomFieldDef.SlugFrom(caption);

    /// <summary>The role line under a signature, named by the role the sheet stores.</summary>
    public static string Signatory(string role) => Signatories + "." + CustomFieldDef.SlugFrom(role);

    /// <summary>The caption a custom field prints, wherever it is placed.</summary>
    public static string Custom(string fieldKey) => CustomFields + "." + CustomFieldDef.SlugFrom(fieldKey);

    /// <summary>
    /// The wording of the captions the sheet names itself, so the renderer prints them and the drawer offers the
    /// same words to edit. A caption the report itself names — a band, a note, a custom field — is worded by the
    /// report and has no entry here.
    /// </summary>
    private static readonly Dictionary<string, string> FixedCaptions = new(StringComparer.Ordinal)
    {
        [Head("test")] = "TEST",
        [Head("result")] = "RESULT",
        [Head("unit")] = "UNIT",
        [Head("reference")] = "REFERENCE RANGE",
        [Head("flag")] = "FLAG",
        [Detail("Description")] = "Description",
        [Detail("AFB Field")] = "AFB Field",
        [LicenseCaption] = "PRC License No.",
        [Clinical] = "Ongoing Treatment"
    };

    /// <summary>The wording one caption prints when nobody renamed it, or null when the report words it itself.</summary>
    public static string? DefaultText(string key)
    {
        if (FixedCaptions.TryGetValue(key, out var fixedText)) return fixedText;
        if (!key.StartsWith(Prefix + "patient.", StringComparison.Ordinal)) return null;
        return ReportFieldCatalog.Label(key[Prefix.Length..]);
    }

    public static bool IsLabel(string key) => key.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>
    /// The group a caption belongs to, or null when the key is not a caption or already names a whole group.
    /// </summary>
    public static string? Parent(string key)
    {
        if (!IsLabel(key)) return null;
        var dot = key.LastIndexOf('.');
        return dot <= Prefix.Length - 1 ? null : key[..dot];
    }
}
