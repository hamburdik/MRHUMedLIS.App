using System.Collections.ObjectModel;
using System.Text.RegularExpressions;

namespace MRHUMedLIS.App.Models;

public sealed record LaboratoryCategory(string Code, string Name, string TemplateFile)
{
    public static IReadOnlyList<LaboratoryCategory> All { get; } = Array.AsReadOnly(new[]
    {
        new LaboratoryCategory("LABCLCH", "CLINICAL CHEMISTRY", "CLINICAL CHEMISTRY.xlsx"),
        new LaboratoryCategory("LABIMSER", "IMMUNOSEROLOGY", "IMMUNOSEROLOGY.xlsx"),
        new LaboratoryCategory("LABMAHP", "MATERNAL HEALTH PROGRAM", "HEMOGLOBIN.xlsx / IMMUNOSEROLOGY.xlsx / CLINICAL CHEMISTRY.xlsx / URINALYSIS.xlsx"),
        new LaboratoryCategory("LABCODP", "COMMUNICABLE DISEASE PROGRAM", "IMMUNOSEROLOGY.xlsx"),
        new LaboratoryCategory("LABHEMA", "HEMATOLOGY", "HEMATOLOGY.xlsx"),
        new LaboratoryCategory("LABASSS", "ACID-FAST STAINING FOR SKIN SLIT SMEAR", "ACID-FAST STAINING FOR SKIN SLIT SMEAR.xlsx"),
        new LaboratoryCategory("LABSTOE", "FECALYSIS", "FECALYSIS.xlsx"),
        new LaboratoryCategory("LABURIA", "URINALYSIS", "URINALYSIS.xlsx"),
        new LaboratoryCategory("LABGRAM", "GRAM STAIN", "GRAM STAIN.xlsx"),
        new LaboratoryCategory("LABHGB", "HEMOGLOBIN", "HEMOGLOBIN.xlsx")
    });

    public static IReadOnlyList<LaboratoryCategory> EntryOptions { get; } = Array.AsReadOnly(
        All.Where(category => category.Code is not ("LABMAHP" or "LABCODP" or "LABHGB")).ToArray());

    public static readonly IReadOnlyList<string> SkinSlitSmearDescriptions =
        (string[])["Borderline Leprosy", "Borderline Lepromatous Leprosy", "Lepromatous Leprosy"];
    public static readonly IReadOnlyList<string> SkinSlitSmearResults = (string[])["POSITIVE FOR ACID FAST BACILLI", "NEGATIVE FOR ACID FAST BACILLI"];
    public static readonly IReadOnlyList<string> AfbFieldChoices = (string[])["1 field", "10 fields", "100 fields", "no bacilli in 100 fields"];

    public static bool HasBoldRemarks(string code, string test) =>
        code is "LABGRAM" or "LABCLCH" or "LABHEMA" or "LABHGB" or "LABURIA" && IsRemarks(test);

    // The free-text annotation line every panel ends with; it is never counted as a performed test.
    public const string RemarksTest = "REMARKS";
    public static bool IsRemarks(string test) =>
        test.Trim().Equals(RemarksTest, StringComparison.OrdinalIgnoreCase);

    // The FECALYSIS lines whose unit arrives pre-filled from the paper form rather than chosen by the
    // operator, and the optional extra smear whose name they may rename.
    public const string AdditionalFecalSmearTest = "DIRECT FECAL SMEAR (additional)";
    public const string FecalOccultBloodTest = "FECAL OCCULT BLOOD";
    public const string FecalSmearUnit = "/lpf";

