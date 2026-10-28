using System.Globalization;
using MSHCMedLIS.App.Models;

namespace MSHCMedLIS.App.Services;

public static class LabReportFiles
{
    public static string PdfBaseName(LabEntryRecord entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var invalid = Path.GetInvalidFileNameChars();
        string Clean(string value) => string.Join(" ", new string(value.Where(c => !invalid.Contains(c)).ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('.', ' ');
        var last = Clean(entry.LastName);
        var first = Clean(entry.FirstName);
        var middle = Clean(entry.MiddleName);
        string[] names = last.Length + first.Length > 0
            ? [last, first, middle.Length > 0 ? $"{char.ToUpperInvariant(middle[0])}." : ""]
            : [Clean(entry.PatientName)];
        var patient = string.Join(",", names.Where(part => part.Length > 0));
        return string.Join("_", new[] { patient, Clean(entry.LaboratoryName) }.Where(part => part.Length > 0));
    }

    /// <summary>Creates the dated folder and returns the first unused PDF name in it; the file itself is not created.</summary>
    public static string SuggestPdfPath(string root, DateTime saveDate, string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (fileName is "." or ".." || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("This name cannot be used as a PDF filename.", nameof(fileName));

        var directory = Path.GetFullPath(Path.Combine(root,
            saveDate.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
            saveDate.ToString("MMddyyyy", CultureInfo.InvariantCulture)));
        Directory.CreateDirectory(directory);
        for (var number = 1; ; number++)
        {
            var path = Path.Combine(directory, (number == 1 ? fileName : $"{fileName} ({number})") + ".pdf");
            if (!File.Exists(path)) return path;
        }
    }
}
