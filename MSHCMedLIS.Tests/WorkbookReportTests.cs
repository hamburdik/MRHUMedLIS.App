using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MSHCMedLIS.App.Models;
using MSHCMedLIS.App.Services;

public static class WorkbookReportTests
{
    private static readonly (string Code, string Sheet, int LastRow, int Columns)[] Layouts =
    [
        ("LABCLCH", "CHEM", 28, 4), ("LABHEMA", "HEMA", 26, 6), ("LABHGB", "HGB only", 26, 6),
        ("LABURIA", "UA", 30, 6), ("LABSTOE", "STOOL EXAM", 20, 5), ("LABASSS", "SSS", 21, 4),
        ("LABGRAM", "GRAM STAIN", 18, 4), ("LABIMSER", "SERO", 21, 4), ("LABCODP", "SERO", 20, 4)
    ];

    // Pure HTML/model tests: no application startup, login, configuration or database access.
    public static async Task<int> RunAsync()
    {
        var runner = new TestRunner();
        foreach (var layout in Layouts)
        {
            await runner.RunAsync($"Workbook report: {layout.Code} saved fields, merges and column proportions", () =>
            {
                var category = Category(layout.Code);
                var fields = category.Fields;
                var entry = Entry(layout.Code);
                for (var index = 0; index < entry.Results.Count; index++)
                {
                    var row = entry.Results[index];
                    row.Result = "Saved result " + index;
                    row.Unit = fields[index].Unit.Length > 0 ? fields[index].Unit : "saved <unit> & " + index;
                    row.ReferenceRange = $"Saved reference {index} first\nsecond\nthird";
                    row.Description = "Saved <description> & " + index;
                    row.AfbField = "Saved <AFB> & " + index;
                }
                // Emulate persistence: no display-only template metadata; deliberately reverse saved order.
                entry.Results = entry.Results.Select(SavedCopy).Reverse().ToList();
                var html = LabReportHtml.Build(entry);
                var table = Worksheet(html);
                Equal(layout.Sheet, (string?)table.Attribute("data-sheet"), "Worksheet name");
                Check(table.Elements("tbody").Single().Elements("tr").Select(row => (int)row.Attribute("data-row")!)
                    .SequenceEqual(Enumerable.Range(12, layout.LastRow - 11)), "Only the requested result rows are copied.");
                Equal(layout.Columns, table.Element("colgroup")!.Elements("col").Count(), "Column count");
                var widths = Enumerable.Range(1, layout.Columns).Select(column => category.Worksheet.ColumnWidths.GetValueOrDefault(column, 8.43)).ToArray();
                var printedWidths = table.Element("colgroup")!.Elements("col").Select(column => double.Parse(
                    ((string)column.Attribute("style")!)[6..^1], CultureInfo.InvariantCulture)).ToArray();
                for (var index = 0; index < widths.Length; index++)
                    Check(Math.Abs(100 * widths[index] / widths.Sum() - printedWidths[index]) < 0.000001, "Workbook column proportions are preserved.");
                foreach (var mergeText in category.Worksheet.Merges)
                {
                    var parts = mergeText.Split(':');
                    var first = Coordinate(parts[0]);
                    var last = Coordinate(parts[^1]);
                    if (first.Row < 12 || last.Row > layout.LastRow || last.Column > layout.Columns) continue;
                    if (layout.Code == "LABIMSER" && last.Row >= 21)
                    {
                        Equal(3, (int?)Cell(table, "A21").Attribute("colspan"), "Old footer merges become one test-label cell");
                        Equal(1, (int?)Cell(table, "D21").Attribute("colspan") ?? 1, "Row 21 has a separate result cell");
                        Check(!table.Descendants().Any(item => (string?)item.Attribute("data-cell") is "B21" or "C21"), "Old signature anchors cannot overlay the new row.");
                        continue;
                    }
                    var cell = Cell(table, parts[0]);
                    Equal(last.Column - first.Column + 1, (int?)cell.Attribute("colspan") ?? 1, "Column merge " + mergeText);
                    Equal(last.Row - first.Row + 1, (int?)cell.Attribute("rowspan") ?? 1, "Row merge " + mergeText);
                    for (var row = first.Row; row <= last.Row; row++)
                        for (var column = first.Column; column <= last.Column; column++)
                            if (row != first.Row || column != first.Column)
                                Check(!table.Descendants().Any(item => (string?)item.Attribute("data-cell") == Address(column, row)), "Merged interior cells are omitted.");
                }
                foreach (var field in fields)
                {
                    var row = entry.Results.Single(item => item.Test == field.Test);
                    var resultCell = Cell(table, field.ResultCell);
                    Contains(resultCell.Value, row.Result, "Result is mapped by saved test, not saved position");
                    if (layout.Code == "LABSTOE")
                        Equal(row.Unit, Cell(table, field.ResultCell switch { "C18" => "E17", "C20" => "E19", _ => "E" + Coordinate(field.ResultCell).Row }).Value, "Saved fecal unit");
                    else Contains(resultCell.Value, row.Unit, "Saved unit");
                    Contains(field.DescriptionCell is { } description ? Cell(table, description).Value : resultCell.Value, row.Description, "Saved description");
                    Contains(field.AfbCell is { } afb ? Cell(table, afb).Value : resultCell.Value, row.AfbField, "Saved AFB field");
                    if (field.ReferenceCells.Length == 0) Contains(resultCell.Value, row.ReferenceRange, "Reference without a dedicated cell is retained");
                    else Equal(row.ReferenceRange, string.Join("\n", field.ReferenceCells.Select(address => Cell(table, address).Value)), "All saved reference lines");
                }
                Check(!table.Value.Contains("LOIS CAITLIN", StringComparison.Ordinal) && !table.Value.Contains("PRC No.", StringComparison.Ordinal), "Workbook signatories are outside the copied result area.");
                if (layout.Code == "LABGRAM") Equal(entry.Specimen, Cell(table, "B14").Value, "Gram specimen");
            });
            await runner.RunAsync($"Workbook report: empty {layout.Code} displays no test details", () =>
            {
                var html = LabReportHtml.Build(Entry(layout.Code));
                Contains(html, "No test results entered.", "Empty report message");
                Check(!html.Contains("aria-label=\"Saved laboratory results\"", StringComparison.Ordinal), "Empty report has no result table.");
            });
            await runner.RunAsync($"Workbook report: partial {layout.Code} displays only tests with entered data", () =>
            {
                var entry = Entry(layout.Code);
                var entered = entry.Results[0];
                entered.Result = "Entered value";
                var blank = entry.Results[1];
                var html = LabReportHtml.Build(entry);
                Contains(html, "<span class=\"value\">" + WebUtility.HtmlEncode(entered.Test) + "</span>", "Entered test");
                Contains(html, entered.Result, "Entered result");
                Check(!html.Contains("<span class=\"value\">" + WebUtility.HtmlEncode(blank.Test) + "</span>", StringComparison.Ordinal),
                    "Blank test is hidden: " + blank.Test);
                Check(!html.Contains("<th scope=\"col\">Unit</th>", StringComparison.Ordinal), "Empty Unit column is hidden.");
                Check(!html.Contains("<th scope=\"col\">REFERENCE RANGE</th>", StringComparison.Ordinal), "Empty reference-range column is hidden.");
                Check(!html.Contains("class=\"worksheet\"", StringComparison.Ordinal), "Partial reports use the filtered result table.");
                entered.Unit = "mg/dL";
                entered.ReferenceRange = "10-20";
                html = LabReportHtml.Build(entry);
                Contains(html, "<th scope=\"col\">Unit</th>", "Populated Unit column");
                Contains(html, "<th scope=\"col\">REFERENCE RANGE</th>", "Populated reference-range column");
            });
            await runner.RunAsync($"Workbook report: {layout.Code} encodes every saved field", () =>
            {
                const string unsafeText = "<script>alert(\"x\")</script><img src='https://invalid.test' onerror='x'>&";
                var entry = Entry(layout.Code);
                foreach (var row in entry.Results)
                {
                    row.Result = unsafeText;
                    row.Unit = unsafeText;
                    row.ReferenceRange = unsafeText;
                    row.Description = unsafeText;
                    row.AfbField = unsafeText;
                    row.Section = unsafeText;
                }
                var html = LabReportHtml.Build(entry);
                var table = Worksheet(html);
                Contains(html, WebUtility.HtmlEncode(unsafeText), "Encoded text");
                Check(!html.Contains("<script", StringComparison.OrdinalIgnoreCase) && !html.Contains("<img src='https", StringComparison.OrdinalIgnoreCase), "Saved data cannot become markup.");
                foreach (var field in Category(layout.Code).Fields)
                {
                    var result = Cell(table, field.ResultCell);
                    Contains(result.Value, unsafeText, "Encoded result round-trips");
                    Contains(result.Value, "Section" + unsafeText, "Modified saved section is not discarded");
                    Contains(field.DescriptionCell is { } description ? Cell(table, description).Value : result.Value, unsafeText, "Description round-trips");
                    Contains(field.AfbCell is { } afb ? Cell(table, afb).Value : result.Value, unsafeText, "AFB round-trips");
                }
            });
        }

        await runner.RunAsync("Workbook report: retired entry categories retain historical names and saved report mappings", () =>
        {
            foreach (var code in new[] { "LABMAHP", "LABCODP", "LABHGB" })
            {
                Check(!LaboratoryCategory.EntryOptions.Any(category => category.Code == code), "Historical category is not an entry option.");
                var category = Category(code);
                var entry = Entry(code);
                entry.Results = category.CreateRows().ToList();
                for (var index = 0; index < entry.Results.Count; index++)
                    entry.Results[index].Result = $"Historical {code} finding {index}";
                entry.Results = entry.Results.Select(SavedCopy).ToList();
                var html = LabReportHtml.Build(entry);
                Contains(html, "<h3>" + WebUtility.HtmlEncode(category.Name) + "</h3>", "Historical report title remains mapped");
                foreach (var row in entry.Results)
                    Contains(html, WebUtility.HtmlEncode(row.Result), "Historical findings remain printable");
                if (code == "LABMAHP")
                    Contains(html, "<table aria-label=\"Saved laboratory results\">", "Maternal history retains generic saved rows");
                else
                {
                    var table = Worksheet(html);
                    Equal(category.SheetName, (string?)table.Attribute("data-sheet"), "Historical worksheet mapping");
                    if (code == "LABHGB")
                        Equal(entry.Results.Single(row => row.Test == "Hemoglobin").Result, Cell(table, "B14").Value, "Historical Hemoglobin result");
                }
            }
        });
        await runner.RunAsync("Workbook report: editable fecal units remain exact in worksheet cells, including unequal and blank smear units", () =>
        {
            foreach (var (first, second) in new[] { ("/lpf", "/lpf"), ("", ""), ("/edited", ""), ("", "/other"), (" <unit> & /lpf ", " <different> & /hpf ") })
            {
                var entry = Entry("LABSTOE");
                foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
                entry.Results.Single(row => row.Test == "Color").Unit = "  <color unit> &  ";
                entry.Results.Single(row => row.Test == "Consistency").Unit = "";
                entry.Results.Single(row => row.Test == "DIRECT FECAL SMEAR").Unit = first;
                entry.Results.Single(row => row.Test == "DIRECT FECAL SMEAR (additional)").Unit = second;
                entry.Results.Single(row => row.Test == "CELL STRUCTURE").Unit = " <cell unit> & ";
                entry.Results = entry.Results.Select(SavedCopy).Reverse().ToList();
                var before = entry.Results.Select(row => (row.Test, row.Result, row.Unit)).ToArray();
                var table = Worksheet(LabReportHtml.Build(entry));
                Equal("  <color unit> &  ", Cell(table, "E15").Value, "New physical-examination units keep whitespace and encoded text");
                Equal("", Cell(table, "E16").Value, "Blank physical-examination unit");
                Equal(first, Cell(table, "E17").Value, "Primary smear unit is never replaced by a template unit");
                Equal(second, Cell(table, first == second ? "E17" : "E18").Value, "Additional smear retains its own exact unit, even blank");
                Equal(first == second ? 2 : 1, (int?)Cell(table, "E17").Attribute("rowspan") ?? 1, "A shared unit cell is used only for identical saved units");
                Equal(" <cell unit> & ", Cell(table, "E19").Value, "Cell-structure unit is editable too");
                Check(before.SequenceEqual(entry.Results.Select(row => (row.Test, row.Result, row.Unit))), "Worksheet rendering does not mutate saved units or order.");
            }
        });
        await runner.RunAsync("Workbook report: generic fecal rows retain edited and blank units without restoring template defaults", () =>
        {
            foreach (var allBlank in new[] { false, true })
            {
                var entry = Entry("LABSTOE");
                for (var index = 0; index < entry.Results.Count; index++)
                {
                    entry.Results[index].Result = "Saved finding " + index;
                    entry.Results[index].Unit = allBlank || index % 2 == 0 ? "" : " <saved unit> & " + index + " ";
                }
                entry.Results.Single(row => row.Test == "DIRECT FECAL SMEAR (additional)").Test = "Edited saved smear";
                entry.Results = entry.Results.Select(SavedCopy).ToList();
                AssertGeneric(entry);
                var html = LabReportHtml.Build(entry);
                var table = XDocument.Parse(TableFragment(html, "<table aria-label=\"Saved laboratory results\"")).Root!;
                Equal(!allBlank, table.Element("thead")!.Value.Contains("Unit", StringComparison.Ordinal), "Unit column reflects only saved content");
                var printed = table.Element("tbody")!.Elements("tr").Where(row => row.Elements("td").Any()).ToArray();
                Equal(entry.Results.Count, printed.Length, "All generic fecal findings survive");
                for (var index = 0; index < printed.Length; index++)
                {
                    var cells = printed[index].Elements("td").ToArray();
                    Equal(entry.Results[index].Test, cells[0].Value, "Saved generic test order");
                    Equal(entry.Results[index].Result, cells[1].Value, "Saved result stays paired with test");
                    if (!allBlank) Equal(entry.Results[index].Unit, cells[2].Value, "Exact generic unit including blank cells");
                    else Equal(2, cells.Length, "Blank units do not acquire /lpf or /hpf defaults");
                }
            }
        });
        await runner.RunAsync("Workbook report: custom, removed and added skin rows use encoded saved order and preserve descriptions", () =>
        {
            foreach (var edit in new[] { "rename", "remove", "add", "combined" })
            {
                var entry = Entry("LABASSS");
                foreach (var row in entry.Results)
                {
                    row.Result = "Saved <finding> & " + row.Test;
                    row.Description = "Saved <description> & " + row.Test;
                    row.AfbField = "Saved <AFB> & " + row.Test;
                    row.Unit = " <unit> & ";
                    row.ReferenceRange = "Saved <reference>";
                    row.Section = "Saved <skin section> &";
                }
                const string customName = "Custom <script>alert('skin')</script> & site";
                if (edit is "rename" or "combined") entry.Results.Single(row => row.Test == "RIGHT EARLOBE").Test = customName;
                if (edit is "remove" or "combined") entry.Results.RemoveAll(row => row.Test == "LEFT EARLOBE");
                if (edit is "add" or "combined") entry.Results.Insert(entry.Results.FindIndex(row => row.Test == "RESULT"), new LabTestRow
                {
                    Test = "Added <img src='https://invalid.test'> & site", Description = "Description-only <saved> & finding",
                    Unit = "<custom unit>", AfbField = "Custom <AFB>", Section = "Saved <skin section> &"
                });
                entry.Results = entry.Results.Select(SavedCopy).ToList();
                var before = entry.Results.Select(row => (row.Test, row.Result, row.Description, row.AfbField, row.Unit)).ToArray();
                AssertGeneric(entry);
                var html = LabReportHtml.Build(entry);
                var table = XDocument.Parse(TableFragment(html, "<table aria-label=\"Saved laboratory results\"")).Root!;
                var printed = table.Element("tbody")!.Elements("tr").Where(row => row.Elements("td").Any()).ToArray();
                Equal(entry.Results.Count, printed.Length, "Custom and description-only skin findings print exactly once");
                for (var index = 0; index < printed.Length; index++)
                {
                    var cells = printed[index].Elements("td").ToArray();
                    Equal(entry.Results[index].Test, cells[0].Value, "Saved skin test and order");
                    Equal(entry.Results[index].Result, cells[1].Value, "Saved skin result paired with its test");
                    Contains(cells[^1].Value, entry.Results[index].Description, "Exact saved description in its own test row");
                    Contains(cells[^1].Value, entry.Results[index].AfbField, "Exact saved AFB in its own test row");
                }
                if (edit is "rename" or "combined") Check(!printed.Any(row => row.Elements("td").First().Value == "RIGHT EARLOBE"), "Renamed skin labels are never restored.");
                if (edit is "remove" or "combined") Check(!html.Contains("LEFT EARLOBE", StringComparison.Ordinal), "Removed skin rows and their details are never restored.");
                Check(!html.Contains("<script", StringComparison.OrdinalIgnoreCase) && !html.Contains("<img src='https", StringComparison.OrdinalIgnoreCase), "Custom skin fields cannot become executable markup.");
                Check(before.SequenceEqual(entry.Results.Select(row => (row.Test, row.Result, row.Description, row.AfbField, row.Unit))), "Rendering leaves saved skin rows intact.");
            }
        });
        await runner.RunAsync("Workbook report: renamed optional fecal smear preserves saved fields and HTML encoding", () =>
        {
            var entry = Entry("LABSTOE");
            entry.Results = Category("LABSTOE").CreateRows().ToList();
            foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
            var optional = entry.Results.Single(row => row.Test == "DIRECT FECAL SMEAR (additional)");
            optional.Test = "Ova <script>alert(\"test\")</script> & 'custom'";
            optional.Result = "Finding <img src='https://invalid.test' onerror='x'> & \"saved\"";
            optional.Unit = "<unit> & /lpf";
            optional.Section = "DIRECT FECAL SMEAR <saved> & section";
            optional.Description = "Saved <description> & detail";
            optional.ReferenceRange = "Saved <reference> & range";
            Equal(Category("LABSTOE").Fields.Count, entry.Results.Count, "Renaming alone keeps the full base row count");
            entry.Results = entry.Results.Select(SavedCopy).ToList();
            var html = AssertSavedFecalRows(entry);
            Check(!html.Contains("<script", StringComparison.OrdinalIgnoreCase) && !html.Contains("<img src='https", StringComparison.OrdinalIgnoreCase),
                "Custom fecal test names and findings cannot become markup.");
            Check(!html.Contains("DIRECT FECAL SMEAR (additional)", StringComparison.Ordinal), "Printing does not restore the original optional label.");
        });
        await runner.RunAsync("Workbook report: full fecalysis plus added smears preserves saved order before cell structure", () =>
        {
            var entry = Entry("LABSTOE");
            entry.Results = Category("LABSTOE").CreateRows().ToList();
            foreach (var row in entry.Results) row.Result = "Saved base " + row.Test;
            foreach (var name in new[] { "Parasite <one> & \"ova\"", "Parasite <two> & 'cysts'" })
            {
                var added = LaboratoryCategory.CreateAdditionalFecalSmearRow();
                added.Test = name;
                added.Result = "Saved custom finding " + name;
                added.Unit = "<custom> & /lpf";
                entry.Results.Insert(entry.Results.FindIndex(row => row.Test == "CELL STRUCTURE"), added);
            }
            Equal(Category("LABSTOE").Fields.Count + 2, entry.Results.Count, "All base tests and both extra smears are saved");
            Check(Category("LABSTOE").Fields.All(field => entry.Results.Any(row => row.Test == field.Test)), "No base tests were renamed or replaced.");
            entry.Results = entry.Results.Select(SavedCopy).ToList();
            var html = AssertSavedFecalRows(entry);
            Equal("CELL STRUCTURE", entry.Results[^1].Test, "Additional smears precede cell structure");
            Contains(html, "DIRECT FECAL SMEAR</th>", "The saved section heading prints for added smears");
        });
        await runner.RunAsync("Workbook report: removing optional and added fecal smears never restores deleted rows", () =>
        {
            var entry = Entry("LABSTOE");
            entry.Results = Category("LABSTOE").CreateRows().ToList();
            foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
            var added = LaboratoryCategory.CreateAdditionalFecalSmearRow();
            added.Test = "Additional parasite to remove";
            added.Result = "Additional finding to remove";
            entry.Results.Insert(entry.Results.FindIndex(row => row.Test == "CELL STRUCTURE"), added);
            var optional = entry.Results.Single(row => row.Test == "DIRECT FECAL SMEAR (additional)");
            entry.Results.Remove(optional);
            entry.Results = entry.Results.Select(SavedCopy).ToList();
            var html = AssertSavedFecalRows(entry);
            Check(!html.Contains(optional.Test, StringComparison.Ordinal) && !html.Contains(optional.Result, StringComparison.Ordinal),
                "The removed predefined optional smear is not printed.");
            entry.Results.RemoveAll(row => row.Test == added.Test);
            entry.Results = entry.Results.Select(SavedCopy).ToList();
            html = AssertSavedFecalRows(entry);
            Equal(Category("LABSTOE").Fields.Count - 1, entry.Results.Count, "Only the retained base rows remain");
            Check(!html.Contains(added.Test, StringComparison.Ordinal) && !html.Contains(added.Result, StringComparison.Ordinal),
                "The removed added smear is not printed.");
            Check(!html.Contains(optional.Test, StringComparison.Ordinal), "The original optional smear remains removed.");
        });
        await runner.RunAsync("Workbook report: named additional fecal smear with a blank result is omitted", () =>
        {
            foreach (var blank in new[] { "", " \t\r\n" })
            {
                var entry = Entry("LABSTOE");
                entry.Results = Category("LABSTOE").CreateRows().ToList();
                foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
                var expectedTests = entry.Results.Select(row => row.Test).ToArray();
                var added = LaboratoryCategory.CreateAdditionalFecalSmearRow();
                added.Test = "Unreported <parasite> & test";
                added.Result = blank;
                entry.Results.Insert(entry.Results.FindIndex(row => row.Test == "CELL STRUCTURE"), added);
                entry.Results = entry.Results.Select(SavedCopy).ToList();
                var html = LabReportHtml.Build(entry);
                Check(!html.Contains(WebUtility.HtmlEncode(added.Test), StringComparison.Ordinal), "A name, section and unit alone do not constitute a finding.");
                var table = XDocument.Parse(TableFragment(html, "<table aria-label=\"Saved laboratory results\"")).Root!;
                Check(expectedTests.SequenceEqual(table.Element("tbody")!.Elements("tr").Where(row => row.Elements("td").Any())
                    .Select(row => row.Elements("td").First().Value)), "Only entered base tests print, in saved order.");
                Equal(expectedTests.Length + 1, entry.Results.Count, "Report filtering does not remove saved rows.");
            }
        });
        await runner.RunAsync("Workbook report: all eight current SERO labels and saved findings include row 21 without footer artifacts", () =>
        {
            string[] tests = ["HBsAG", "Rapid Syphilisis Test", "HIV 1/2", "Dengue NS1 Antigen", "Dengue IgG", "Dengue IgM", "Typhidot", "Rapid Malaria Test"];
            var entry = Entry("LABIMSER");
            Equal(8, entry.Results.Count, "Eight current serology tests");
            Check(tests.SequenceEqual(entry.Results.Select(row => row.Test)), "Current exact test labels and order");
            for (var index = 0; index < entry.Results.Count; index++) entry.Results[index].Result = "Saved SERO " + index;
            entry.Results = entry.Results.Select(SavedCopy).Reverse().ToList();
            var sheet = Category("LABIMSER").Worksheet;
            var before = sheet.Cells.ToArray();
            var table = Worksheet(LabReportHtml.Build(entry));
            for (var index = 0; index < tests.Length; index++)
            {
                Equal(tests[index], Cell(table, "A" + (index + 14)).Value, "Exact saved test label");
                Equal("Saved SERO " + index, Cell(table, "D" + (index + 14)).Value, "Saved result matched by test, including row 21");
            }
            Equal(3, (int?)Cell(table, "A21").Attribute("colspan"), "New row 21 label replaces the old footer merge");
            Check(!table.Value.Contains("Pathologist", StringComparison.OrdinalIgnoreCase)
                && !table.Value.Contains("Medical Technologist", StringComparison.OrdinalIgnoreCase)
                && !table.Value.Contains("ALCONCEL", StringComparison.OrdinalIgnoreCase)
                && !table.Value.Contains("EHIDIO", StringComparison.OrdinalIgnoreCase)
                && !table.Value.Contains("PRC", StringComparison.OrdinalIgnoreCase), "No bundled row-21 signature or license artifacts survive.");
            Check(before.SequenceEqual(sheet.Cells), "Rendering never edits the bundled worksheet cells.");
            var communicable = Entry("LABCODP");
            foreach (var row in communicable.Results) row.Result = "Saved communicable result";
            table = Worksheet(LabReportHtml.Build(communicable));
            foreach (var row in new[] { 15, 18, 19, 20 })
            {
                Equal("", Cell(table, "A" + row).Value, "Unused communicable label is blank");
                Equal("", Cell(table, "D" + row).Value, "Unused communicable result is blank");
            }
            Check(!table.Descendants().Any(element => (string?)element.Attribute("data-row") == "21"), "Only LABIMSER extends SERO through row 21.");
        });
        await runner.RunAsync("Workbook report: older saved seven-test serology panels keep their exact labels, findings and order", () =>
        {
            string[] tests = ["HBsAg (Hepatitis B Surface Antigen)", "Blood Type", "Dengue NS1 Antigen", "Dengue IgG", "Dengue IgM", "Rapid Syphilis Test", "HIV 1/2"];
            var entry = Entry("LABIMSER");
            entry.Results = tests.Select((test, index) => new LabTestRow
            {
                Test = test, Result = "Historical finding " + index, Unit = "Old <unit> " + index,
                Description = "Historical <description> " + index, ReferenceRange = "Saved old <reference> " + index
            }).Reverse().ToList();
            AssertGeneric(entry);
            var html = LabReportHtml.Build(entry);
            var printed = XDocument.Parse(TableFragment(html, "<table aria-label=\"Saved laboratory results\"")).Root!
                .Element("tbody")!.Elements("tr").Where(row => row.Elements("td").Any()).ToArray();
            Equal(7, printed.Length, "All seven older reference-data tests remain printable");
            for (var index = 0; index < printed.Length; index++)
            {
                Equal(entry.Results[index].Test, printed[index].Elements("td").First().Value, "Original label and saved order, not a renamed current label");
                Equal(entry.Results[index].Result, printed[index].Elements("td").Skip(1).First().Value, "Original result remains paired with its test");
            }
            foreach (var added in new[] { "HBsAG", "Rapid Syphilisis Test", "Typhidot", "Rapid Malaria Test" })
                Check(!html.Contains(">" + added + "<", StringComparison.Ordinal), "Current panel cannot overwrite or add tests to historical panels.");
        });
        foreach (var code in new[] { "LABHEMA", "LABHGB", "LABCLCH" })
            foreach (var sex in new[] { "Female", "Male", "" })
                await runner.RunAsync($"Workbook report: {code} {sex} result positions and saved-only colors", () =>
                {
                    var entry = Entry(code);
                    entry.Sex = sex;
                    foreach (var row in entry.Results) row.Result = "Saved result";
                    var sexFields = Category(code).Fields.Where(field => field.FemaleCell is not null).ToList();
                    foreach (var row in entry.Results.Where(row => sexFields.Any(field => field.Test == row.Test)))
                    {
                        row.Result = "120";
                        row.LowerLimit = sex == "Male" ? "130" : "100";
                        row.UpperLimit = sex == "Male" ? "140" : "110";
                        row.ReferenceRange = "Saved male reference\nSaved female reference";
                    }
                    entry.Results = entry.Results.Select(SavedCopy).ToList();
                    var before = entry.Results.Select(row => (row.LowerLimit, row.UpperLimit, row.ReferenceRange)).ToArray();
                    var table = Worksheet(LabReportHtml.Build(entry));
                    foreach (var field in Category(code).Fields.Where(field => field.FemaleCell is not null))
                    {
                        var active = sex == "Female" ? field.FemaleCell! : field.ResultCell;
                        var inactive = sex == "Female" ? field.ResultCell : field.FemaleCell!;
                        Equal("120", Cell(table, active).Value, "Sex-aware result cell");
                        Equal("", Cell(table, inactive).Value, "Unused alternate result remains empty");
                        Contains(Cell(table, active).ToString(), sex == "Male" ? "value below" : "value above", "Color uses persisted limits");
                    }
                    Check(before.SequenceEqual(entry.Results.Select(row => (row.LowerLimit, row.UpperLimit, row.ReferenceRange))), "Printing never applies current workbook limits or mutates saved rows.");
                    entry.Results.Single(row => row.Test == sexFields[0].Test).LowerLimit = "";
                    entry.Results.Single(row => row.Test == sexFields[0].Test).UpperLimit = "";
                    table = Worksheet(LabReportHtml.Build(entry));
                    var activeCell = sex == "Female" ? sexFields[0].FemaleCell! : sexFields[0].ResultCell;
                    Check(!Cell(table, activeCell).ToString().Contains("value above", StringComparison.Ordinal) &&
                        !Cell(table, activeCell).ToString().Contains("value below", StringComparison.Ordinal), "Reference text never supplies numeric limits.");
                });
        await runner.RunAsync("Workbook report: generic legacy, incomplete, modified, duplicate and extra rows retain saved order and detail", () =>
        {
            foreach (var code in new[] { "", "UNKNOWN", "LABMAHP", "LABCLCH" })
            {
                var entry = Entry(code);
                entry.Results = Enumerable.Range(0, 3).Select(index => new LabTestRow
                {
                    Test = "Legacy <test> " + index, Result = "Legacy result " + index, Unit = "<unit> " + index,
                    ReferenceRange = "Saved <reference>\nsecond " + index, Section = "Saved <section>",
                    Description = "Saved <description> " + index, AfbField = "Saved <AFB> " + index
                }).ToList();
                AssertGeneric(entry);
            }
            var full = Entry("LABCLCH");
            foreach (var row in full.Results) row.Result = "Saved " + row.Test;
            full.Results.RemoveAt(0);
            AssertGeneric(full);
            full = Entry("LABCLCH");
            foreach (var row in full.Results) row.Result = "Saved " + row.Test;
            full.Results[0].Test = "Edited test";
            AssertGeneric(full);
            full = Entry("LABCLCH");
            foreach (var row in full.Results) row.Result = "Saved " + row.Test;
            full.Results[0].Test = full.Results[1].Test;
            AssertGeneric(full, ordered: false);
            full = Entry("LABCLCH");
            foreach (var row in full.Results) row.Result = "Saved " + row.Test;
            full.Results.Add(new() { Test = "Extra saved test", Result = "Extra result", Description = "Extra description", AfbField = "Extra AFB", Unit = "Extra unit", ReferenceRange = "Extra reference" });
            AssertGeneric(full);
        });
        await runner.RunAsync("Workbook report: letterhead and saved patient layout match workbook metadata", () =>
        {
            var entry = Entry("LABCLCH");
            entry.PatientId = "Saved <ID>";
            entry.PatientName = "Unsplit <Patient> & Name";
            entry.PatientAddress = "Saved <address>";
            entry.CivilStatus = "Saved <status>";
            entry.PhysicianId = "Saved <physician>";
            entry.Specimen = "Saved <specimen>";
            entry.Sex = "Female <sex>";
            var html = LabReportHtml.Build(entry);
            foreach (var text in new[] { "Municipality of Malungon", "Municipal Health Office", "MALUNGON SUPER HEALTH CENTER",
                "Sitio Lamcanal, Malandag, Malungon, Sarangani Province", "malungonsuperhealthcenter@gmail.com",
                "DOH Accredited (License No. 12-0025-2628-PCF-1)" }) Contains(html, text, "Workbook letterhead");
            foreach (var value in new[] { entry.PatientId, entry.PatientName, entry.PatientAddress, entry.CivilStatus, entry.PhysicianId, entry.Specimen, entry.Sex })
                Contains(html, WebUtility.HtmlEncode(value), "Encoded saved patient metadata");
            var patient = XDocument.Parse(TableFragment(html, "<table class=\"patient\"")).Root!;
            var rows = patient.Descendants("tr").ToArray();
            var labels = rows.Select(row => row.Descendants("span").Where(span => (string?)span.Attribute("class") == "label").Select(span => span.Value).ToArray()).ToArray();
            Check(labels[0].SequenceEqual(new[] { "Patient ID", "Age/Sex" }) && labels[1].SequenceEqual(new[] { "Name", "Civil status" }) &&
                labels[2].SequenceEqual(new[] { "Birthdate", "Date & Time Collected" }) && labels[3].SequenceEqual(new[] { "Address", "Date & Time Released" }) &&
                labels[4].SequenceEqual(new[] { "Requesting Physician", "Specimen" }), "Patient details use the requested left and right report portions.");
            Check(rows.SelectMany(row => row.Elements("td")).All(cell => (string?)cell.Attribute("colspan") == "6"), "Patient details use equal-width portions.");
            Contains(html, ".result-divider { border-top: 1.5px solid #111; margin: 2mm 0 1.5mm; }", "Spaced patient-to-results divider style");
            Contains(html, "</tbody></table><div class=\"result-divider\" role=\"separator\"></div>", "Divider follows Requesting Physician and Specimen");
            Contains(html, "<title>Laboratory Test Report</title>", "Document title");
            Contains(html, "<h2>Laboratory Test Report</h2>", "Visible report title");
            Check(!html.Contains("Laboratory Result Form", StringComparison.Ordinal), "Previous report title is removed.");
            Contains(patient.Value, "36 / Female <sex>", "Age is computed at collection, before the birthday");
            Contains(patient.Value, "1987-06-23", "Saved birthdate");
            Contains(patient.Value, "2024-04-15 09:15", "Minute-precision collection timestamp");
            Contains(patient.Value, "2024-04-15 13:45", "Minute-precision release timestamp");
            entry.DateTimeReleased = null;
            Contains(LabReportHtml.Build(entry), "Not yet released", "Unreleased value");
        });
        await runner.RunAsync("Workbook report: fixed/account-linked signatures and verifier switch are unchanged across layouts", () =>
        {
            var signatures = new List<LabSignatory>
            {
                new() { Role = LabSignatory.Pathologist, Name = "Workbook replacement", Signature = [0xFF, 0xD8, 0xFF, 0x44] },
                new() { Role = LabSignatory.Examiner, Name = "Saved <examiner>", UserId = 42, PrcLicenseNumber = "0012345", UserRoleName = AccountRoles.Mls, Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x42] },
                new() { Role = LabSignatory.Verifier, Name = "Saved <verifier>", UserId = 43, PrcLicenseNumber = "0076543", UserRoleName = AccountRoles.Mls, Signature = [0xFF, 0xD8, 0xFF, 0x43] }
            };
            foreach (var includeVerifier in new[] { true, false })
            {
                var generic = Entry("UNKNOWN");
                generic.Signatories = signatures;
                var expected = Footer(LabReportHtml.Build(generic, includeVerifier));
                foreach (var layout in Layouts)
                {
                    var entry = Entry(layout.Code);
                    entry.Signatories = signatures;
                    var html = LabReportHtml.Build(entry, includeVerifier);
                    Equal(expected, Footer(html), "The exact existing footer is shared by worksheet and generic reports");
                    Contains(html, $"{LabSignatory.PathologistName}</div><div class=\"license\">PRC License No. 0057095</div><div class=\"role\">Pathologist</div>", "Fixed pathologist identity");
                    Contains(html, "Saved &lt;examiner&gt;, RMT</div><div class=\"license\">PRC License No. 0012345</div><div class=\"role\">Examiner</div>", "Account-linked examiner");
                    Contains(html, Convert.ToBase64String(signatures[1].Signature!), "Exact examiner signature bytes");
                    Check(html.Contains("Saved &lt;verifier&gt;, RMT</div><div class=\"license\">PRC License No. 0076543</div><div class=\"role\">Validator</div>", StringComparison.Ordinal) == includeVerifier &&
                        html.Contains(Convert.ToBase64String(signatures[2].Signature!), StringComparison.Ordinal) == includeVerifier, "Verifier identity/license/role/signature follow the switch together.");
                    Check(!html.Contains("Workbook replacement", StringComparison.Ordinal) && !html.Contains("0072844", StringComparison.Ordinal) &&
                        !html.Contains(Convert.ToBase64String(signatures[0].Signature!), StringComparison.Ordinal), "No sample staff/license or mismatched pathologist signature leaks.");
                }
            }
            signatures[0].Name = LabSignatory.PathologistName;
            var signed = Entry("LABCLCH");
            signed.Signatories = signatures;
            Contains(LabReportHtml.Build(signed), Convert.ToBase64String(signatures[0].Signature!), "Matching fixed pathologist signature retained");
            signatures[1].PrcLicenseNumber = "<license>&";
            Contains(LabReportHtml.Build(signed), "PRC License No. &lt;license&gt;&amp;", "Encoded account license");
            signatures[1].UserId = null;
            Check(!LabReportHtml.Build(signed).Contains("&lt;license&gt;&amp;", StringComparison.Ordinal), "Unlinked license is not printed.");
        });
        await runner.RunAsync("Workbook report: readable screen and print text with the health center logo", () =>
        {
            var html = LabReportHtml.Build(Entry("LABHEMA"));
            var logo = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "MSHC_Logo.png"));
            Contains(html, "alt=\"Malungon Super Health Center\" src=\"data:image/png;base64," + Convert.ToBase64String(logo), "Bundled MSHC logo is embedded");
            Check(!html.Contains("alt=\"Department of Health\"", StringComparison.Ordinal), "Previous DOH logo is not rendered.");
            Contains(html, "color: #111; background: #fff; font: 9pt", "Opaque high-contrast print text");
            Contains(html, "font-size: 10.5pt;", "Larger screen preview text");
            Check(!html.Contains("6.5pt", StringComparison.Ordinal) && !html.Contains("7.5pt", StringComparison.Ordinal), "Tiny report labels are removed.");
            Contains(html, ".below { color: #004ED6; }", "Below-range blue is unchanged");
            Contains(html, ".above { color: #D11A1A; }", "Above-range red is unchanged");
        });
        await runner.RunAsync("Workbook report: MSHC logo is larger than the seal across every category and legacy layout", () =>
        {
            foreach (var code in LaboratoryCategory.All.Select(category => category.Code).Append("LEGACY"))
            {
                var html = LabReportHtml.Build(Entry(code));
                Contains(html, ".logo { width: 20mm; height: 20mm; object-fit: contain; flex-shrink: 0; }", "Seal size is retained without shrinking");
                Contains(html, ".logo-mshc { width: 25mm; height: 25mm; }", "MSHC logo is 25 percent larger on screen and in print");
                Contains(html, "<img class=\"logo\" alt=\"Municipality of Malungon\"", "Seal uses its original size");
                Contains(html, "<img class=\"logo logo-mshc\" alt=\"Malungon Super Health Center\"", "Only MSHC uses the larger size");
            }
        });
        Console.WriteLine($"Workbook report results: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
    }

    private static LaboratoryCategory Category(string code) => LaboratoryCategory.All.Single(category => category.Code == code);

    private static LabEntryRecord Entry(string code) => new()
    {
        LaboratoryCode = code, PatientName = "Saved patient", PatientId = "Saved ID", PatientAddress = "Saved address",
        DateOfBirth = new DateTime(1987, 6, 23), DateTimeReceived = new DateTime(2024, 4, 15, 9, 15, 0),
        DateTimeReleased = new DateTime(2024, 4, 15, 13, 45, 0), Specimen = "Saved specimen",
        Results = LaboratoryCategory.All.FirstOrDefault(category => category.Code == code)?.Fields
            .Select(field => new LabTestRow { Test = field.Test, Section = field.Section }).ToList() ?? []
    };

    private static LabTestRow SavedCopy(LabTestRow row) => new()
    {
        Test = row.Test, Section = row.Section, Result = row.Result, Unit = row.Unit, ReferenceRange = row.ReferenceRange,
        LowerLimit = row.LowerLimit, UpperLimit = row.UpperLimit, Description = row.Description, AfbField = row.AfbField
    };

    private static void AssertGeneric(LabEntryRecord entry, bool ordered = true)
    {
        var html = LabReportHtml.Build(entry);
        Check(!html.Contains("<table class=\"worksheet\"", StringComparison.Ordinal), "Nonmatching test sets use the generic saved-row renderer.");
        var previous = -1;
        foreach (var row in entry.Results)
        {
            var current = html.IndexOf(WebUtility.HtmlEncode(row.Test), StringComparison.Ordinal);
            if (ordered) Check(current > previous, "Saved row order is preserved.");
            previous = current;
            foreach (var value in new[] { row.Test, row.Section, row.Result, row.Unit, row.ReferenceRange, row.Description, row.AfbField })
                Contains(html, WebUtility.HtmlEncode(value), "No generic saved text is dropped");
        }
    }

    private static string AssertSavedFecalRows(LabEntryRecord entry)
    {
        AssertGeneric(entry);
        var html = LabReportHtml.Build(entry);
        var table = XDocument.Parse(TableFragment(html, "<table aria-label=\"Saved laboratory results\"")).Root!;
        var printed = table.Element("tbody")!.Elements("tr").Where(row => row.Elements("td").Any()).ToArray();
        Equal(entry.Results.Count, printed.Length, "Every saved fecal finding prints exactly once");
        var expectedSections = new List<string>();
        string? section = null;
        for (var index = 0; index < entry.Results.Count; index++)
        {
            var saved = entry.Results[index];
            var cells = printed[index].Elements("td").ToArray();
            Equal(saved.Test, cells[0].Value, "Saved fecal test and order");
            Equal(saved.Result, cells[1].Value, "Saved fecal result stays with its test");
            Equal(saved.Unit, cells[2].Value, "Saved fecal unit stays with its test");
            if (saved.Section.Length > 0 && saved.Section != section) expectedSections.Add(saved.Section);
            section = saved.Section;
        }
        Check(expectedSections.SequenceEqual(table.Element("tbody")!.Elements("tr")
            .Where(row => (string?)row.Attribute("class") == "group").Select(row => row.Element("th")!.Value)),
            "Saved fecal sections are decoded intact and printed in order.");
        return html;
    }

    private static XElement Worksheet(string html) => XDocument.Parse(Regex.Replace(
        TableFragment(html, "<table class=\"worksheet\""), "<col ([^>]+)>", "<col $1 />")).Root!;

    private static string TableFragment(string html, string opening)
    {
        var start = html.IndexOf(opening, StringComparison.Ordinal);
        Check(start >= 0, "Expected table exists: " + opening);
        var end = html.IndexOf("</table>", start, StringComparison.Ordinal);
        Check(end >= 0, "Expected table is closed.");
        return html[start..(end + 8)];
    }

    private static XElement Cell(XElement table, string address) => table.Descendants().Single(item => (string?)item.Attribute("data-cell") == address);
    private static (int Column, int Row) Coordinate(string address) => (address[0] - 'A' + 1, int.Parse(address[1..], CultureInfo.InvariantCulture));
    private static string Address(int column, int row) => ((char)('A' + column - 1)).ToString() + row.ToString(CultureInfo.InvariantCulture);
    private static string Footer(string html) => html[html.IndexOf("<section class=\"signatures\"", StringComparison.Ordinal)..];
    private static void Contains(string actual, string expected, string message) => Check(actual.Contains(expected, StringComparison.Ordinal), message);
    private static void Equal<T>(T expected, T actual, string message) => Check(EqualityComparer<T>.Default.Equals(expected, actual), message + $": expected '{expected}', actual '{actual}'.");
    private static void Check(bool condition, string message) { if (!condition) throw new TestFailure(message); }
}
