using System.Globalization;
using System.Text.RegularExpressions;

namespace MRHUMedLIS.App.Models;

/// <summary>One editable field of the printed report: its key, its label and where its saved value comes from.</summary>
public sealed record ReportFieldDescriptor(string Key, string Label, string Section, Func<LabEntryRecord, string> Base);

/// <summary>
/// The editable fields of the laboratory report, one for every value the preview prints. The catalog is the
/// single place that knows what a field means, so the drawer, the inline editor and the renderer agree on
/// the same keys.
/// </summary>
public static class ReportFieldCatalog
{
    public const string HeaderSection = "header";
    public const string TitleSection = "title";
    public const string PatientSection = "patient_meta";
    public const string RemarksSection = "remarks";
    public const string FooterSection = "footer";

    public const string VersionKey = "header.version";
    public const string MainTitleKey = "title.main";
    public const string SubtitleKey = "title.subtitle";
    public const string RemarksKey = "remarks.text";
    public const string LegendLowKey = "legend.low";
    public const string LegendHighKey = "legend.high";

    /// <summary>Every saved slip carries the application version, so a printed report stays traceable to its build.</summary>
    public static string Version { get; } = "v" + typeof(ReportFieldCatalog).Assembly.GetName().Version!.ToString(4);

    public static readonly IReadOnlyList<ReportFieldDescriptor> All =
    (ReportFieldDescriptor[])[
        new("header.municipality", "Municipality / Office Title", HeaderSection, _ => "Municipality of Malungon"),
        new("header.office", "Office Name", HeaderSection, _ => "Municipal Health Office"),
        new("header.clinic", "Clinic Name", HeaderSection, _ => "MALUNGON RHU CLINICAL LABORATORY"),
        new("header.address", "Address", HeaderSection, _ => "Imelda St., Poblacion, Malungon, Sarangani Province"),
        new("header.email", "Email", HeaderSection, _ => "malungon.mho@gmail.com"),
        new("header.accreditation", "Accreditation / License", HeaderSection, _ => "DOH Accredited (License No. 12-0016-22-PCF-1)"),
        new(VersionKey, "Version Badge", HeaderSection, _ => Version),
        new(MainTitleKey, "Report Title", TitleSection, _ => "Laboratory Test Report"),
        new(SubtitleKey, "Subtitle / Report Type", TitleSection, entry => entry.LaboratoryName),
        new("patient.id", "Patient ID", PatientSection, entry => entry.PatientId),
        new("patient.ageSex", "Age/Sex", PatientSection, entry => AgeAndSex(entry)),
        new("patient.name", "Name", PatientSection, entry => entry.PatientName),
        new("patient.civilStatus", "Civil status", PatientSection, entry => entry.CivilStatus),
        new("patient.birthdate", "Birthdate", PatientSection, entry => entry.DateOfBirth.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        new("patient.collected", "Date & Time Collected", PatientSection, entry => Timestamp(entry.DateTimeReceived)),
        new("patient.address", "Address", PatientSection, entry => entry.PatientAddress),
        new("patient.released", "Date & Time Released", PatientSection,
            entry => entry.DateTimeReleased is { } released ? Timestamp(released) : "Not yet released"),
        new("patient.physician", "Requesting Physician", PatientSection, entry => entry.PhysicianId),
        new("patient.specimen", "Specimen", PatientSection, entry => entry.Specimen),
        new(LegendLowKey, "Legend Label (L)", RemarksSection, _ => "L"),
        new(LegendHighKey, "Legend Label (H)", RemarksSection, _ => "H"),
        new(RemarksKey, "REMARKS", RemarksSection, entry => RemarksText(entry)),
        new(SignatoryKey(LabSignatory.Pathologist, "name"), "Pathologist — Display Name", FooterSection,
            entry => SignatoryName(entry, LabSignatory.Pathologist)),
        new(SignatoryKey(LabSignatory.Pathologist, "credentials"), "Pathologist — Credentials", FooterSection,
            entry => SignatoryCredentials(entry, LabSignatory.Pathologist)),
        new(SignatoryKey(LabSignatory.Pathologist, "license"), "Pathologist — PRC / License No.", FooterSection,
            entry => SignatoryLicense(entry, LabSignatory.Pathologist)),
        new(SignatoryKey(LabSignatory.Examiner, "name"), "Examiner — Display Name", FooterSection,
            entry => SignatoryName(entry, LabSignatory.Examiner)),
        new(SignatoryKey(LabSignatory.Examiner, "credentials"), "Examiner — Credentials", FooterSection,
            entry => SignatoryCredentials(entry, LabSignatory.Examiner)),
        new(SignatoryKey(LabSignatory.Examiner, "license"), "Examiner — PRC / License No.", FooterSection,
            entry => SignatoryLicense(entry, LabSignatory.Examiner)),
        new(SignatoryKey(LabSignatory.Verifier, "name"), "Validator — Display Name", FooterSection,
            entry => SignatoryName(entry, LabSignatory.Verifier)),
        new(SignatoryKey(LabSignatory.Verifier, "credentials"), "Validator — Credentials", FooterSection,
            entry => SignatoryCredentials(entry, LabSignatory.Verifier)),
        new(SignatoryKey(LabSignatory.Verifier, "license"), "Validator — PRC / License No.", FooterSection,
            entry => SignatoryLicense(entry, LabSignatory.Verifier))
    ];

    public static string SignatoryKey(string role, string part) =>
        ReportDocument.SignatoryPrefix + role.ToLowerInvariant() + "." + part;

    /// <summary>The keys of the fields placed in one section, in the order the report prints them.</summary>
    public static IEnumerable<ReportFieldDescriptor> InSection(string section) =>
        All.Where(field => field.Section == section);

    /// <summary>The wording the sheet uses for one field, so the renderer and the drawer name it alike.</summary>
    public static string Label(string key) =>
        All.FirstOrDefault(field => field.Key == key)?.Label ?? key;

    /// <summary>
    /// The request-page letterhead line each header field prints, so the one rename the vendor makes on the
    /// Customize Fields card reaches the Patient Laboratory Request page and every report sheet alike. A header
    /// field missing here, the version badge, is not a letterhead line and keeps the text the sheet was built with.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> LetterheadKeys = new Dictionary<string, string>
    {
        ["header.municipality"] = "letterhead.municipality",
        ["header.office"] = "letterhead.office",
        ["header.clinic"] = "letterhead.clinic",
        ["header.address"] = "letterhead.address",
        ["header.email"] = "letterhead.email",
        ["header.accreditation"] = "letterhead.accreditation"
    };

    private static void SeedValues(ReportDocument document, LabEntryRecord entry,
        IReadOnlyDictionary<string, string>? letterhead)
    {
        foreach (var field in All) document.BuiltInValues[field.Key] = BaseValue(field, entry, letterhead);
    }

    /// <summary>
    /// The value one field carries before any hand edit: the line this workstation renamed, when the field is a
    /// header line and the vendor chose one for it, and otherwise the text the field was built with.
    /// </summary>
    private static string BaseValue(ReportFieldDescriptor field, LabEntryRecord entry,
        IReadOnlyDictionary<string, string>? letterhead)
    {
        if (letterhead is not null && LetterheadKeys.TryGetValue(field.Key, out var line)
            && letterhead.TryGetValue(line, out var renamed) && !string.IsNullOrWhiteSpace(renamed)) return renamed;
        return field.Base(entry);
    }

    /// <summary>A document that carries the saved values of one laboratory request and nothing else.</summary>
    public static ReportDocument CreateBase(LabEntryRecord entry,
        IReadOnlyDictionary<string, string>? letterhead = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var document = new ReportDocument { TemplateId = entry.LaboratoryCode, RecordId = entry.EntryId };
        SeedValues(document, entry, letterhead);
        document.Signatories.Pathologist = SignatoryName(entry, LabSignatory.Pathologist);
        document.Signatories.Examiner = SignatoryName(entry, LabSignatory.Examiner);
        document.Signatories.IncludeValidator = true;
        foreach (var row in entry.Results ?? []) document.TableRows.Add(ReportTableRow.FromRow(row));
        return document;
    }

    /// <summary>
    /// Refreshes the saved values of a document after the laboratory request changed, keeping the edits a
    /// user made. Rows the user already edited are left alone.
    /// </summary>
    public static void RefreshBase(ReportDocument document, LabEntryRecord entry, bool replaceRows,
        IReadOnlyDictionary<string, string>? letterhead = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(entry);
        SeedValues(document, entry, letterhead);
        document.TemplateId = entry.LaboratoryCode;
        document.RecordId = entry.EntryId;
        if (!document.HasOverride(SignatoryKey(LabSignatory.Pathologist, "name")))
            document.Signatories.Pathologist = SignatoryName(entry, LabSignatory.Pathologist);
        if (!document.HasOverride(SignatoryKey(LabSignatory.Examiner, "name")))
            document.Signatories.Examiner = SignatoryName(entry, LabSignatory.Examiner);
        if (!replaceRows) return;
        document.TableRows.Clear();
        foreach (var row in entry.Results ?? []) document.TableRows.Add(ReportTableRow.FromRow(row));
    }

    public static string SignatoryName(LabEntryRecord entry, string role)
    {
        if (role == LabSignatory.Pathologist) return LabSignatory.PathologistName;
        var signatory = SignatoryOf(entry, role);
        return signatory?.Name?.Trim() ?? string.Empty;
    }

    /// <summary>The credential suffix of a signatory, empty when the account does not carry one.</summary>
    public static string SignatoryCredentials(LabEntryRecord entry, string role)
    {
        if (role == LabSignatory.Pathologist) return string.Empty;
        var signatory = SignatoryOf(entry, role);
        if (signatory is null) return string.Empty;
        var name = signatory.Name?.Trim() ?? string.Empty;
        if (signatory.UserRoleName != AccountRoles.Mls || name.Length == 0) return string.Empty;
        if (Regex.IsMatch(name, @"(?:^|[\s,])RMT$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return string.Empty;
        return "RMT";
    }

    public static string SignatoryLicense(LabEntryRecord entry, string role)
    {
        if (role == LabSignatory.Pathologist) return "0057095";
        var signatory = SignatoryOf(entry, role);
        if (signatory is null || signatory.UserId is null) return string.Empty;
        return signatory.PrcLicenseNumber.Trim();
    }

    private static LabSignatory? SignatoryOf(LabEntryRecord entry, string role) =>
        entry.Signatories?.FirstOrDefault(signatory => signatory.Role == role);

    private static string RemarksText(LabEntryRecord entry)
    {
        var remarks = entry.Results?.FirstOrDefault(row => LaboratoryCategory.IsRemarks(row.Test));
        return remarks?.Result ?? string.Empty;
    }

    public static string AgeAndSex(LabEntryRecord entry)
    {
        if (entry.DateOfBirth == default || entry.DateTimeReceived == default || entry.DateOfBirth.Date > entry.DateTimeReceived.Date)
            return entry.Sex;
        var birthday = entry.DateOfBirth.Date;
        var collected = entry.DateTimeReceived.Date;
        var months = (collected.Year - birthday.Year) * 12 + collected.Month - birthday.Month;
        if (collected.Day < birthday.Day) months--;
        // An infant under one year old is reported in months instead of "0".
        var age = months < 12
            ? months + (months == 1 ? " month" : " months")
            : (months / 12).ToString(CultureInfo.InvariantCulture);
        return age + " / " + entry.Sex;
    }

    public static string Timestamp(DateTime timestamp) => timestamp.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
