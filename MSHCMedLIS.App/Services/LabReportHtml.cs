using System.Globalization;
using System.Net;
using System.Text;
using MSHCMedLIS.App.Models;

namespace MSHCMedLIS.App.Services;

public static class LabReportHtml
{
    public static string Build(LabEntryRecord entry) => Build(entry, includeVerifier: true);

    public static string Build(LabEntryRecord entry, bool includeVerifier)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var saved = entry.Results ?? throw new ArgumentException("Saved result rows are required.", nameof(entry));
        var rows = saved.Where(HasEntry).ToList();
        var html = new StringBuilder("""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Laboratory Test Report</title>
            <style>
            /* Portrait 8.5 x 13 in long bond with identical margins for every laboratory; each report keeps to the
               top 6.5 in half of the sheet, so the sheet can be cut or printed twice per page. */
            @page { size: 8.5in 13in; margin: 0.2mm 8mm 6mm; }
            * { box-sizing: border-box; }
            body { margin: 0; color: #111; background: #fff; font: 9pt Arial, sans-serif; line-height: 1.15; display: flex; flex-direction: column; }
            header { display: flex; align-items: center; justify-content: space-between; gap: 6mm; margin: 0 4mm 1mm; }
            header div { flex: 1; min-width: 0; text-align: center; }
            .letterhead { align-self: flex-start; }
            .letterhead p { margin: 0; font-size: 8pt; line-height: 1.15; }
            .letterhead .accredited { font-weight: bold; margin-top: 0.5mm; }
            .title { text-align: center; border-top: 1.5px solid #111; padding-top: 1mm; margin-bottom: 1.5mm; }
            .logo { width: 20mm; height: 20mm; object-fit: contain; flex-shrink: 0; }
            .logo-mshc { width: 25mm; height: 25mm; }
            h1 { font-size: 11.5pt; margin: 0.8mm 0; }
            h2 { font-size: 10pt; margin: 0; display: inline; }
            h3 { font-size: 10pt; margin: 0; display: block; }
            table { border-collapse: collapse; table-layout: fixed; width: 100%; margin-bottom: 1mm; }
            table[data-compact-ranges] { table-layout: auto; }
            .worksheet[data-sheet="CHEM"] { table-layout: fixed; }
            th, td { border: none; padding: 0.3mm 1.2mm; text-align: left; vertical-align: top; overflow-wrap: anywhere; word-wrap: break-word; }
            th { background: #fff; font-weight: bold; }
            .group th { background: #fff; font-size: 8pt; letter-spacing: 0.3pt; padding-top: 0.1mm; padding-bottom: 0.1mm; }
            .reference-text { display: block; width: max-content; max-width: 112mm; font-size: 8pt; white-space: normal; overflow-wrap: anywhere; }
            .worksheet[data-sheet="HEMA"] .reference-text, .worksheet[data-sheet="HGB only"] .reference-text { max-width: 55mm; }
            thead { display: table-header-group; }
            tr { break-inside: avoid; }
            .value { white-space: pre-wrap; overflow-wrap: anywhere; }
            .remarks-value { font-weight: bold; }
            .below { color: #004ED6; }
            .above { color: #D11A1A; }
            .label { font-size: 8pt; font-weight: bold; color: #333; margin-right: 1mm; }
            .label::after { content: ":"; }
            .detail .label, .detail .value { display: inline; }
            .patient { margin-bottom: 0; }
            .patient td { border: none; padding: 0.4mm 1.2mm; }
            .patient .label { display: inline; }
            .result-divider { border-top: 1.5px solid #111; margin: 2mm 0 1.5mm; }
            .results { line-height: 1.5; }
            .worksheet td, .worksheet th { border: none; background: #fff; height: 3.6mm; padding: 0.5mm 1mm; vertical-align: middle; }
            .worksheet .worksheet-label { font-weight: bold; }
            .worksheet .unit { font-size: 8pt; }
            .worksheet[data-sheet="UA"] { font-family: "Trebuchet MS", sans-serif; }
            .worksheet[data-sheet="UA"] strong.value { font-weight: bold; }
            .worksheet[data-sheet="SSS"] [data-cell="A13"] { white-space: nowrap; }
            .treatment-result { display: grid; grid-template-columns: max-content minmax(0, 1fr); }
            .treatment-offset { visibility: hidden; font-weight: bold; white-space: pre; }
            .worksheet[data-sheet="HEMA"] [data-cell="D24"] { vertical-align: top; }
            /* Long remarks must not redistribute the auto-sized worksheet columns. */
            .worksheet[data-sheet="HEMA"] [data-cell="D24"] > .remarks-line { display: block; width: 0; min-width: 100%; }
            .empty-results { margin: 1mm; }
            /* Sits two table-cell heights below the last test entry instead of the foot of the sheet. */
            .signatures { display: flex; justify-content: space-between; margin-top: 3mm; padding-top: 1mm; break-inside: avoid; }
            .signatory { flex: 0 0 30%; min-width: 0; text-align: center; }
            .signature { height: 8mm; display: flex; align-items: flex-end; justify-content: center; }
            /* Enlarged over the name block without affecting its layout; the negative margin only grazes the top of the name so the letters stay readable. */
            .signature img { display: block; height: auto; max-height: 20mm; max-width: 100%; object-fit: contain; position: relative; z-index: 2; margin-bottom: -6mm; }
            .signatory .name { position: relative; z-index: 1; border-top: 1px solid #111; padding-top: 0.3mm; min-height: 3.5mm; font-weight: bold; overflow-wrap: anywhere; text-shadow: 0 0 1.5px #fff, 0 0 1.5px #fff; }
            .signatory .role { font-size: 8pt; font-weight: bold; }
            .signatory .license { font-size: 8pt; margin-top: 0.3mm; }
            @media screen {
                body { width: 8.5in; min-height: 6.5in; padding: 0.2mm 8mm 6mm; margin: auto; font-size: 10.5pt; }
                .letterhead p, .label, .group th, .worksheet .unit, .signatory .role, .signatory .license { font-size: 9pt; }
                /* Match the app's always-visible purple scrollbar; screen only so print output is untouched.
                   Hover keeps the idle colors, same as the XAML scrollbar. */
                ::-webkit-scrollbar { width: 20px; height: 20px; }
                ::-webkit-scrollbar-track { background: #EEEBF6; }
                ::-webkit-scrollbar-thumb { background: #493D85; border-radius: 4px; }
                ::-webkit-scrollbar-thumb:hover { background: #493D85; }
                ::-webkit-scrollbar-corner { background: #EEEBF6; }
            }
            @media print { h1, h2, h3 { break-after: avoid; } }
            /* Composite and historical entries print as a plain one-column list; it gets the same compact rows so
               it still starts inside the top half of the sheet. */
            @media print {
                .results > table:not(.worksheet) { line-height: 1.2; }
                .results > table:not(.worksheet) td, .results > table:not(.worksheet) th { font-size: 8pt; padding: 0.2mm 0.8mm; }
            }
            </style>
            """);
        if (entry.LaboratoryCode is "LABURIA" or "LABHEMA" or "LABHGB")
            html.Append("""
                <style>
                /* The slip must fit the top 6.5 in half of the long bond sheet so a second report can share the
                   sheet. Only the result table shrinks; the top margin, letterhead, patient details and signatory
                   names/licenses/roles keep their usual sizes.
                   !important is required because the workbook template writes font-size and row height inline per cell. */
                @media print {
                    .worksheet td, .worksheet th { font-size: 8pt !important; height: auto; padding: 0.2mm 0.8mm; line-height: 1.2; }
                    .worksheet tr { height: auto !important; }
                }
                </style>
                """);
        html.Append("</head><body><header>");
        AppendLogo(html, "MALUNGON.png", "Municipality of Malungon");
        html.Append("""
            <div class="letterhead"><p>Municipality of Malungon</p><p>Municipal Health Office</p>
            <h1>MALUNGON SUPER HEALTH CENTER</h1><p>Sitio Lamcanal, Malandag, Malungon, Sarangani Province</p>
            <p>malungonsuperhealthcenter@gmail.com</p><p class="accredited">DOH Accredited (License No. 12-0025-2628-PCF-1)</p></div>
            """);
        AppendLogo(html, "MSHC_Logo.png", "Malungon Super Health Center");
        html.Append("</header><div class=\"title\"><h2>Laboratory Test Report</h2>");
        html.Append("<h3>").Append(Encode(entry.LaboratoryName)).Append("</h3>");
        html.Append("</div><table class=\"patient\" aria-label=\"Saved patient details\"><tbody>");
        AppendFields(html, ("Patient ID", entry.PatientId), ("Age/Sex", AgeAndSex(entry)));
        AppendFields(html, ("Name", entry.PatientName), ("Civil status", entry.CivilStatus));
        AppendFields(html, ("Birthdate", entry.DateOfBirth.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("Date & Time Collected", Timestamp(entry.DateTimeReceived)));
        AppendFields(html, ("Address", entry.PatientAddress),
            ("Date & Time Released", entry.DateTimeReleased is { } released ? Timestamp(released) : "Not yet released"));
        AppendFields(html, ("Requesting Physician", entry.PhysicianId, 6, false),
            ("Specimen", entry.Specimen, 6, true));
        html.Append("</tbody></table><div class=\"result-divider\" role=\"separator\"></div><div class=\"results\">");
        if (rows.Count == 0)
            html.Append("<p class=\"empty-results\">No test results entered.</p>");
        else if ((entry.LaboratoryCode != "LABURIA" && rows.Count != saved.Count) || !TryAppendWorksheet(html, entry))
            AppendSavedRows(html, rows, entry.LaboratoryCode);
        html.Append("</div>");
        AppendSignatories(html, entry.Signatories ?? [], includeVerifier);
        html.Append("</body></html>");
        return html.ToString();
    }

