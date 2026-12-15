using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace MRHUMedLIS.App.Models;

public sealed class LaboratoryWorkbook
{
    private static readonly XNamespace Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace SpreadsheetDrawing = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
    private static readonly XNamespace Drawing = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace OfficeMath = "http://schemas.openxmlformats.org/officeDocument/2006/math";
    private static readonly XNamespace Compatibility = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private readonly Dictionary<string, Worksheet> _sheets = new(StringComparer.Ordinal);

    public Worksheet Sheet(string name) => _sheets.TryGetValue(name, out var sheet)
        ? sheet : throw new InvalidDataException($"The workbook is missing the '{name}' worksheet.");

    public static LaboratoryWorkbook Read(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Read(stream);
    }

    internal static LaboratoryWorkbook Read(Stream stream)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        XDocument ReadXml(string part)
        {
            var entry = archive.GetEntry(part) ?? throw new InvalidDataException($"Missing workbook part: {part}.");
            using var input = entry.Open();
            using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 5_000_000 });
            return XDocument.Load(reader);
        }
        Dictionary<string, XElement> ReadRelationships(string part) => ReadXml(part).Root!
            .Elements(PackageRelationships + "Relationship")
            .ToDictionary(element => (string)element.Attribute("Id")!, StringComparer.Ordinal);

        var strings = archive.GetEntry("xl/sharedStrings.xml") is null ? [] : ReadXml("xl/sharedStrings.xml")
            .Root!.Elements(Spreadsheet + "si").Select(element => string.Concat(element.Descendants(Spreadsheet + "t").Select(text => text.Value))).ToArray();
        var relationships = ReadRelationships("xl/_rels/workbook.xml.rels");
        var styles = archive.GetEntry("xl/styles.xml") is null ? null : ReadXml("xl/styles.xml").Root;
        var fonts = styles?.Element(Spreadsheet + "fonts")?.Elements(Spreadsheet + "font").ToArray() ?? [];
        var formats = styles?.Element(Spreadsheet + "cellXfs")?.Elements(Spreadsheet + "xf").Select(style =>
        {
            var fontIndex = (int?)style.Attribute("fontId") ?? 0;
            if (fontIndex < 0 || fontIndex >= fonts.Length) throw new InvalidDataException("Invalid workbook font index.");
            var font = fonts[fontIndex];
            var bold = font.Element(Spreadsheet + "b");
            var size = (double?)font.Element(Spreadsheet + "sz")?.Attribute("val") ?? 11;
            if (!double.IsFinite(size) || size <= 0) throw new InvalidDataException("Invalid workbook font size.");
            var alignment = (string?)style.Element(Spreadsheet + "alignment")?.Attribute("horizontal");
            return new CellFormat(bold is not null && ((bool?)bold.Attribute("val") ?? true), size,
                alignment is "left" or "center" or "right" ? alignment : "left");
        }).ToArray() ?? [];
        var workbook = new LaboratoryWorkbook();
        foreach (var sheet in ReadXml("xl/workbook.xml").Descendants(Spreadsheet + "sheet"))
        {
            var relationship = relationships[(string)sheet.Attribute(Relationships + "id")!];
            var part = ResolveRelationship("xl/workbook.xml", relationship, "worksheet");
            var document = ReadXml(part);
            var cells = new Dictionary<string, string>(StringComparer.Ordinal);
            var cellFormats = new Dictionary<string, CellFormat>(StringComparer.Ordinal);
            foreach (var cell in document.Descendants(Spreadsheet + "c"))
            {
                var value = cell.Element(Spreadsheet + "v")?.Value ?? string.Concat(cell.Descendants(Spreadsheet + "t").Select(text => text.Value));
                var type = (string?)cell.Attribute("t");
                if (type == "s") value = strings[int.Parse(value, CultureInfo.InvariantCulture)];
                else if (type is null or "n" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                    value = number.ToString("0.###############", CultureInfo.InvariantCulture);
                var address = (string)cell.Attribute("r")!;
                cells[address] = value.Trim();
                if (formats.Length > 0)
                {
                    var formatIndex = (int?)cell.Attribute("s") ?? 0;
                    if (formatIndex < 0 || formatIndex >= formats.Length) throw new InvalidDataException("Invalid workbook cell format index.");
                    cellFormats[address] = formats[formatIndex];
                }
            }
            var drawings = document.Descendants(Spreadsheet + "drawing").ToArray();
            if (drawings.Length > 0)
            {
                var separator = part.LastIndexOf('/');
                var drawingRelationships = ReadRelationships(part[..(separator + 1)] + "_rels/" + part[(separator + 1)..] + ".rels");
                foreach (var drawing in drawings)
                {
                    var drawingRelationship = drawingRelationships[(string)drawing.Attribute(Relationships + "id")!];
                    var drawingPart = ResolveRelationship(part, drawingRelationship, "drawing");
                    PreserveDrawingPowers(ReadXml(drawingPart), cells);
                }
            }
            var merges = document.Descendants(Spreadsheet + "mergeCell").Select(element => (string)element.Attribute("ref")!).ToArray();
            var widths = new Dictionary<int, double>();
            foreach (var column in document.Descendants(Spreadsheet + "col"))
                for (var index = (int)column.Attribute("min")!; index <= Math.Min(6, (int)column.Attribute("max")!); index++)
                    widths[index] = (double)column.Attribute("width")!;
            var rowHeights = new Dictionary<int, double>();
            foreach (var row in document.Descendants(Spreadsheet + "row").Where(row => row.Attribute("ht") is not null))
            {
                var height = (double)row.Attribute("ht")!;
                if (!double.IsFinite(height) || height < 0) throw new InvalidDataException("Invalid workbook row height.");
                rowHeights[(int)row.Attribute("r")!] = height;
            }
            workbook._sheets.Add((string)sheet.Attribute("name")!, new Worksheet(cells, merges, widths, cellFormats, rowHeights));
        }
        return workbook;
    }

    private static string ResolveRelationship(string source, XElement relationship, string type)
    {
        var mode = (string?)relationship.Attribute("TargetMode");
        if ((mode is not null && mode != "Internal") || (string?)relationship.Attribute("Type") != Relationships.NamespaceName + "/" + type)
            throw new InvalidDataException($"Unsupported workbook {type} relationship.");
        return ResolvePart(source, (string?)relationship.Attribute("Target") ?? string.Empty);
    }

    private static string ResolvePart(string source, string target)
    {
        // Decode first so encoded separators and dot segments cannot bypass archive containment.
        target = Uri.UnescapeDataString(target);
        if (string.IsNullOrWhiteSpace(target) || target.StartsWith("//", StringComparison.Ordinal)
            || target.EndsWith('/') || target.Any(character => char.IsControl(character) || @"\:?#%".Contains(character)))
            throw new InvalidDataException("Invalid workbook part target.");
        var parts = target.StartsWith('/') ? new List<string>() : source.Split('/').SkipLast(1).ToList();
        foreach (var segment in target.TrimStart('/').Split('/'))
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (parts.Count == 0) throw new InvalidDataException("Workbook part target escapes the archive.");
                parts.RemoveAt(parts.Count - 1);
            }
            else if (segment.Length == 0) throw new InvalidDataException("Invalid workbook part target.");
            else parts.Add(segment);
        }
        if (parts.Count == 0) throw new InvalidDataException("Invalid workbook part target.");
        return string.Join('/', parts);
    }

    private static void PreserveDrawingPowers(XDocument document, Dictionary<string, string> cells)
    {
        foreach (var anchor in document.Root!.Elements().Where(element => element.Name == SpreadsheetDrawing + "oneCellAnchor"
                     || element.Name == SpreadsheetDrawing + "twoCellAnchor"))
        {
            var from = anchor.Element(SpreadsheetDrawing + "from");
            if (!int.TryParse(from?.Element(SpreadsheetDrawing + "col")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var column)
                || !int.TryParse(from?.Element(SpreadsheetDrawing + "row")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var row)
                || column is < 0 or >= 16_384 || row is < 0 or >= 1_048_576) continue;
            var letters = string.Empty;
            for (var index = column + 1; index > 0; index = (index - 1) / 26)
                letters = (char)('A' + (index - 1) % 26) + letters;
            var address = letters + (row + 1).ToString(CultureInfo.InvariantCulture);
            if (!cells.TryGetValue(address, out var reference)) continue;
            // Only reference gaps may receive drawing text; pictures and sample findings stay untouched.
            var gap = Regex.Match(reference, @"\A(?<prefix>[0-9]+(?:\.[0-9]+)?\s*-\s*[0-9]+(?:\.[0-9]+)?\s+x)\s+(?<unit>/L)\z", RegexOptions.CultureInvariant);
            if (!gap.Success) continue;
            var power = DrawingPower(anchor);
            if (power is not null) cells[address] = gap.Groups["prefix"].Value + " " + power + gap.Groups["unit"].Value;
        }
    }

    private static string? DrawingPower(XElement anchor)
    {
        var direct = anchor.Element(SpreadsheetDrawing + "sp")?.Element(SpreadsheetDrawing + "txBody");
        var power = MathPower(direct);
        if (power is not null) return power;
        foreach (var alternate in anchor.Elements(Compatibility + "AlternateContent"))
        {
            foreach (var body in alternate.Elements(Compatibility + "Choice").Elements(SpreadsheetDrawing + "sp").Elements(SpreadsheetDrawing + "txBody"))
            {
                power = MathPower(body);
                if (power is not null) return power;
            }
            // Accept only a complete numeric fallback, never numbers extracted from prose.
            foreach (var body in alternate.Elements(Compatibility + "Fallback").Elements(SpreadsheetDrawing + "sp").Elements(SpreadsheetDrawing + "txBody"))
            {
                if (body.Descendants(OfficeMath + "oMath").Any()) continue;
                var text = string.Concat(body.Descendants(Drawing + "t").Select(element => element.Value)).Trim();
                if (Regex.IsMatch(text, @"\A[0-9]+\^[+-]?[0-9]+\z", RegexOptions.CultureInvariant)) return text;
            }
        }
        return null;
    }

    private static string? MathPower(XElement? body)
    {
        if (body is null || body.Descendants(Drawing + "t").Any(element => !string.IsNullOrWhiteSpace(element.Value))) return null;
        var expressions = body.Descendants(OfficeMath + "oMath").ToArray();
        if (expressions.Length != 1) return null;
        var terms = expressions[0].Elements().ToArray();
        if (terms.Length != 1 || terms[0].Name != OfficeMath + "sSup") return null;
        string NumericText(string name)
        {
            var argument = terms[0].Element(OfficeMath + name);
            if (argument is null || argument.Elements().Any(element => element.Name != OfficeMath + "r")) return string.Empty;
            return string.Concat(argument.Elements(OfficeMath + "r").Elements(OfficeMath + "t").Select(element => element.Value));
        }
        var number = NumericText("e");
        var exponent = NumericText("sup");
        if (!Regex.IsMatch(number, @"\A[0-9]+\z", RegexOptions.CultureInvariant)
            || !Regex.IsMatch(exponent, @"\A[+-]?[0-9]+\z", RegexOptions.CultureInvariant)
            || string.Concat(body.Descendants(OfficeMath + "t").Select(element => element.Value)) != number + exponent) return null;
        return number + "^" + exponent;
    }

    public sealed record CellFormat(bool Bold, double FontSize, string HorizontalAlignment);

    public sealed record Worksheet(IReadOnlyDictionary<string, string> Cells, IReadOnlyList<string> Merges,
        IReadOnlyDictionary<int, double> ColumnWidths, IReadOnlyDictionary<string, CellFormat> CellFormats,
        IReadOnlyDictionary<int, double> RowHeights)
    {
        public string Cell(string address) => Cells.GetValueOrDefault(address) ?? string.Empty;
        public IReadOnlyList<string> List(string column, int first, int last) => Enumerable.Range(first, last - first + 1)
            .Select(row => Cell(column + row)).Where(value => value.Length > 0).Select(value => value.Trim('"')).Distinct(StringComparer.Ordinal).ToArray();
    }
}

public static class LaboratoryReferenceData
{
    private static readonly Lazy<LaboratoryWorkbook.Worksheet> DropdownSheet = new(() => LaboratoryWorkbook.Read("REFERENCE DATA.xlsx").Sheet("DROPDOWN LIST"));
    public static IReadOnlyList<string> List(string column, int first, int last) => DropdownSheet.Value.List(column, first, last);
    public static IReadOnlyList<string> BloodTypes => List("A", 22, 29);
    public static IReadOnlyList<string> SerologyTests => List("B", 22, 28);
    public static IReadOnlyList<string> SerologyResults => List("C", 22, 23);
}
