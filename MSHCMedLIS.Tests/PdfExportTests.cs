using MSHCMedLIS.App.Models;
using MSHCMedLIS.App.Services;

public static class PdfExportTests
{
    public static void FileNames()
    {
        var cases = new (string Last, string First, string Middle, string Code, string Expected)[]
        {
            ("Ehidio", "Edwin", "Perez", "LABASSS", "Ehidio,Edwin,P._ACID-FAST STAINING FOR SKIN SLIT SMEAR"),
            ("Ehidio", "Edwin", "", "LABASSS", "Ehidio,Edwin_ACID-FAST STAINING FOR SKIN SLIT SMEAR"),
            (" de la Cruz ", " Ana ", " beatriz ", "LABURIA", "de la Cruz,Ana,B._URINALYSIS"),
            ("Dela/Cruz:", "Ana*?", " ", "LABHEMA", "DelaCruz,Ana_HEMATOLOGY"),
            ("Ehidio", "Edwin", "P.", "LABIMSER", "Ehidio,Edwin,P._RAPID SYPHILIS"),
            ("", "Edwin", "Perez", "LABCLCH", "Edwin,P._CLINICAL CHEMISTRY"),
            ("Ehidio", "", "", "LABSTOE", "Ehidio_FECALYSIS"),
            ("", "", "", "UNKNOWN", "Saved full name_Legacy Laboratory Request")
        };
        foreach (var item in cases)
        {
            var entry = new LabEntryRecord
            {
                LastName = item.Last, FirstName = item.First, MiddleName = item.Middle,
                LaboratoryCode = item.Code, PatientName = "Saved full name"
            };
            Equal(item.Expected, LabReportFiles.PdfBaseName(entry), $"Filename for {item.Code}, middle '{item.Middle}'");
        }
    }

    public static void Layout()
    {
        var html = LabReportHtml.Build(new LabEntryRecord
        {
            PatientName = "Synthetic PDF margin patient", LaboratoryCode = "LABASSS",
            DateOfBirth = new DateTime(1990, 1, 1), DateTimeReceived = new DateTime(2026, 10, 28)
        });
        Check(html.Contains("@page { size: 8.5in 13in; margin: 8mm 8mm 6mm; }", StringComparison.Ordinal),
            "Printed page must have matching 8 mm top/left/right margins and retain the 6 mm bottom margin.");
        Check(html.Contains("padding: 8mm 8mm 6mm;", StringComparison.Ordinal),
            "On-screen preview must use the same top/left/right spacing as the printed page.");
    }

    public static void DuplicatePaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "MSHCPdfNames_" + Guid.NewGuid().ToString("N"));
        try
        {
            var entry = new LabEntryRecord { LastName = "Ehidio", FirstName = "Edwin", MiddleName = "Perez", LaboratoryCode = "LABASSS" };
            var first = LabReportFiles.SuggestPdfPath(root, new DateTime(2026, 10, 28), LabReportFiles.PdfBaseName(entry));
            Equal(Path.Combine(root, "October 2026", "10282026", "Ehidio,Edwin,P._ACID-FAST STAINING FOR SKIN SLIT SMEAR.pdf"), first, "Dated PDF path");
            File.WriteAllText(first, "Synthetic existing PDF sentinel");
            var second = LabReportFiles.SuggestPdfPath(root, new DateTime(2026, 10, 28), LabReportFiles.PdfBaseName(entry));
            Equal(Path.Combine(root, "October 2026", "10282026", "Ehidio,Edwin,P._ACID-FAST STAINING FOR SKIN SLIT SMEAR (2).pdf"), second, "Duplicate PDF name");
            Equal("Synthetic existing PDF sentinel", File.ReadAllText(first), "Existing PDF remains untouched");
            Check(!File.Exists(second), "Suggesting a filename must not create an empty PDF.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void Equal(string expected, string actual, string message) =>
        Check(expected == actual, $"{message}: expected '{expected}', actual '{actual}'.");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
