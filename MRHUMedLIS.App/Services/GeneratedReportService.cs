using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;

namespace MRHUMedLIS.App.Services;

public static class GeneratedReportService
{
    private const string TemplateFileName = "GENERATED REPORTS.xlsx";
    private static readonly XNamespace Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    private enum TestGroup
    {
        Cbc,
        Hemoglobin,
        BloodTyping,
        HbsAg,
        Syphilis,
        Hiv,
        Urinalysis,
        Fecalysis,
        Dengue,
        Typhidot,
        Malaria,
        Chemistry
    }

    private sealed class GroupRows
    {
        public int Total { get; init; }
        public int Male { get; init; }
        public int Female { get; init; }
        public int Pregnant { get; init; }
        public int RepeatedTotal { get; init; }
        public int Reactive { get; init; }
        public int ReactiveMale { get; init; }
        public int ReactiveFemale { get; init; }
        public int ReactivePregnant { get; init; }
    }

    private static readonly IReadOnlyDictionary<TestGroup, GroupRows> ReportRows = new Dictionary<TestGroup, GroupRows>
    {
        [TestGroup.Cbc] = new() { Total = 7, Male = 8, Female = 9, Pregnant = 10 },
        [TestGroup.Hemoglobin] = new() { Total = 11, Male = 12, Female = 13, Pregnant = 14 },
        [TestGroup.BloodTyping] = new() { Total = 15, Male = 16, Female = 17, Pregnant = 18 },
        [TestGroup.HbsAg] = new() { Total = 19, Male = 20, Female = 21, Pregnant = 22, RepeatedTotal = 23, Reactive = 24, ReactiveMale = 25, ReactiveFemale = 26, ReactivePregnant = 27 },
        [TestGroup.Syphilis] = new() { Total = 28, Male = 29, Female = 30, Pregnant = 31, RepeatedTotal = 32, Reactive = 33, ReactiveMale = 34, ReactiveFemale = 35, ReactivePregnant = 36 },
        [TestGroup.Hiv] = new() { Total = 37, Male = 38, Female = 39, Pregnant = 40, RepeatedTotal = 41, Reactive = 42, ReactiveMale = 43, ReactiveFemale = 44, ReactivePregnant = 45 },
        [TestGroup.Urinalysis] = new() { Total = 46, Male = 47, Female = 48, Pregnant = 49 },
        [TestGroup.Fecalysis] = new() { Total = 50, Male = 51, Female = 52 },
        [TestGroup.Dengue] = new() { Total = 53, Male = 54, Female = 55, RepeatedTotal = 56, Reactive = 57, ReactiveMale = 58, ReactiveFemale = 59 },
        [TestGroup.Typhidot] = new() { Total = 60, Male = 61, Female = 62, RepeatedTotal = 63, Reactive = 64, ReactiveMale = 65, ReactiveFemale = 66 },
        [TestGroup.Malaria] = new() { Total = 67, Male = 68, Female = 69, RepeatedTotal = 70, Reactive = 71, ReactiveMale = 72, ReactiveFemale = 73 },
        [TestGroup.Chemistry] = new() { Total = 74, Male = 75, Female = 76 }
    };

    private sealed class ReportEntry
    {
        public required long Id { get; init; }
        public required DateTime BirthDate { get; init; }
        public required DateTime Received { get; init; }
        public required string Sex { get; init; }
        public required string PregnancyStatus { get; init; }
        public required string LaboratoryCode { get; init; }
        public List<(string Test, string Result)> Results { get; } = [];
    }