    private static void AppendSavedRows(StringBuilder html, IReadOnlyList<LabTestRow> rows, string laboratoryCode)
    {
        var compactReferences = laboratoryCode is "LABCLCH" or "LABHEMA" or "LABHGB";
        var hasUnit = laboratoryCode != "LABURIA" && rows.Any(row => !string.IsNullOrWhiteSpace(row.Unit));
        var hasReferenceRange = rows.Any(row => !string.IsNullOrWhiteSpace(row.ReferenceRange));
        var hasDetails = rows.Any(row => !string.IsNullOrWhiteSpace(row.Description) || !string.IsNullOrWhiteSpace(row.AfbField));
        var columns = 2 + (hasUnit ? 1 : 0) + (hasReferenceRange ? 1 : 0) + (hasDetails ? 1 : 0);
        html.Append("<table aria-label=\"Saved laboratory results\"");
        if (compactReferences) html.Append(" data-compact-ranges=\"true\"");
        html.Append("><thead><tr><th scope=\"col\">Test</th><th scope=\"col\">Result</th>");
        if (hasUnit) html.Append("<th scope=\"col\">Unit</th>");
        if (hasReferenceRange) html.Append("<th scope=\"col\">REFERENCE RANGE</th>");
        if (hasDetails) html.Append("<th scope=\"col\">Description / AFB</th>");
        html.Append("</tr></thead><tbody>");
        string? section = null;
        foreach (var row in rows)
        {
            // Each section heading is printed once above its tests instead of on every row.
            if (!string.IsNullOrEmpty(row.Section) && row.Section != section)
                html.Append("<tr class=\"group\"><th scope=\"rowgroup\" colspan=\"").Append(columns).Append("\" class=\"value\">")
                    .Append(Encode(row.Section)).Append("</th></tr>");
            section = row.Section;
            var labelTag = laboratoryCode == "LABCLCH" && LaboratoryCategory.HasBoldRemarks(laboratoryCode, row.Test) ? "strong" : "span";
            html.Append("<tr><td><").Append(labelTag).Append(" class=\"value\">").Append(Encode(row.Test))
                .Append("</").Append(labelTag).Append("></td>");
            html.Append("<td class=\"value").Append(row.RangePosition switch { < 0 => " below", > 0 => " above", _ => string.Empty });
            if (BoldRemarksValue(laboratoryCode, row.Test)) html.Append(" remarks-value");
            var pregnancy = laboratoryCode == "LABURIA" && row.Test.Trim().Equals("PREGNANCY TEST", StringComparison.OrdinalIgnoreCase);
            html.Append("\">");
            if (pregnancy) html.Append("<strong>");
            html.Append(Encode(row.Result));
            if (pregnancy) html.Append("</strong>");
            html.Append("</td>");
            if (hasUnit) AppendCell(html, row.Unit);
            if (hasReferenceRange)
            {
                if (compactReferences)
                    html.Append("<td class=\"reference-range\">").Append(ReferenceRangeHtml(row.ReferenceRange)).Append("</td>");
                else AppendCell(html, row.ReferenceRange);
            }
            if (hasDetails)
            {
                html.Append("<td>");
                AppendDetail(html, "Description", row.Description);
                AppendDetail(html, "AFB", row.AfbField);
                html.Append("</td>");
            }
            html.Append("</tr>");
        }
        if (rows.Count == 0)
            html.Append("<tr><td colspan=\"").Append(columns).Append("\">No Test Results Entered.</td></tr>");
        html.Append("</tbody></table>");
    }

