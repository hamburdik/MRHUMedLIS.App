using System.Globalization;
using MSHCMedLIS.App.Models;

namespace MSHCMedLIS.App.Services;

public static class LabReportFiles
{
    public static async Task<string?> SaveNewPdfAsync(string root, DateTime saveDate, string fileName,
        Func<string, Task<bool>> export, Func<bool> isExpired)
    {
        if (isExpired()) return null;
        var path = SuggestPdfPath(root, saveDate, fileName);
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".pdf-{Guid.NewGuid():N}.tmp");
        // Reserve only our temporary output. Native printing never receives an existing PDF path.
        using (new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            if (isExpired()) return null;
            var generated = await export(temporary);
            if (isExpired()) return null;
            if (!generated || !File.Exists(temporary) || new FileInfo(temporary).Length == 0)
                throw new IOException("The PDF was not generated. Check the configured folder and try again.");
            while (true)
            {
                if (isExpired()) return null;
                try
                {
                    // The final move, not the name suggestion, is the no-overwrite guarantee.
                    File.Move(temporary, path, overwrite: false);
                    return path;
                }
                catch (IOException) when (File.Exists(path) || Directory.Exists(path))
                {
                    path = SuggestPdfPath(root, saveDate, fileName);
                }
            }
        }
        finally { File.Delete(temporary); }
    }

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

    /// <summary>
    /// Reports whether a PDF for this report already exists anywhere under the configured folder.
    /// Any failure to read the folder is treated as "not found" so the caller keeps asking.
    /// </summary>
    public static bool HasPdfFor(string root, string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        try
        {
            if (!Directory.Exists(root)) return false;
            foreach (var path in Directory.EnumerateFiles(root, "*.pdf", SearchOption.AllDirectories))
            {
                if (MatchesBaseName(Path.GetFileNameWithoutExtension(path), fileName)) return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        return false;
    }

    private static bool MatchesBaseName(string pdfName, string fileName)
    {
        if (pdfName.Equals(fileName, StringComparison.OrdinalIgnoreCase)) return true;
        if (!pdfName.StartsWith(fileName + " (", StringComparison.OrdinalIgnoreCase) || !pdfName.EndsWith(')')) return false;
        var sequence = pdfName[(fileName.Length + 2)..^1];
        return sequence.Length > 0 && sequence.All(char.IsDigit);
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
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
        }
    }
}