    /// <summary>Writes the annual workbook and returns the entry ids skipped for an unusable date.</summary>
    public static async Task<IReadOnlyList<long>> ExportAsync(int actorId, int year, string destination)
    {
        if (year is < 1900 or > 9999) throw new ArgumentOutOfRangeException(nameof(year), "Select a report year from 1900 through 9999.");
        using var connection = new SqliteConnection(AppConfig.ConnectionString);
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizeSettingsAsync(connection, transaction, actorId);
        var target = ValidateDestination(destination);
        var template = Path.Combine(AppContext.BaseDirectory, "Assets", TemplateFileName);
        if (!File.Exists(template)) throw new FileNotFoundException("The generated report template was not found.", template);
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, ".mrhu-generated-report-" + Guid.NewGuid().ToString("N") + ".tmp");
        var ownsTemporary = false;
        var published = false;
        try
        {
            var (counts, invalid) = await ReadCountsAsync(connection, transaction, year);
            File.Copy(template, temporary, overwrite: false);
            ownsTemporary = true;
            WriteCounts(temporary, counts);
            File.Move(temporary, target, overwrite: false);
            ownsTemporary = false;
            published = true;
            // One unusable date row must not cost the laboratory its whole annual filing, so the skips are
            // counted and named in the audit trail instead of aborting the export.
            var skipped = invalid.Count == 0 ? string.Empty
                : $" • {invalid.Count} entries skipped for an invalid birth or collection date: "
                + string.Join(", ", invalid.Take(25)) + (invalid.Count > 25 ? " …" : string.Empty);
            await AuditService.RecordAsync(connection, transaction, actorId, "GeneratedReportExported",
                details: $"Report year: {year}{skipped}");
            await transaction.CommitAsync();
            return invalid;
        }
        catch (Exception error)
        {
            try
            {
                if (published) File.Delete(target);
                if (ownsTemporary) File.Delete(temporary);
            }
            catch (Exception cleanup)
            {
                throw new AggregateException("Report export failed and its newly created file could not be removed. No success was recorded.", error, cleanup);
            }
            throw;
        }
    }

    private static async Task<(long[,,] Counts, List<long> Invalid)> ReadCountsAsync(
        SqliteConnection connection, SqliteTransaction transaction, int year)
    {
        var counts = new long[77, 12, 3];
        var invalid = new List<long>();
        using var command = new SqliteCommand("""
            SELECT r.EntryId, r.DateOfBirth, r.DateTimeReceived, r.Sex, r.PregnancyStatus, r.LaboratoryCode,
                t.Test, t.Result
            FROM laboratoryrequest AS r
            INNER JOIN LaboratoryRequestResult AS t ON t.EntryId = r.EntryId
            WHERE r.DateTimeReleased IS NOT NULL AND substr(r.DateTimeReceived, 1, 4) = @year
            ORDER BY r.EntryId, t.RowNumber;
            """, connection, transaction);
        command.Parameters.Add("@year", SqliteType.Text).Value = year.ToString("0000", CultureInfo.InvariantCulture);
        ReportEntry? current = null;
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var id = reader.GetInt64(0);
            if (current is null || current.Id != id)
            {
                if (current is not null) AddEntry(counts, invalid, current);
                current = new ReportEntry
                {
                    Id = id,
                    BirthDate = ReadDate(reader, 1),
                    Received = ReadDate(reader, 2),
                    Sex = reader.GetString(3),
                    PregnancyStatus = reader.GetString(4),
                    LaboratoryCode = reader.GetString(5)
                };
            }
            current.Results.Add((reader.GetString(6), reader.GetString(7)));
        }
        if (current is not null) AddEntry(counts, invalid, current);
        return (counts, invalid);
    }

    // Request dates are NOT NULL text, so an unparseable value becomes default and AddEntry skips that entry.
    private static DateTime ReadDate(SqliteDataReader reader, int ordinal) =>
        DateTime.TryParse(reader.GetString(ordinal), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)
            ? value : default;

    private static void AddEntry(long[,,] counts, List<long> invalid, ReportEntry entry)
    {
        if (entry.BirthDate == default || entry.Received == default || entry.BirthDate.Date > entry.Received.Date)
        {
            invalid.Add(entry.Id);
            return;
        }
        var age = entry.Received.Year - entry.BirthDate.Year;
        if (entry.BirthDate.Date.AddYears(age) > entry.Received.Date) age--;
        var ageColumn = age <= 11 ? 0 : age <= 17 ? 1 : 2;
        var month = entry.Received.Month - 1;
        var performed = new HashSet<TestGroup>();
        var reactive = new HashSet<TestGroup>();
        foreach (var (test, result) in entry.Results)
        {
            if (string.IsNullOrWhiteSpace(result)) continue;
            if (Classify(entry.LaboratoryCode, test) is not { } group) continue;
            performed.Add(group);
            if (result.Trim().Equals("REACTIVE", StringComparison.OrdinalIgnoreCase)) reactive.Add(group);
        }
        foreach (var group in performed)
        {
            var rows = ReportRows[group];
            Increment(counts, rows.Total, month, ageColumn);
            if (rows.RepeatedTotal > 0) Increment(counts, rows.RepeatedTotal, month, ageColumn);
            if (entry.Sex == "Male" && rows.Male > 0) Increment(counts, rows.Male, month, ageColumn);
            if (entry.Sex == "Female" && rows.Female > 0) Increment(counts, rows.Female, month, ageColumn);
            if (entry.PregnancyStatus == "Pregnant" && rows.Pregnant > 0) Increment(counts, rows.Pregnant, month, ageColumn);
            if (!reactive.Contains(group)) continue;
            if (rows.Reactive > 0) Increment(counts, rows.Reactive, month, ageColumn);
            if (entry.Sex == "Male" && rows.ReactiveMale > 0) Increment(counts, rows.ReactiveMale, month, ageColumn);
            if (entry.Sex == "Female" && rows.ReactiveFemale > 0) Increment(counts, rows.ReactiveFemale, month, ageColumn);
            if (entry.PregnancyStatus == "Pregnant" && rows.ReactivePregnant > 0) Increment(counts, rows.ReactivePregnant, month, ageColumn);
        }
    }

    private static TestGroup? Classify(string laboratoryCode, string test)
    {
        var name = test.Trim().ToUpperInvariant();
        if (name == "HEMOGLOBIN") return TestGroup.Hemoglobin;
        if (name == "BLOOD TYPE") return TestGroup.BloodTyping;
        if (name is "HBSAG" or "HBSAG (HEPATITIS B SURFACE ANTIGEN)") return TestGroup.HbsAg;
        if (name is "RAPID SYPHILIS TEST" or "RAPID SYPHILISIS TEST") return TestGroup.Syphilis;
        if (name == "HIV 1/2") return TestGroup.Hiv;
        if (name.StartsWith("DENGUE ", StringComparison.Ordinal)) return TestGroup.Dengue;
        if (name == "TYPHIDOT") return TestGroup.Typhidot;
        if (name == "RAPID MALARIA TEST") return TestGroup.Malaria;
        if (name == "RANDOM BLOOD GLUCOSE") return TestGroup.Chemistry;
        if (name == "REMARKS") return null;
        return laboratoryCode switch
        {
            "LABHEMA" => TestGroup.Cbc,
            "LABCLCH" => TestGroup.Chemistry,
            "LABURIA" => TestGroup.Urinalysis,
            "LABSTOE" => TestGroup.Fecalysis,
            "LABMAHP" => TestGroup.Urinalysis,
            _ => null
        };
    }

    private static void Increment(long[,,] counts, int row, int month, int ageColumn) => counts[row, month, ageColumn]++;

    private static void WriteCounts(string path, long[,,] counts)
    {
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
            {
                var entry = archive.GetEntry("xl/worksheets/sheet1.xml")
                    ?? throw new InvalidDataException("The generated report template is missing its Regular Patients worksheet.");
                var document = ReadXml(entry);
                var cells = document.Descendants(Spreadsheet + "c").ToDictionary(cell => (string)cell.Attribute("r")!, StringComparer.Ordinal);
                for (var row = 7; row <= 76; row++)
                    for (var month = 0; month < 12; month++)
                        for (var age = 0; age < 3; age++)
                            SetNumber(cells, ColumnName(2 + month * 3 + age) + row, counts[row, month, age], preserveFormula: false);
                for (var row = 7; row <= 76; row++)
                {
                    SetFormulaTotal(cells, "AL" + row, Enumerable.Range(0, 36).Sum(index => counts[row, index / 3, index % 3]));
                    SetFormulaTotal(cells, "AM" + row, Enumerable.Range(0, 12).Sum(month => counts[row, month, 0]));
                    SetFormulaTotal(cells, "AN" + row, Enumerable.Range(0, 12).Sum(month => counts[row, month, 1]));
                    SetFormulaTotal(cells, "AO" + row, Enumerable.Range(0, 12).Sum(month => counts[row, month, 2]));
                }
                SaveXml(entry, document);
            }
            stream.Flush(flushToDisk: true);
        }
    }

    private static XDocument ReadXml(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader);
    }

    private static void SaveXml(ZipArchiveEntry entry, XDocument document)
    {
        using var stream = entry.Open();
        stream.SetLength(0);
        using var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), CloseOutput = false });
        document.Save(writer);
    }

    private static void SetFormulaTotal(IReadOnlyDictionary<string, XElement> cells, string address, long value)
    {
        if (!cells.TryGetValue(address, out var cell) || cell.Element(Spreadsheet + "f") is null) return;
        SetNumber(cells, address, value, preserveFormula: true);
    }

    private static void SetNumber(IReadOnlyDictionary<string, XElement> cells, string address, long value, bool preserveFormula)
    {
        if (!cells.TryGetValue(address, out var cell)) throw new InvalidDataException($"The generated report template is missing cell {address}.");
        if (!preserveFormula && cell.Element(Spreadsheet + "f") is not null)
            throw new InvalidDataException($"The generated report template has an unexpected formula in data cell {address}.");
        cell.Attribute("t")?.Remove();
        cell.Element(Spreadsheet + "is")?.Remove();
        var number = cell.Element(Spreadsheet + "v");
        if (number is null) cell.Add(new XElement(Spreadsheet + "v", value.ToString(CultureInfo.InvariantCulture)));
        else number.Value = value.ToString(CultureInfo.InvariantCulture);
    }

    private static string ColumnName(int index)
    {
        var name = "";
        while (index > 0) { index--; name = (char)('A' + index % 26) + name; index /= 26; }
        return name;
    }

    private static string ValidateDestination(string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var fullPath = Path.GetFullPath(destination);
        if (!string.Equals(Path.GetExtension(fullPath), ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a file with the .xlsx extension.", nameof(destination));
        var directory = Path.GetDirectoryName(fullPath)!;
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("The export destination directory must already exist.");
        if (File.Exists(fullPath) || Directory.Exists(fullPath)) throw new IOException("The export destination already exists; it will not be overwritten.");
        return fullPath;
    }
}