    private static string AgeAndSex(LabEntryRecord entry)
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

    private static bool HasEntry(LabTestRow row) =>
        !string.IsNullOrWhiteSpace(row.Result) || !string.IsNullOrWhiteSpace(row.Description) || !string.IsNullOrWhiteSpace(row.AfbField);

    // Gram stain and clinical chemistry print the remarks box like the paper form: the label is bold, the typed finding is not.
    private static bool BoldRemarksValue(string laboratoryCode, string test) =>
        LaboratoryCategory.HasBoldRemarks(laboratoryCode, test) && laboratoryCode is not ("LABGRAM" or "LABCLCH");

    private static bool TryAppendWorksheet(StringBuilder html, LabEntryRecord entry)
    {
        var category = LaboratoryCategory.All.FirstOrDefault(item => item.Code == entry.LaboratoryCode);
        if (category is null || category.SheetName.Length == 0) return false;
        try
        {
            var fields = category.Fields;
            // Metadata is not persisted. Recognize only the complete, unique saved test set, never its order or display-only column.
            var tests = entry.Results.Select(row => row.Test).ToArray();
            if (fields.Count == 0 || tests.Distinct(StringComparer.Ordinal).Count() != tests.Length) return false;
            var saved = entry.Results.ToDictionary(row => row.Test, StringComparer.Ordinal);
            // Panels gained a remarks line after earlier entries were recorded; those entries keep their layout
            // and print without the line rather than falling back to the plain result table.
            var missingRemarks = fields
                .Where(field => LaboratoryCategory.IsRemarks(field.Test) && !saved.ContainsKey(field.Test))
                .Select(field => field.Test).ToHashSet(StringComparer.Ordinal);
            var known = fields.Select(field => field.Test).ToHashSet(StringComparer.Ordinal);
            if (saved.Count != fields.Count - missingRemarks.Count ||
                fields.Any(field => !missingRemarks.Contains(field.Test) && !saved.ContainsKey(field.Test)) ||
                !known.IsSupersetOf(saved.Keys)) return false;
            var worksheet = RenderWorksheet(category, fields, saved, missingRemarks, entry);
            html.Append(worksheet);
            return true;
        }
        catch (InvalidDataException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (System.Xml.XmlException) { return false; }
        catch (FormatException) { return false; }
        catch (KeyNotFoundException) { return false; }
        // Missing or unusable bundled workbooks must not prevent printing the original saved rows.
    }

    private static string RenderWorksheet(LaboratoryCategory category, IReadOnlyList<LaboratoryField> fields,
        IReadOnlyDictionary<string, LabTestRow> saved, IReadOnlySet<string> missingRemarks, LabEntryRecord entry)
    {
        const int firstRow = 13;
        var lastRow = category.Code switch
        {
            "LABCLCH" => 28, "LABHEMA" or "LABHGB" => 26, "LABURIA" => 29,
            "LABSTOE" => 21, "LABASSS" => 23, "LABIMSER" => 22, "LABGRAM" => 17, _ => 20
        };
        var compactReferences = category.Code is "LABCLCH" or "LABHEMA" or "LABHGB";
        var omittedRows = compactReferences
            ? fields.SelectMany(field => field.ReferenceCells.Skip(1)).Select(address => ParseAddress(address).Row).ToHashSet()
            : [];
        if (category.Code == "LABASSS") omittedRows.Add(14);
        var remarksRows = fields.Where(field => missingRemarks.Contains(field.Test))
            .Select(field => ParseAddress(field.LabelCell).Row).ToHashSet();
        foreach (var row in remarksRows) omittedRows.Add(row);
        var columnCount = category.Code switch { "LABHEMA" or "LABHGB" or "LABURIA" => 6, "LABSTOE" => 5, _ => 4 };
        var sheet = category.Worksheet;
        var merges = sheet.Merges.Select(ParseMerge).Where(merge => merge.FirstRow >= firstRow && merge.LastRow <= lastRow &&
            merge.FirstColumn >= 1 && merge.LastColumn <= columnCount).ToList();
        if (category.Code == "LABIMSER")
        {
            // Rows 21 and 22 were workbook footers. Replace their signature merges with test label/result rows.
            merges.RemoveAll(merge => merge.LastRow >= 21);
            merges.Add(new WorksheetMerge(1, 21, 3, 21));
            merges.Add(new WorksheetMerge(1, 22, 3, 22));
        }
        if (category.Code == "LABSTOE")
        {
            // The fecalysis form simply ends after cell structure, so the remarks line copies the label/result
            // spans of the rows above it: A:B for the test name, C:D for the note and E keeps the unit column.
            merges.Add(new WorksheetMerge(1, 21, 2, 21));
            merges.Add(new WorksheetMerge(3, 21, 4, 21));
        }
        if (category.Code == "LABSTOE" && saved["DIRECT FECAL SMEAR"].Unit != saved["DIRECT FECAL SMEAR (additional)"].Unit)
        {
            // A shared unit cell would incorrectly apply the first smear's unit to the second (even if blank).
            merges.RemoveAll(merge => merge.Contains(5, 17) && merge.Contains(5, 18));
        }
        if (category.Code == "LABASSS")
        {
            merges.RemoveAll(merge => merge.FirstRow == 13);
            merges.Add(new WorksheetMerge(2, 13, 4, 13));
            // Row 23 is blank paper below the RESULT line; it borrows the ongoing-treatment row's spans.
            merges.Add(new WorksheetMerge(1, 23, 2, 23));
            merges.Add(new WorksheetMerge(3, 23, 4, 23));
        }
        if (category.Code == "LABHEMA")
        {
            merges.RemoveAll(merge => merge.Contains(5, 25) || merge.FirstRow == 21 && merge.LastRow == 22);
            merges.Add(new WorksheetMerge(5, 21, 6, 21));
            merges.Add(new WorksheetMerge(4, 24, 6, 24));
        }
        if (category.Code == "LABURIA")
            // The parasites statement takes the spacer row under its label, with the finding column beside it.
            merges.Add(new WorksheetMerge(5, 15, 6, 15));
        string Anchor(string address)
        {
            var (column, row) = ParseAddress(address);
            var merge = merges.FirstOrDefault(item => item.Contains(column, row));
            return merge == default ? address : Address(merge.FirstColumn, merge.FirstRow);
        }

        var cells = sheet.Cells.Where(cell =>
        {
            var (column, row) = ParseAddress(cell.Key);
            return row >= firstRow && row <= lastRow && column <= columnCount;
        }).ToDictionary(cell => cell.Key, cell => cell.Value, StringComparer.Ordinal);
        var labels = fields.Select(field => field.LabelCell).ToHashSet(StringComparer.Ordinal);
        var staticCells = new HashSet<string>(labels, StringComparer.Ordinal);
        staticCells.UnionWith(category.Code switch
        {
            "LABCLCH" => new[] { "A13", "B13", "C13" },
            "LABHEMA" or "LABHGB" => ["C13", "F13", "A18"],
            "LABURIA" => ["A13", "A18", "A22", "E16", "E23"],
            "LABSTOE" => ["A13", "C13", "E13", "A14"],
            "LABASSS" => ["A15", "B15", "C15", "D15"],
            "LABGRAM" => [],
            _ => ["A13", "D13"]
        });
        // Only known labels are static; every other workbook cell may contain a sample finding and must be cleared.
        foreach (var address in cells.Keys.ToArray())
            if (!staticCells.Contains(address)) cells[address] = string.Empty;
        var markup = new Dictionary<string, string>(StringComparer.Ordinal);
        void SetText(string address, string value) => cells[Anchor(address)] = value;
        void SetMarkup(string address, string value) => markup[Anchor(address)] = value;

        if (category.Code == "LABHEMA")
        {
            SetText("A13", "TEST");
            SetText("B13", "RESULT");
            SetText("C13", "REFERENCE RANGE");
            SetText("D13", "TEST");
            SetText("E13", "RESULT");
            SetText("F13", "REFERENCE RANGE");
        }

        if (category.SheetName == "SERO")
        {
            for (var row = 14; row <= lastRow; row++) SetText("A" + row, string.Empty);
            foreach (var field in fields) SetText(field.LabelCell, field.Test);
        }
        // Only some paper forms already print a remarks line; the others need the label written in the
        // colon style their surrounding rows use, otherwise the saved finding would appear unlabelled.
        foreach (var field in fields.Where(field => LaboratoryCategory.IsRemarks(field.Test) && !missingRemarks.Contains(field.Test)))
            if (sheet.Cell(field.LabelCell).Length == 0)
                SetText(field.LabelCell, category.Code is "LABURIA" or "LABASSS" ? "REMARKS:" : "REMARKS");
        // Urinalysis moved mucus threads and epithelial cells into the left half's blank rows, which carry no
        // workbook text of their own, so their labels are written the same colon style as the rows around them.
        foreach (var field in fields.Where(field => category.Code == "LABURIA" && !LaboratoryCategory.IsRemarks(field.Test)
                        && sheet.Cell(field.LabelCell).Length == 0))
            SetText(field.LabelCell, field.Test + ":");
        foreach (var field in fields)
        {
            // An entry recorded before its panel gained the remarks line prints that line as blank.
            var row = saved.TryGetValue(field.Test, out var stored) ? stored : new LabTestRow { Test = field.Test };
            var result = new StringBuilder();
            var color = row.RangePosition switch { < 0 => " below", > 0 => " above", _ => string.Empty };
            var pregnancy = category.Code == "LABURIA" && field.Test == "PREGNANCY TEST";
            var resultTag = pregnancy ? "strong" : "span";
            result.Append('<').Append(resultTag).Append(" class=\"value").Append(color);
            if (BoldRemarksValue(category.Code, row.Test)) result.Append(" remarks-value");
            result.Append("\">").Append(Encode(row.Result)).Append("</").Append(resultTag).Append('>');
            if (category.Code == "LABSTOE")
                SetText(field.ResultCell == "C20" ? "E19" : "E" + ParseAddress(field.ResultCell).Row, row.Unit);
            else if (category.Code != "LABURIA" && row.Unit.Length > 0)
                result.Append(" <span class=\"unit value\">").Append(Encode(row.Unit)).Append("</span>");
            if (field.DescriptionCell is { } description) SetText(description, row.Description);
            // A urinalysis row without a remarks line of its own keeps none: a note saved while Pus Cells still
            // had one would otherwise print under the finding and break its pairing with the Crystals half.
            else if (category.Code != "LABURIA") AppendDetail(result, "Description", row.Description);
            if (field.AfbCell is { } afb) SetText(afb, row.AfbField);
            else AppendDetail(result, "AFB", row.AfbField);
            if (row.Section.Length > 0 && row.Section != field.Section) AppendDetail(result, "Section", row.Section);
            if (field.ReferenceCells.Length == 0) AppendDetail(result, "Reference range", row.ReferenceRange);
            else if (compactReferences) SetMarkup(field.ReferenceCells[0], ReferenceRangeHtml(row.ReferenceRange));
            else
            {
                // Preserve saved references; current workbook limits must never replace historical values.
                var lines = row.ReferenceRange.Split('\n');
                for (var index = 0; index < field.ReferenceCells.Length; index++)
                    SetText(field.ReferenceCells[index], index >= lines.Length ? string.Empty :
                        index == field.ReferenceCells.Length - 1 ? string.Join("\n", lines.Skip(index)) : lines[index]);
            }
            var remarks = category.Code == "LABHEMA" && field.Test == "REMARKS";
            var resultAddress = pregnancy ? "F28" : remarks ? "D24"
                : !compactReferences && entry.Sex.Equals("Female", StringComparison.OrdinalIgnoreCase) && field.FemaleCell is { } female
                    ? female : field.ResultCell;
            SetMarkup(resultAddress, remarks
                ? "<span class=\"remarks-line\">" + Encode(cells.GetValueOrDefault("D24")) + " " + result + "</span>"
                : category.Code == "LABASSS" && field.Test == "ONGOING TREATMENT"
                    ? "<div class=\"treatment-result\"><span class=\"treatment-offset\" aria-hidden=\"true\">DESCRIPTIO</span><div>" + result + "</div></div>"
                    : result.ToString());
        }

        var html = new StringBuilder("<table class=\"worksheet\" aria-label=\"Saved laboratory results\" data-sheet=\"");
        html.Append(Encode(category.SheetName)).Append('"');
        if (compactReferences) html.Append(" data-compact-ranges=\"true\"");
        html.Append("><colgroup>");
        var widths = Enumerable.Range(1, columnCount).Select(column => sheet.ColumnWidths.GetValueOrDefault(column, 8.43)).ToArray();
        if (category.Code == "LABASSS")
        {
            // The BACTERIOLOGICAL INDEX heading is longer than its workbook column, and DESCRIPTION is the only column with room to spare.
            widths[1] -= 7;
            widths[2] += 7;
        }
        if (category.Code == "LABCLCH")
        {
            // The centered CLINICAL CHEMISTRY title begins above the reference column after its 1 mm cell padding.
            widths[1] = widths.Skip(2).Sum() * (0.4 / 0.6) - widths[0];
        }
        if (category.Code is "LABIMSER" or "LABSTOE")
        {
            // The RESULT column opens under the patient block's "Specimen:" label. The wide spacer column before it
            // gives up the slack and RESULT takes it back, so the table keeps its full width.
            const double TableWidthPx = 755.52;
            const double ResultLeftPx = 378.48;
            var resultIndex = category.Code == "LABIMSER" ? 3 : 2;
            var total = widths.Sum();
            var deltaUnits = (widths.Take(resultIndex).Sum() / total * TableWidthPx - ResultLeftPx) * total / TableWidthPx;
            widths[1] -= deltaUnits;
            widths[resultIndex] += deltaUnits;
        }
        var totalWidth = widths.Sum();
        foreach (var width in widths)
        {
            if (compactReferences && category.Code != "LABCLCH") html.Append("<col>");
            else html.Append("<col style=\"width:").Append((100 * width / totalWidth).ToString("0.######", CultureInfo.InvariantCulture)).Append("%\">");
        }
        html.Append("</colgroup><tbody>");
        // Urinalysis and hematology print their two halves as independent lanes: each side keeps only the workbook
        // rows that carry a label or a finding, and the section headings join the first finding of their group.
        var lanes = category.Code switch
        {
            "LABURIA" => UrinalysisLanes(),
            "LABHEMA" => HematologyLanes(),
            _ => Enumerable.Range(firstRow, lastRow - firstRow + 1)
                .Where(row => !omittedRows.Contains(row)).Select(row => (Left: (int?)row, Right: (int?)row, Heading: (int?)null)).ToList()
        };
        if (category.Code is "LABURIA" or "LABHEMA")
            lanes.RemoveAll(lane => (lane.Left is { } left && remarksRows.Contains(left))
                || (lane.Right is { } right && remarksRows.Contains(right)));
        for (var lane = 0; lane < lanes.Count; lane++)
        {
            var (leftRow, rightRow, headingRow) = lanes[lane];
            var row = leftRow ?? rightRow ?? firstRow;
            var outputRow = category.Code is "LABURIA" or "LABHEMA" ? firstRow + lane : row;
            html.Append("<tr data-row=\"").Append(outputRow).Append('"');
            if ((category.Code is "LABURIA" or "LABHEMA") && sheet.RowHeights.TryGetValue(row, out var height))
                html.Append(" style=\"height:").Append(height.ToString("0.######", CultureInfo.InvariantCulture)).Append("pt\"");
            html.Append('>');
            for (var column = 1; column <= columnCount; column++)
            {
                var sourceRow = (category.Code is "LABURIA" or "LABHEMA") && column > 3 ? rightRow : leftRow;
                if (sourceRow is null)
                {
                    html.Append("<td class=\"value\"></td>");
                    continue;
                }
                // A heading lane puts the section label in column A and moves that line's own label into column B.
                var headingCell = headingRow is { } heading
                    ? column switch { 1 => Address(1, heading), 2 => Address(1, sourceRow.Value), _ => (string?)null }
                    : null;
                var address = headingCell ?? Address(column, sourceRow.Value);
                var merge = headingCell is null ? merges.FirstOrDefault(item => item.Contains(column, sourceRow.Value)) : default;
                if (merge != default && (column != merge.FirstColumn || sourceRow.Value != merge.FirstRow)) continue;
                var header = category.Code == "LABASSS" ? row == 15 : category.Code is not ("LABGRAM" or "LABURIA") && row == 13;
                var tag = header ? "th" : "td";
                html.Append('<').Append(tag).Append(" data-cell=\"").Append(address).Append("\" class=\"value");
                var boldLabel = category.Code switch
                {
                    "LABIMSER" => false,
                    "LABURIA" => address != "E28",
                    "LABCLCH" => address == "A28",
                    "LABHEMA" => address == "D24",
                    "LABSTOE" => false,
                    "LABASSS" => row is < 16 or > 21,
                    _ => true
                };
                if (labels.Contains(address) && boldLabel || category.Code == "LABSTOE" && address == "A14")
                    html.Append(" worksheet-label");
                html.Append('"');
                if (category.Code == "LABURIA" && sheet.CellFormats.TryGetValue(address, out var format))
                {
                    // Right-lane labels share one vertical line: the pregnancy label right-aligns to "Oil Globules"
                    // and its finding centres under the other findings instead of hugging the left edge.
                    // The parasites statement borrows the REMARKS line's plain 9pt left-aligned look.
                    var isStatement = address == "E15";
                    var alignment = address == "E28" ? "right" : address == "F28" ? "center"
                        : isStatement ? "left" : format.HorizontalAlignment;
                    html.Append(" style=\"font-weight:").Append(format.Bold && address is not ("E28" or "E15") ? "bold" : "normal")
                        .Append(";text-align:").Append(alignment).Append(";font-size:")
                        .Append((isStatement ? 9 : format.FontSize).ToString("0.######", CultureInfo.InvariantCulture)).Append("pt\"");
                }
                if (merge.LastColumn > merge.FirstColumn) html.Append(" colspan=\"").Append(merge.LastColumn - merge.FirstColumn + 1).Append('"');
                var rowSpan = merge.LastRow - merge.FirstRow + 1 - omittedRows.Count(omitted => omitted >= merge.FirstRow && omitted <= merge.LastRow);
                if (rowSpan > 1) html.Append(" rowspan=\"").Append(rowSpan).Append('"');
                html.Append('>').Append(markup.GetValueOrDefault(address) ?? Encode(cells.GetValueOrDefault(address)))
                    .Append("</").Append(tag).Append('>');
            }
            html.Append("</tr>");
        }
        return html.Append("</tbody></table>").ToString();
    }

    private static List<(int? Left, int? Right, int? Heading)> UrinalysisLanes()
    {
        // Left row 21 is a workbook spacer and rows 18 and 22 only carry a section heading. Mucus threads and
        // epithelial cells close the left half under pus cells, and the parasites statement takes the right half's
        // own spacer row directly below its label.
        (int? Row, int? Heading)[] left = [(13, null), (14, null), (15, null), (16, null), (19, 18), (20, null),
            (23, 22), (24, null), (25, null), (27, null), (28, null), (17, null), (26, null)];
        int[] right = [16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 15, 27, 28, 29];
        var lanes = new List<(int? Left, int? Right, int? Heading)>();
        for (var index = 0; index < Math.Max(left.Length, right.Length); index++)
            lanes.Add((index < left.Length ? left[index].Row : null, index < right.Length ? right[index] : null,
                index < left.Length ? left[index].Heading : null));
        return lanes;
    }

    private static List<(int? Left, int? Right, int? Heading)> HematologyLanes()
    {
        int[] left = [13, 14, 16, 17, 19, 20, 21, 22, 23, 24, 25, 26];
        int[] right = [13, 14, 16, 17, 18, 19, 21, 24];
        var lanes = new List<(int? Left, int? Right, int? Heading)>();
        for (var index = 0; index < Math.Max(left.Length, right.Length); index++)
            lanes.Add((index < left.Length ? left[index] : null, index < right.Length ? right[index] : null, null));
        return lanes;
    }

    private readonly record struct WorksheetMerge(int FirstColumn, int FirstRow, int LastColumn, int LastRow)
    {
        public bool Contains(int column, int row) => column >= FirstColumn && column <= LastColumn && row >= FirstRow && row <= LastRow;
    }

    private static WorksheetMerge ParseMerge(string text)
    {
        var parts = text.Split(':');
        var first = ParseAddress(parts[0]);
        var last = ParseAddress(parts[^1]);
        return new(first.Column, first.Row, last.Column, last.Row);
    }

    private static (int Column, int Row) ParseAddress(string address)
    {
        var column = 0;
        var index = 0;
        while (index < address.Length && address[index] is >= 'A' and <= 'Z')
            column = column * 26 + address[index++] - 'A' + 1;
        return (column, int.Parse(address.AsSpan(index), CultureInfo.InvariantCulture));
    }

    private static string Address(int column, int row) => ((char)('A' + column - 1)).ToString() + row.ToString(CultureInfo.InvariantCulture);

    private static void AppendSignatories(StringBuilder html, IReadOnlyList<LabSignatory> signatories, bool includeVerifier)
    {
        // Every shown role keeps a blank line so an unassigned report can still be signed by hand.
        html.Append("<section class=\"signatures\" aria-label=\"Signatories\">");
        foreach (var role in LabSignatory.Roles.Where(role => includeVerifier || role != LabSignatory.Verifier))
        {
            var signatory = signatories.FirstOrDefault(item => item.Role == role);
            var isPathologist = role == LabSignatory.Pathologist;
            if (isPathologist && signatory?.Name != LabSignatory.PathologistName) signatory = null;
            var displayRole = LabSignatory.DisplayRoleName(role);
            var isMls = signatory?.UserRoleName == AccountRoles.Mls;
            html.Append("<div class=\"signatory\" aria-label=\"").Append(Encode(displayRole)).Append("\"><div class=\"signature\">");
            if (LabSignatory.ImageType(signatory?.Signature) is { } type)
                html.Append("<img alt=\"").Append(Encode($"{displayRole} signature")).Append("\" src=\"data:").Append(type)
                    .Append(";base64,").Append(Convert.ToBase64String(signatory!.Signature!)).Append("\">");
            html.Append("</div><div class=\"name\">").Append(Encode(isPathologist ? LabSignatory.PathologistName : ReportName(signatory, isMls)))
                .Append("</div><div class=\"license\">PRC License No. ")
                .Append(Encode(isPathologist ? "0057095" : signatory is { UserId: not null } ? signatory.PrcLicenseNumber.Trim() : string.Empty))
                .Append("</div><div class=\"role\">").Append(Encode(displayRole)).Append("</div>");
            html.Append("</div>");
        }
        html.Append("</section>");
    }

    private static string ReportName(LabSignatory? signatory, bool isMls)
    {
        var name = signatory?.Name.Trim() ?? string.Empty;
        if (!isMls || name.Length == 0 || System.Text.RegularExpressions.Regex.IsMatch(name, @"(?:^|[\s,])RMT$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)) return name;
        return name + ", RMT";
    }

    private static string Encode(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);
    private static string Timestamp(DateTime timestamp) => timestamp.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static void AppendFields(StringBuilder html, params (string Label, string Value)[] fields) =>
        AppendFields(html, fields.Select(field => (field.Label, field.Value, 12 / fields.Length, false)).ToArray());

    private static void AppendFields(StringBuilder html, params (string Label, string Value, int Span, bool Bold)[] fields)
    {
        // Twelve logical columns allow single, two-, three- and four-field rows without uneven table columns.
        html.Append("<tr>");
        foreach (var (label, value, span, bold) in fields)
        {
            html.Append("<td colspan=\"").Append(span).Append("\"><span class=\"label\">")
                .Append(Encode(label)).Append("</span><span class=\"value\">");
            if (bold) html.Append("<strong>");
            html.Append(Encode(value));
            if (bold) html.Append("</strong>");
            html.Append("</span></td>");
        }
        html.Append("</tr>");
    }

    private static void AppendCell(StringBuilder html, string value) =>
        html.Append("<td class=\"value\">").Append(Encode(value)).Append("</td>");

    private static string ReferenceRangeHtml(string value)
    {
        var parts = System.Text.RegularExpressions.Regex.Split(value, @"\r\n|\r|\n|[ \t]{2,}(?=[A-Za-z][A-Za-z -]*:)")
            .Select(part => part.Trim()).Where(part => part.Length > 0);
        return "<span class=\"reference-text\">" + Encode(string.Join(" | ", parts)) + "</span>";
    }

    private static void AppendDetail(StringBuilder html, string label, string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        html.Append("<div class=\"detail\"><span class=\"label\">").Append(Encode(label))
            .Append("</span><span class=\"value\">").Append(Encode(value)).Append("</span></div>");
    }

    private static void AppendLogo(StringBuilder html, string fileName, string alt)
    {
        // Only these fixed bundled PNG assets are read; report data never supplies a path or URL.
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        try
        {
            if (!File.Exists(path)) return;
            var bytes = File.ReadAllBytes(path);
            html.Append("<img class=\"logo").Append(fileName == "MSHC_Logo.png" ? " logo-mshc" : string.Empty)
                .Append("\" alt=\"").Append(Encode(alt)).Append("\" src=\"data:image/png;base64,")
                .Append(Convert.ToBase64String(bytes)).Append("\">");
        }
        catch (IOException) { /* An unavailable optional logo must not prevent a saved-data report. */ }
        catch (UnauthorizedAccessException) { /* Bundled assets are optional at this resource boundary. */ }
    }
}