    public bool HasTwoColumns => Code is "LABHEMA" or "LABHGB" or "LABURIA";
    public string SheetName => Code switch
    {
        "LABCLCH" => "CHEM", "LABIMSER" or "LABCODP" => "SERO", "LABHEMA" => "HEMA",
        "LABHGB" => "HGB only", "LABURIA" => "UA", "LABSTOE" => "STOOL EXAM",
        "LABASSS" => "SSS", "LABGRAM" => "GRAM STAIN", _ => string.Empty
    };
    private readonly Lazy<LaboratoryWorkbook.Worksheet> _sheet = new(() => LaboratoryWorkbook.Read(TemplateFile).Sheet(Code switch
    {
        "LABCLCH" => "CHEM", "LABIMSER" or "LABCODP" => "SERO", "LABHEMA" => "HEMA", "LABHGB" => "HGB only",
        "LABURIA" => "UA", "LABSTOE" => "STOOL EXAM", "LABASSS" => "SSS", "LABGRAM" => "GRAM STAIN", _ => string.Empty
    }));
    public LaboratoryWorkbook.Worksheet Worksheet => _sheet.Value;

    public IReadOnlyList<LaboratoryField> Fields => Code switch
    {
        "LABCLCH" =>
        (LaboratoryField[])[
            new("Cholesterol", "B14", "A14", ["C14"]), new("Triglyceride", "B15", "A15", ["C15"]),
            new("HDL", "B16", "A16", ["C16", "C17"], FemaleCell: "B17"), new("LDL", "B18", "A18", ["C18"]),
            new("Fasting Blood Glucose", "B19", "A19", ["C19", "C20"]), new("Random Blood Glucose", "B21", "A21", ["C21"]),
            new("Creatinine", "B22", "A22", ["C22", "C23"], FemaleCell: "B23"), new("Uric Acid", "B24", "A24", ["C24", "C25"], FemaleCell: "B25"),
            new("BUN", "B26", "A26", ["C26", "C27"], FemaleCell: "B27"), new("REMARKS", "B28", "A28", [])
        ],
        "LABHEMA" or "LABHGB" =>
        (LaboratoryField[])[
            new("Hemoglobin", "B14", "A14", ["C14", "C15"], FemaleCell: "B15"),
            new("Erythrocyte count", "B16", "A16", ["C16"]), new("Leukocyte count", "B17", "A17", ["C17"]),
            new("Neutrophils", "B19", "A19", ["C19"], Section: "Leukocyte differential"),
            new("Segmenters", "B20", "A20", ["C20"], Section: "Leukocyte differential"),
            new("Stabs", "B21", "A21", ["C21"], Section: "Leukocyte differential"),
            new("Juveniles", "B22", "A22", ["C22"], Section: "Leukocyte differential"),
            new("Lymphocytes", "B23", "A23", ["C23"], Section: "Leukocyte differential"),
            new("Eosinophils", "B24", "A24", ["C24"], Section: "Leukocyte differential"),
            new("Monocytes", "B25", "A25", ["C25"], Section: "Leukocyte differential"),
            new("Basophils", "B26", "A26", ["C26"], Section: "Leukocyte differential"),
            new("Hematocrit", "E14", "D14", ["F14", "F15"], Column: 1, FemaleCell: "E15"),
            new("Platelet Count", "E16", "D16", ["F16"], Column: 1), new("MCV", "E17", "D17", ["F17"], Column: 1),
            new("MCH", "E18", "D18", ["F18"], Column: 1), new("MCHC", "E19", "D19", ["F19"], Column: 1),
            new("Blood Type", "E21", "D21", [], Column: 1), new("REMARKS", "E25", "D24", [], Column: 1)
        ],
        "LABURIA" =>
        (LaboratoryField[])[
            new("Color", "C13", "B13", [], Section: "Physical Examination"),
            new("Transparency", "C14", "A14", [], Section: "Physical Examination"),
            new("pH", "C15", "A15", [], Section: "Physical Examination"),
            new("Specific Gravity", "C16", "A16", [], Section: "Physical Examination"),
            new("Protein", "C19", "A19", [], Section: "Chemical Reaction"), new("Glucose", "C20", "A20", [], Section: "Chemical Reaction"),
            new("Hyaline", "C23", "A23", [], Section: "Cast"), new("Coarse Granular", "C24", "A24", [], Section: "Cast"),
            new("Fine Granular", "C25", "A25", [], Section: "Cast"),
            new("RBC", "C27", "A27", [], Unit: "/hpf"), new("Pus Cells", "C28", "A28", [], Unit: "/hpf"),
            // Mucus threads and epithelial cells follow pus cells in the left half's two blank rows.
            new("Mucus Threads", "C17", "A17", []), new("Epithelial Cells", "C26", "A26", []),
            new("Amorphous Urates", "F17", "E17", [], Section: "Crystals", Column: 1),
            new("Uric Acid", "F18", "E18", [], Section: "Crystals", Column: 1),
            new("Calcium Oxalates", "F19", "E19", [], Section: "Crystals", Column: 1),
            new("Triple Phosphates", "F20", "E20", [], Section: "Crystals", Column: 1),
            new("Ammonium Biurates", "F21", "E21", [], Section: "Crystals", Column: 1),
            new("Amorphous Phosphates", "F22", "E22", [], Section: "Crystals", Column: 1),
            new("Bacteria", "F24", "E24", [], Section: "Others", Column: 1),
            new("Yeast Cells", "F25", "E25", [], Section: "Others", Column: 1),
            new("Parasites", "F26", "E26", [], Section: "Others", Column: 1, DescriptionCell: "E15"),
            new("Oil Globules", "F27", "E27", [], Column: 1),
            new("PREGNANCY TEST", "E29", "E28", [], Column: 1),
            new("REMARKS", "F29", "E29", [], Column: 1)
        ],
        "LABSTOE" =>
        (LaboratoryField[])[
            new("Color", "C15", "A15", [], Section: "PHYSICAL EXAMINATION"),
            new("Consistency", "C16", "A16", [], Section: "PHYSICAL EXAMINATION"),
            new("DIRECT FECAL SMEAR", "C17", "A17", [], Unit: FecalSmearUnit),
            // The bundled stool examination form predates this assay, so it has no paper coordinate.
            new(FecalOccultBloodTest, "", "", [], Unit: FecalSmearUnit),
            new(AdditionalFecalSmearTest, "C18", "A17", [], Unit: FecalSmearUnit),
            new("CELL STRUCTURE", "C20", "A19", [], Unit: "/hpf", DescriptionCell: "C19"),
            new("REMARKS", "C21", "A21", [])
        ],
        "LABASSS" =>
        (LaboratoryField[])[
            new("ONGOING TREATMENT", "C13", "A13", []),
            new("RIGHT EARLOBE", "C16", "A16", [], DescriptionCell: "B16", AfbCell: "D16"),
            new("LEFT EARLOBE", "C17", "A17", [], DescriptionCell: "B17", AfbCell: "D17"),
            new("RIGHT FOREARM", "C18", "A18", [], DescriptionCell: "B18", AfbCell: "D18"),
            new("LEFT FOREARM", "C19", "A19", [], DescriptionCell: "B19", AfbCell: "D19"),
            new("RIGHT LEG", "C20", "A20", [], DescriptionCell: "B20", AfbCell: "D20"),
            new("LEFT LEG", "C21", "A21", [], DescriptionCell: "B21", AfbCell: "D21"),
            new("RESULT", "D22", "C22", []),
            new("REMARKS", "C23", "A23", [])
        ],
        "LABGRAM" => (LaboratoryField[])[new("RESULT", "B13", "A13", []), new("REMARKS", "B16", "A16", [])],
        "LABIMSER" =>
        (LaboratoryField[])[
            new("HBsAG", "D14", "A14", []), new("Rapid Syphilis Test", "D15", "A15", []),
            new("HIV 1/2", "D16", "A16", []), new("Dengue NS1 Antigen", "D17", "A17", []),
            new("Dengue IgG", "D18", "A18", []), new("Dengue IgM", "D19", "A19", []),
            new("Typhidot", "D20", "A20", []), new("Rapid Malaria Test", "D21", "A21", []),
            new("REMARKS", "D22", "A22", [])
        ],
        "LABCODP" => (LaboratoryField[])[new("HBsAg (Hepatitis B Surface Antigen)", "D14", "A14", []), new("HIV 1/2", "D16", "A16", []), new("Rapid Syphilis Test", "D17", "A17", []), new("REMARKS", "D18", "A18", [])],
        _ => []
    };

