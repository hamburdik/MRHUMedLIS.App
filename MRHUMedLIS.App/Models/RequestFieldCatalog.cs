namespace MRHUMedLIS.App.Models;

/// <summary>
/// Every fixed wording the Patient Laboratory Request page prints, named once so the super.admin manager, the page
/// itself and the stored overrides agree on the same keys. A key is stable on purpose: renaming what a clinic calls
/// a field must not depend on how the page happens to be laid out in a later build.
/// </summary>
public static class RequestFieldCatalog
{
    /// <summary>The longest wording the page is designed to hold, which is the longest note on it.</summary>
    public const int MaxWordingLength = 260;

    /// <summary>Settings namespace of these wordings, so resetting the page cannot reach the application wording.</summary>
    public const string StoragePrefix = "patient_request_field.";

    public const string LetterheadGroup = "letterhead";
    public const string PageGroup = "page";
    public const string BandGroup = "bands";
    public const string PatientGroup = "patient";
    public const string RequestGroup = "request";
    public const string NoteGroup = "notes";

    public static readonly IReadOnlyList<(string Key, string Title)> Groups =
    ((string Key, string Title)[])[
        (LetterheadGroup, "Letterhead of the page"),
        (PageGroup, "Name of the page"),
        (BandGroup, "Section headings"),
        (PatientGroup, "Patient information fields"),
        (RequestGroup, "Request and test rows"),
        (NoteGroup, "Guidance notes")
    ];

    public static readonly IReadOnlyList<WordingDescriptor> All =
    (WordingDescriptor[])[
        new("letterhead.municipality", LetterheadGroup, "Municipality line", "Municipality of Malungon"),
        new("letterhead.office", LetterheadGroup, "Office line", "Municipal Health Office"),
        new("letterhead.clinic", LetterheadGroup, "Laboratory name", "MALUNGON RHU CLINICAL LABORATORY"),
        new("letterhead.address", LetterheadGroup, "Address line", "Imelda St., Poblacion, Malungon, Sarangani Province"),
        new("letterhead.email", LetterheadGroup, "Email line", "malungon.mho@gmail.com"),
        new("letterhead.accreditation", LetterheadGroup, "Accreditation line", "DOH Accredited (License No. 12-0016-22-PCF-1)"),
        new("page.title", PageGroup, "Request tab name", "Patient Laboratory Request"),
        new("band.laboratoryType", BandGroup, "Laboratory type heading", "LABORATORY TYPE (select one or more)"),
        new("band.patientInformation", BandGroup, "Patient information heading", "PATIENT INFORMATION"),
        new("band.patientId", BandGroup, "Patient ID heading", "PATIENT ID (auto generated)"),
        new("band.requestDetails", BandGroup, "Date and time collected heading", "DATE AND TIME SAMPLE COLLECTED"),
        new("band.requestingPhysician", BandGroup, "Requesting physician heading", "REQUESTING PHYSICIAN"),
        new("field.firstName", PatientGroup, "First name", "First Name"),
        new("field.lastName", PatientGroup, "Last name", "Last Name"),
        new("field.middleName", PatientGroup, "Middle name", "Middle Name (optional)"),
        new("field.suffix", PatientGroup, "Suffix", "Suffix"),
        new("field.address", PatientGroup, "Patient address", "Patient Address (Lot, Block, Street / Sitio)"),
        new("field.barangay", PatientGroup, "Barangay", "Barangay"),
        new("field.municipality", PatientGroup, "Municipality", "Municipality with Province"),
        new("field.dateOfBirth", PatientGroup, "Date of birth", "Date of Birth"),
        new("field.age", PatientGroup, "Age", "Age"),
        new("field.gender", PatientGroup, "Gender", "Gender"),
        new("field.pregnancy", PatientGroup, "Pregnancy status", "Pregnancy Status (optional)"),
        new("field.civilStatus", PatientGroup, "Civil status", "Civil Status"),
        new("field.received", RequestGroup, "Date and time received", "Date & time received *"),
        new("field.editRows", RequestGroup, "Laboratory section chooser", "Select to Edit Type Rows"),
        new("field.specimen", RequestGroup, "Collected specimen type", "Collected Specimen Type (Saved for this Laboratory Request)"),
        new("field.resultsToggle", RequestGroup, "Test rows switch", "Display Selected Laboratory Section"),
        new("column.test", RequestGroup, "Test column heading", "TEST DESCRIPTION"),
        new("column.result", RequestGroup, "Result column heading", "LABORATORY RESULT"),
        new("column.reference", RequestGroup, "Reference column heading", "LABORATORY REFERENCE RANGE"),
        new("note.required", NoteGroup, "Required fields note", "* Required fields. Your account ID is recorded automatically."),
        new("note.patientId", NoteGroup, "Tentative number note", "Tentative Number; The Final Unique ID is assigned on Submit Entry."),
        new("note.received", NoteGroup, "Received date note",
            "The received date and time can be edited before submitting. Choose the Specimen Type of each laboratory request under \"Edit test rows for\". " +
            "The released date and time are set later under Laboratory Entries with Save Edit Released Date/Time."),
        new("note.noLaboratory", NoteGroup, "Empty laboratory notice", "Select at least one laboratory request above to enter its test rows."),
        new("note.footer", NoteGroup, "Draft page notice",
            "Draft request and findings only. This page does not issue professional signatures or authorize electronic sign-out.")
    ];

    /// <summary>The page's wordings as the shared wording engine sees them: its own namespace and its own length limit.</summary>
    public static WordingSet Set { get; } = new(StoragePrefix, "request page field", MaxWordingLength, Groups, All);

    public static IEnumerable<WordingDescriptor> InGroup(string group) => Set.InGroup(group);

    public static string GroupTitle(string group) => Set.GroupTitle(group);

    public static WordingDescriptor? Find(string key) => Set.Find(key);

    /// <summary>The wording the page was built with, which is also what a field prints once its override is removed.</summary>
    public static string Designed(string key) => Set.Designed(key);

    /// <summary>What the manager calls a field, so a result line and an audit entry name it alike.</summary>
    public static string Row(string key) => Set.Row(key);

    /// <summary>The wording one field prints: the stored override when the page carries one, otherwise the designed wording.</summary>
    public static string Effective(string key, IReadOnlyDictionary<string, string> stored) => Set.Effective(key, stored);

    /// <summary>The typed wording without the padding around it. Blank stands for the designed wording.</summary>
    public static string Normalize(string? value) => WordingSet.Normalize(value);

    /// <summary>Why a typed wording cannot be stored, or null when it can.</summary>
    public static string? Validate(string key, string? value) => Set.Validate(key, value);
}