    public ObservableCollection<LabTestRow> CreateRows()
    {
        var rows = Code == "LABMAHP" ? MaternalHealthRows() : Fields.Select(CreateRow).ToList();
        // Maternal health borrows the urinalysis rows, so the panel that hosts them rather than their source
        // template decides how wide the stacked remarks boxes sit.
        foreach (var row in rows) row.IsHalfWidthTable = HasTwoColumns;
        return new ObservableCollection<LabTestRow>(rows);
    }

    private List<LabTestRow> MaternalHealthRows()
    {
        var rows = All.Single(category => category.Code == "LABHGB").CreateRows()
            .Where(row => row.Test == "Hemoglobin").ToList();
        // Historical maternal rows must not follow the revised entry-only serology panel.
        rows.AddRange(new LabTestRow[]
        {
            new() { Test = "HBsAg (Hepatitis B Surface Antigen)", ResultChoices = LaboratoryReferenceData.SerologyResults },
            new() { Test = "Blood Type", ResultChoices = LaboratoryReferenceData.BloodTypes },
            new() { Test = "Rapid Syphilis Test", ResultChoices = LaboratoryReferenceData.SerologyResults }
        });
        rows.AddRange(All.Single(category => category.Code == "LABCLCH").CreateRows()
            .Where(row => row.Test == "Random Blood Glucose"));
        rows.AddRange(All.Single(category => category.Code == "LABURIA").CreateRows());
        return rows;
    }

    public static LabTestRow CreateAdditionalFecalSmearRow() => new()
    {
        Section = "DIRECT FECAL SMEAR",
        Unit = FecalSmearUnit,
        ResultChoices = LaboratoryReferenceData.List("G", 22, 32),
        IsTestEditable = true,
        IsUnitEditable = true
    };

    public static LabTestRow CreateAdditionalSkinSlitSmearRow() => new()
    {
        IsTestEditable = true,
        IsSkinSlitSmearSite = true,
        HasDescription = true,
        HasAfbField = true,
        ResultChoices = LaboratoryReferenceData.List("C", 32, 47),
        DescriptionChoices = SkinSlitSmearDescriptions,
        AfbFieldChoices = AfbFieldChoices
    };

    private LabTestRow CreateRow(LaboratoryField field)
    {
        var references = field.ReferenceCells.Select(Worksheet.Cell).Where(text => text.Length > 0).ToArray();
        var male = references.FirstOrDefault(text => text.StartsWith("Male", StringComparison.OrdinalIgnoreCase));
        var female = references.FirstOrDefault(text => text.StartsWith("Female", StringComparison.OrdinalIgnoreCase));
        var common = Limits(references.FirstOrDefault() ?? string.Empty);
        var options = Choices(field);
        if (Code == "LABURIA" && field.Test is "pH" or "Specific Gravity") common = (options[0], options[^1]);
        var isSkinSlitSmearSite = Code == "LABASSS" && field.AfbCell is not null;
        var row = new LabTestRow
        {
            Test = field.Test, Section = field.Section, Unit = field.Unit, TemplateColumn = field.Column,
            IsBoldResult = HasBoldRemarks(Code, field.Test),
            IsTestEditable = isSkinSlitSmearSite || Code == "LABSTOE" && field.Test == AdditionalFecalSmearTest,
            IsRemovableRow = Code == "LABSTOE" && field.Test == FecalOccultBloodTest,
            IsSkinSlitSmearSite = isSkinSlitSmearSite,
            IsUnitEditable = Code == "LABSTOE" && field.Unit == FecalSmearUnit,
            IsRemarksStatement = IsRemarks(field.Test),
            ReferenceRange = string.Join("\n", references),
            MaleLimits = male is null && female is null ? common : Limits(male ?? string.Empty),
            FemaleLimits = male is null && female is null ? common : Limits(female ?? string.Empty),
            ResultChoices = options, HasDescription = field.DescriptionCell is not null, HasAfbField = field.AfbCell is not null,
            DescriptionChoices = DescriptionSuggestions(field),
            DescriptionHeader = Code == "LABURIA" ? "Remarks" : "Description / Cell Structure",
            AfbFieldChoices = field.AfbCell is null ? [] : AfbFieldChoices
        };
        row.ApplySex(string.Empty);
        return row;
    }

    private IReadOnlyList<string> DescriptionSuggestions(LaboratoryField field) => field.DescriptionCell switch
    {
        null => [],
        _ when Code == "LABASSS" => SkinSlitSmearDescriptions,
        // Urinalysis remarks lines record a free-text statement, so they get no fixed findings.
        _ when Code == "LABURIA" => [],
        _ => LaboratoryReferenceData.List("F", 22, 26)
    };

    private IReadOnlyList<string> Choices(LaboratoryField field)
    {
        if (field.Test == "Blood Type") return LaboratoryReferenceData.BloodTypes;
        // Serology results are reactive/nonreactive, but the remarks line stays free text.
        if (Code is "LABIMSER" or "LABCODP" && !IsRemarks(field.Test)) return LaboratoryReferenceData.SerologyResults;
        if (Code == "LABGRAM" && field.Test == "RESULT") return LaboratoryReferenceData.List("A", 32, 33);
        if (Code == "LABASSS") return field.Test == "RESULT" ? SkinSlitSmearResults
            : field.AfbCell is not null ? LaboratoryReferenceData.List("C", 32, 47) : [];
        if (Code == "LABSTOE") return field.Test switch
        {
            "Color" => LaboratoryReferenceData.List("D", 22, 26), "Consistency" => LaboratoryReferenceData.List("E", 22, 25),
            FecalOccultBloodTest => new[] { "POSITIVE", "NEGATIVE" },
            "DIRECT FECAL SMEAR" or AdditionalFecalSmearTest => LaboratoryReferenceData.List("G", 22, 32), "CELL STRUCTURE" => LaboratoryReferenceData.List("H", 22, 26), _ => []
        };
        if (Code != "LABURIA") return [];
        return field.Test switch
        {
            "Color" => LaboratoryReferenceData.List("A", 4, 10), "Transparency" => LaboratoryReferenceData.List("B", 4, 7),
            "Specific Gravity" => LaboratoryReferenceData.List("C", 4, 9), "pH" => LaboratoryReferenceData.List("D", 4, 8),
            "Protein" => LaboratoryReferenceData.List("E", 4, 9), "Glucose" => LaboratoryReferenceData.List("F", 4, 9),
            "Hyaline" => LaboratoryReferenceData.List("G", 4, 7), "Coarse Granular" => LaboratoryReferenceData.List("H", 4, 7), "Fine Granular" => LaboratoryReferenceData.List("I", 4, 7),
            "RBC" => LaboratoryReferenceData.List("A", 14, 19), "Pus Cells" => LaboratoryReferenceData.List("B", 14, 19),
            "Mucus Threads" => LaboratoryReferenceData.List("C", 14, 17), "Epithelial Cells" => LaboratoryReferenceData.List("D", 14, 17),
            "PREGNANCY TEST" => (string[])["POSITIVE", "NEGATIVE"],
            _ when field.Section == "Crystals" => LaboratoryReferenceData.List("E", 14, 17),
            _ when field.Section == "Others" => LaboratoryReferenceData.List("F", 14, 17), _ => []
        };
    }

    private static (string Lower, string Upper)? Limits(string reference)
    {
        var less = Regex.Match(reference, @"<\s*(\d+(?:\.\d+)?)");
        if (less.Success) return (string.Empty, "<" + less.Groups[1].Value);
        var range = Regex.Match(reference, @"(\d+(?:\.\d+)?)\s*-\s*(\d+(?:\.\d+)?)");
        return range.Success ? (range.Groups[1].Value, range.Groups[2].Value) : null;
    }
}

public sealed record LaboratoryField(string Test, string ResultCell, string LabelCell, string[] ReferenceCells,
    string Section = "", int Column = 0, string? FemaleCell = null, string Unit = "", string? DescriptionCell = null, string? AfbCell = null);
