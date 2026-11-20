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
        ("LABURIA", "UA", 29, 6), ("LABSTOE", "STOOL EXAM", 21, 5), ("LABASSS", "SSS", 23, 4),
        ("LABGRAM", "GRAM STAIN", 17, 4), ("LABIMSER", "SERO", 22, 4), ("LABCODP", "SERO", 20, 4)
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
                var compact = layout.Code is "LABCLCH" or "LABHEMA" or "LABHGB";
                int[] omitted = layout.Code switch { "LABCLCH" => [17, 20, 23, 25, 27], "LABHEMA" or "LABHGB" => [15], "LABASSS" => [14], _ => [] };
                // Urinalysis and hematology renumber their lanes: the blank workbook rows are gone and the two section headings join the findings below them.
                var expectedRows = layout.Code switch
                {
                    "LABURIA" => Enumerable.Range(13, 15),
                    "LABHEMA" => Enumerable.Range(13, 12),
                    _ => Enumerable.Range(13, layout.LastRow - 12).Except(omitted)
                };
                Check(table.Elements("tbody").Single().Elements("tr").Select(row => (int)row.Attribute("data-row")!)
                    .SequenceEqual(expectedRows), "Only result rows remain, without redundant heading and alternate-reference rows.");
                Equal(layout.Columns, table.Element("colgroup")!.Elements("col").Count(), "Column count");
                if (compact && layout.Code != "LABCLCH")
                    Check(table.Element("colgroup")!.Elements("col").All(column => column.Attribute("style") is null), "Compact columns size from their contents, not workbook percentages.");
                else
                {
                    var widths = Enumerable.Range(1, layout.Columns).Select(column => category.Worksheet.ColumnWidths.GetValueOrDefault(column, 8.43)).ToArray();
                    if (layout.Code == "LABASSS")
                    {
                        // The skin slit smear sheet trades seven description units for the BACTERIOLOGICAL INDEX heading.
                        widths[1] -= 7;
                        widths[2] += 7;
                    }
                    if (layout.Code == "LABCLCH")
                    {
                        widths[1] = widths.Skip(2).Sum() * (0.4 / 0.6) - widths[0];
                    }
                    if (layout.Code is "LABIMSER" or "LABSTOE")
                    {
                        // The RESULT column is pulled left to the patient block's Specimen label; the spacer column funds it.
                        const double TableWidthPx = 755.52;
                        const double ResultLeftPx = 378.48;
                        var resultIndex = layout.Code == "LABIMSER" ? 3 : 2;
                        var total = widths.Sum();
                        var deltaUnits = (widths.Take(resultIndex).Sum() / total * TableWidthPx - ResultLeftPx) * total / TableWidthPx;
                        widths[1] -= deltaUnits;
                        widths[resultIndex] += deltaUnits;
                    }
                    var printedWidths = table.Element("colgroup")!.Elements("col").Select(column => double.Parse(
                        ((string)column.Attribute("style")!)[6..^1], CultureInfo.InvariantCulture)).ToArray();
                    for (var index = 0; index < widths.Length; index++)
                        Check(Math.Abs(100 * widths[index] / widths.Sum() - printedWidths[index]) < 0.000001, "Other workbook column proportions are preserved.");
                }
                foreach (var mergeText in category.Worksheet.Merges)
                {
                    var parts = mergeText.Split(':');
                    var first = Coordinate(parts[0]);
                    var last = Coordinate(parts[^1]);
                    if (first.Row < 13 || last.Row > layout.LastRow || last.Column > layout.Columns || omitted.Contains(first.Row)) continue;
                    if (layout.Code == "LABASSS" && first.Row == 13 || layout.Code == "LABHEMA" && mergeText == "E24:F26") continue;
                    if (layout.Code == "LABHEMA" && mergeText is "D21:D22" or "E21:F22")
                    {
                        var bloodTypeCell = Cell(table, parts[0]);
                        Equal(mergeText == "E21:F22" ? 2 : 1, (int?)bloodTypeCell.Attribute("colspan") ?? 1, "Blood Type uses one compact output lane");
                        Equal(1, (int?)bloodTypeCell.Attribute("rowspan") ?? 1, "Blood Type cannot overlap the remarks lane");
                        continue;
                    }
                    // Urinalysis drops each half's own blank lanes, so a merge only prints when its half keeps that row.
                    if (layout.Code == "LABURIA" && (first.Column <= 4 && first.Row is 21 || first.Column >= 5 && first.Row is 15)) continue;
                    if (layout.Code == "LABURIA" && first.Row is 18 or 19 or 22 or 23)
                    {
                        // A section heading takes column A, so both workbook label cells keep only their own column.
                        Equal(1, (int?)Cell(table, parts[0]).Attribute("colspan") ?? 1, "Heading lanes split the merged label cell " + mergeText);
                        continue;
                    }
                    if (layout.Code == "LABIMSER" && last.Row >= 21)
                    {
                        Equal(3, (int?)Cell(table, "A21").Attribute("colspan"), "Old footer merges become one test-label cell");
                        Equal(1, (int?)Cell(table, "D21").Attribute("colspan") ?? 1, "Row 21 has a separate result cell");
                        Check(!table.Descendants().Any(item => (string?)item.Attribute("data-cell") is "B21" or "C21"), "Old signature anchors cannot overlay the new row.");
                        continue;
                    }
                    var cell = Cell(table, parts[0]);
                    Equal(last.Column - first.Column + 1, (int?)cell.Attribute("colspan") ?? 1, "Column merge " + mergeText);
                    Equal(last.Row - first.Row + 1 - omitted.Count(row => row >= first.Row && row <= last.Row), (int?)cell.Attribute("rowspan") ?? 1, "Row merge shrinks around removed reference rows " + mergeText);
                    for (var row = first.Row; row <= last.Row; row++)
                        for (var column = first.Column; column <= last.Column; column++)
                            if (row != first.Row || column != first.Column)
                                Check(!table.Descendants().Any(item => (string?)item.Attribute("data-cell") == Address(column, row)), "Merged interior cells are omitted.");
                }
                foreach (var field in fields)
                {
                    var row = entry.Results.Single(item => item.Test == field.Test);
                    var resultCell = Cell(table, ReportResultCell(layout.Code, field));
                    Contains(resultCell.Value, row.Result, "Result is mapped by saved test, not saved position");
                    if (layout.Code == "LABSTOE")
                        Equal(row.Unit, Cell(table, field.ResultCell switch { "C18" => "E17", "C20" => "E19", _ => "E" + Coordinate(field.ResultCell).Row }).Value, "Saved fecal unit");
                    else if (layout.Code == "LABURIA")
                        Check(!resultCell.Value.Contains(row.Unit, StringComparison.Ordinal), "Urinalysis units are not printed");
                    else Contains(resultCell.Value, row.Unit, "Saved unit");
                    if (layout.Code == "LABURIA" && field.DescriptionCell is null)
                        // A row without a remarks line of its own prints only its finding; the saved text is dropped.
                        Check(!resultCell.Descendants("div").Any(detail => detail.Value.Contains(row.Description, StringComparison.Ordinal)),
                            "Urinalysis rows without a remarks line print no description");
                    else
                        Contains(field.DescriptionCell is { } description ? Cell(table, description).Value : resultCell.Value, row.Description, "Saved description");
                    Contains(field.AfbCell is { } afb ? Cell(table, afb).Value : resultCell.Value, row.AfbField, "Saved AFB field");
                    if (field.ReferenceCells.Length == 0) Contains(resultCell.Value, row.ReferenceRange, "Reference without a dedicated cell is retained");
                    else if (compact) Equal(row.ReferenceRange.Replace("\n", " | "), Cell(table, field.ReferenceCells[0]).Value, "Every saved reference line shares the first reference cell");
                    else Equal(row.ReferenceRange, string.Join("\n", field.ReferenceCells.Select(address => Cell(table, address).Value)), "All saved reference lines");
                }
                Check(!table.Value.Contains("LOIS CAITLIN", StringComparison.Ordinal) && !table.Value.Contains("PRC No.", StringComparison.Ordinal), "Workbook signatories are outside the copied result area.");
                if (layout.Code == "LABGRAM") Check(!table.Value.Contains(entry.Specimen, StringComparison.Ordinal), "Gram specimen is not repeated in the result area");
            });
            await runner.RunAsync($"Workbook report: empty {layout.Code} displays no test details", () =>
            {
                var html = LabReportHtml.Build(Entry(layout.Code));
                Contains(html, "No test results entered.", "Empty report message");
                Check(!html.Contains("aria-label=\"Saved laboratory results\"", StringComparison.Ordinal), "Empty report has no result table.");
            });
            if (layout.Code != "LABURIA")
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
                    var result = Cell(table, ReportResultCell(layout.Code, field));
                    Contains(result.Value, unsafeText, "Encoded result round-trips");
                    Contains(result.Value, "Section" + unsafeText, "Modified saved section is not discarded");
                    Contains(field.DescriptionCell is { } description ? Cell(table, description).Value : result.Value, unsafeText, "Description round-trips");
                    Contains(field.AfbCell is { } afb ? Cell(table, afb).Value : result.Value, unsafeText, "AFB round-trips");
                }
            });
        }

        foreach (var (code, bold) in new[] { ("LABGRAM", false), ("LABCLCH", false), ("LABHEMA", true), ("LABHGB", true) })
            await runner.RunAsync($"Workbook report: {code} REMARKS values keep their requested weight without changing saved characters", () =>
            {
                foreach (var value in new[] { "Mixed CASE remark", "123.45", "  aB <5 & >2 +/% #µ  \nNext line" })
                {
                    var entry = Entry(code);
                    foreach (var row in entry.Results) row.Result = "Other finding";
                    entry.Results.Single(row => row.Test == "REMARKS").Result = value;
                    entry.Results = entry.Results.Select(SavedCopy).ToList();
                    var before = System.Text.Json.JsonSerializer.Serialize(entry.Results);
                    var html = LabReportHtml.Build(entry);
                    var table = Worksheet(html);
                    var cell = Cell(table, ReportResultCell(code, Category(code).Fields.Single(field => field.Test == "REMARKS")));
                    var result = cell.Descendants("span").SingleOrDefault(span => ((string?)span.Attribute("class"))?.Split(' ').Contains("remarks-value") == true);
                    Contains(html, ".remarks-value { font-weight: bold; }", "Bold applies to screen and print");
                    if (bold)
                    {
                        Check(result is not null, "Remarks finding keeps its bold printing");
                        Equal(value, result!.Value, "Entire remarks value retains case, whitespace and symbols");
                    }
                    else
                    {
                        Check(result is null, "Remarks finding prints in normal weight");
                        Equal(value, cell.Descendants("span").First().Value, "Entire remarks value retains case, whitespace and symbols");
                    }
                    Equal(bold ? 1 : 0, table.Descendants().Count(element => ((string?)element.Attribute("class"))?.Split(' ').Contains("remarks-value") == true),
                        "Only the remarks value is restyled");
                    Equal(before, System.Text.Json.JsonSerializer.Serialize(entry.Results), "Rendering never mutates saved results");
                }
            });
        foreach (var (code, bold) in new[]
                 {
                     ("LABGRAM", false), ("LABCLCH", false), ("LABHEMA", true), ("LABHGB", true), ("LABURIA", true),
                     ("LABSTOE", false), ("LABASSS", false), ("LABIMSER", false), ("LABMAHP", false), ("LABCODP", false), ("LEGACY", false)
                 })
            await runner.RunAsync($"Workbook report: partial and historical {code} remarks use only the requested bold scope", () =>
            {
                var entry = Entry(code);
                const string value = "MiXeD <saved & unchanged> 123.45 +/% #";
                entry.Results = [new() { Test = "REMARKS", Result = value }, new() { Test = "Other", Result = "Other 123" }];
                var html = LabReportHtml.Build(entry);
                var table = XDocument.Parse(TableFragment(html, "<table aria-label=\"Saved laboratory results\"")).Root!;
                var cells = table.Element("tbody")!.Elements("tr").Select(row => row.Elements("td").ElementAt(1)).ToArray();
                Equal(value, cells[0].Value, "Historical remarks are preserved exactly");
                Equal(bold, ((string?)cells[0].Attribute("class"))?.Split(' ').Contains("remarks-value") == true, "Only specified laboratories have bold remarks");
                Check(!((string?)cells[1].Attribute("class"))!.Contains("remarks-value", StringComparison.Ordinal), "Other results keep their styling");
                Equal(value, entry.Results[0].Result, "Stored remarks remain unchanged");
            });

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
            Equal("CELL STRUCTURE", entry.Results[^2].Test, "Additional smears precede cell structure");
            Equal("REMARKS", entry.Results[^1].Test, "The remarks line still closes the saved order");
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
        await runner.RunAsync("Workbook report: all nine current SERO labels and saved findings include rows 21 and 22 without footer artifacts", () =>
        {
            string[] tests = ["HBsAG", "Rapid Syphilis Test", "HIV 1/2", "Dengue NS1 Antigen", "Dengue IgG", "Dengue IgM", "Typhidot", "Rapid Malaria Test", "REMARKS"];
            var entry = Entry("LABIMSER");
            Equal(9, entry.Results.Count, "Eight current serology tests and the closing remarks line");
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
            foreach (var row in new[] { 15, 19, 20 })
            {
                Equal("", Cell(table, "A" + row).Value, "Unused communicable label is blank");
                Equal("", Cell(table, "D" + row).Value, "Unused communicable result is blank");
            }
            Equal("REMARKS", Cell(table, "A18").Value, "The communicable remarks line names its own row");
            Equal("Saved communicable result", Cell(table, "D18").Value, "Communicable remarks print the saved finding");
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
        await runner.RunAsync("Compact reports: sex-specific reference ranges share one row without changing saved values", () =>
        {
            foreach (var code in new[] { "LABHEMA", "LABHGB", "LABCLCH" })
                foreach (var sex in new[] { "Female", "Male", "" })
                {
                    var entry = Entry(code);
                    entry.Sex = sex;
                    foreach (var row in entry.Results) row.Result = "Saved finding";
                    var field = Category(code).Fields.First(item => item.FemaleCell is not null);
                    var saved = entry.Results.Single(row => row.Test == field.Test);
                    saved.Result = "125";
                    saved.ReferenceRange = "Male=140-170 g/L\r\nFemale=120-140 g/L";
                    var before = saved.ReferenceRange;
                    var table = Worksheet(LabReportHtml.Build(entry));
                    Equal("Male=140-170 g/L | Female=120-140 g/L", Cell(table, field.ReferenceCells[0]).Value, "Inline references use only a text pipe separator");
                    Equal("125", Cell(table, field.ResultCell).Value, "The saved result stays alongside both ranges for every sex");
                    // Hematology uses a two-lane layout where data-row is the output row index, not the source workbook row.
                    if (code != "LABHEMA")
                        Check(!table.Descendants("tr").Any(row => (int?)row.Attribute("data-row") == Coordinate(field.FemaleCell!).Row), "The redundant alternate-sex row is removed");
                    else
                        Check(!table.Descendants().Any(item => ((string?)item.Attribute("data-cell"))?.EndsWith(Coordinate(field.FemaleCell!).Row.ToString()) == true),
                            "The redundant alternate-sex row is removed (hematology two-lane)");
                    Equal(before, saved.ReferenceRange, "Formatting never rewrites saved references");
                }
        });
        await runner.RunAsync("Compact reports: partial chemistry ranges retain all labelled intervals and encoded text", () =>
        {
            var entry = Entry("LABCLCH");
            var saved = entry.Results.Single(row => row.Test == "Fasting Blood Glucose");
            saved.Result = "95";
            saved.ReferenceRange = "Normal: <100 mg/dL        Pre-diabetes: 100-125 mg/dL\nDiabetes: >125 mg/dL\r\n\r\nSaved <note> & qualifier";
            var before = saved.ReferenceRange;
            var table = XDocument.Parse(TableFragment(LabReportHtml.Build(entry), "<table aria-label=\"Saved laboratory results\"")).Root!;
            var reference = table.Descendants("td").Single(cell => (string?)cell.Attribute("class") == "reference-range");
            Equal("Normal: <100 mg/dL | Pre-diabetes: 100-125 mg/dL | Diabetes: >125 mg/dL | Saved <note> & qualifier", reference.Value, "All saved reference intervals survive compact formatting");
            Equal(before, saved.ReferenceRange, "The source reference is unchanged");
        });
        await runner.RunAsync("Report headings: every category includes its laboratory name and omits the redundant findings row", () =>
        {
            foreach (var category in LaboratoryCategory.All)
            {
                var entry = Entry(category.Code);
                foreach (var row in entry.Results) row.Result = "Saved finding";
                var html = LabReportHtml.Build(entry);
                Contains(html, "<h3>" + WebUtility.HtmlEncode(category.Name) + "</h3>", "Laboratory type is present, including URINALYSIS");
                Check(!html.Contains("data-row=\"12\"", StringComparison.Ordinal), "The redundant worksheet heading row is not emitted");
                Check(!Regex.IsMatch(html, @">\s*FINDINGS\s*:?\s*<", RegexOptions.IgnoreCase), "No static FINDINGS label remains");
                Equal(1, Regex.Matches(html, "role=\"separator\"").Count, "Exactly one patient/results separator remains");
            }
        });
        await runner.RunAsync("Report tables: result grids are borderless while the patient separator and signatures remain", () =>
        {
            var html = LabReportHtml.Build(Entry("LABCLCH"));
            var cells = Regex.Match(html, @"th, td\s*\{([^}]+)\}").Groups[1].Value;
            Contains(cells, "border: none;", "All default result cells are borderless");
            Check(!Regex.IsMatch(html, @"\.worksheet[^{}]*\{[^}]*border-(top|bottom):"), "Worksheet headings cannot draw a duplicate separator");
            Contains(html, ".result-divider { border-top:", "The single patient/results separator remains");
            Contains(html, ".signatory .name {", "Signature name lines remain");
        });
        await runner.RunAsync("Gram stain: updated Excel layout starts with result and omits duplicate specimen", () =>
        {
            var entry = Entry("LABGRAM");
            entry.Specimen = "Whole blood";
            entry.Results.Single(row => row.Test == "RESULT").Result = "Saved <finding> & result";
            entry.Results.Single(row => row.Test == "REMARKS").Result = "Saved <remarks> & note";
            entry.Results = entry.Results.Select(SavedCopy).Reverse().ToList();
            var html = LabReportHtml.Build(entry);
            var table = Worksheet(html);
            Equal("RESULT:", Cell(table, "A13").Value, "Result is the first worksheet label");
            Equal("Saved <finding> & result", Cell(table, "B13").Value, "Saved result uses the updated Excel anchor");
            Equal("REMARKS:", Cell(table, "A16").Value, "Remarks move up with the template");
            Equal("Saved <remarks> & note", Cell(table, "B16").Value, "Saved remarks use the updated Excel anchor");
            Check(!table.Value.Contains("SPECIMEN:", StringComparison.OrdinalIgnoreCase) && !table.Value.Contains(entry.Specimen, StringComparison.Ordinal),
                "No separate specimen label or value remains in the result area");
            Equal(1, Regex.Matches(html, "Whole blood").Count, "Specimen remains only in the patient-details section");
            Check(!table.Descendants("finding").Any() && !table.Descendants("remarks").Any(), "Saved findings stay encoded");
        });
        await runner.RunAsync("Patient details: the selected specimen type stays bold in full, partial and empty reports of every laboratory", () =>
        {
            foreach (var code in new[] { "LABGRAM", "LABURIA", "LABCLCH" })
                foreach (var filled in new[] { 0, 1, 2 })
                {
                    var entry = Entry(code);
                    entry.Specimen = "Whole blood <saved> & specimen";
                    for (var index = 0; index < filled; index++) entry.Results[index].Result = "Saved finding";
                    var patient = XDocument.Parse(TableFragment(LabReportHtml.Build(entry), "<table class=\"patient\"")).Root!;
                    var specimen = patient.Descendants("td").Single(cell => cell.Element("span")?.Value == "Specimen");
                    Equal(entry.Specimen, specimen.Elements("span").Last().Value, "Patient specimen stays HTML encoded");
                    Check(specimen.Descendants("strong").Any(), $"The specimen type is bold in a {code} report");
                }
        });
        await runner.RunAsync("Immunoserology: test names are regular weight while TEST stays a heading", () =>
        {
            var entry = Entry("LABIMSER");
            foreach (var row in entry.Results) row.Result = "NONREACTIVE";
            var table = Worksheet(LabReportHtml.Build(entry));
            Equal("th", Cell(table, "A13").Name.LocalName, "TEST remains a bold column heading");
            Equal("TEST", Cell(table, "A13").Value, "TEST heading text");
            for (var row = 14; row <= 21; row++)
            {
                var cell = Cell(table, "A" + row);
                Equal("td", cell.Name.LocalName, "Test names are ordinary cells");
                Check(!((string?)cell.Attribute("class") ?? "").Contains("worksheet-label", StringComparison.Ordinal), "Test names do not inherit bold label styling");
            }
        });
        await runner.RunAsync("Skin slit smear: the heading row follows treatment directly and keeps its own site coordinates", () =>
        {
            var entry = Entry("LABASSS");
            foreach (var row in entry.Results)
            {
                row.Result = "Saved " + row.Test;
                if (row.Test is not ("ONGOING TREATMENT" or "RESULT"))
                {
                    row.Description = "Description " + row.Test;
                    row.AfbField = "AFB " + row.Test;
                }
            }
            entry.Results = entry.Results.Select(SavedCopy).Reverse().ToList();
            var html = LabReportHtml.Build(entry);
            var table = Worksheet(html);
            Equal("ONGOING TREATMENT:", Cell(table, "A13").Value, "Treatment keeps its label cell");
            Check(table.Descendants("tr").All(row => (string?)row.Attribute("data-row") != "14"),
                "The workbook spacer row is not printed between treatment and the headings");
            var rows = table.Descendants("tr").Select(row => (int?)row.Attribute("data-row")).ToList();
            Equal(15, rows[rows.IndexOf(13) + 1], "The heading row is the next line after treatment");
            foreach (var (address, label) in new[] { ("A15", "SITE"), ("B15", "DESCRIPTION"), ("C15", "BACTERIOLOGICAL INDEX"), ("D15", "AFB FIELD") })
            {
                Equal(label, Cell(table, address).Value, "Workbook column heading is not overwritten by a saved finding");
                Equal("th", Cell(table, address).Name.LocalName, "Site header uses its new row");
            }
            var columns = Regex.Matches(html, "<col style=\"width:([0-9.]+)%\">").Select(match =>
                double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
            Check(columns[2] > 25, "BACTERIOLOGICAL INDEX gets a column wide enough to print on one line");
            Equal(100.0, Math.Round(columns.Sum(), 3), "Reallocating the heading width keeps the row full");
            string[] sites = ["RIGHT EARLOBE", "LEFT EARLOBE", "RIGHT FOREARM", "LEFT FOREARM", "RIGHT LEG", "LEFT LEG"];
            for (var index = 0; index < sites.Length; index++)
            {
                var row = index + 16;
                Equal(sites[index], Cell(table, "A" + row).Value, "Each site keeps its own label");
                Equal("Description " + sites[index], Cell(table, "B" + row).Value, "Saved description matches site");
                Equal("Saved " + sites[index], Cell(table, "C" + row).Value, "Saved result matches site");
                Equal("AFB " + sites[index], Cell(table, "D" + row).Value, "Saved AFB matches site");
            }
            Equal("RESULT", Cell(table, "C22").Value, "Final result label moves with the worksheet");
            Equal("Saved RESULT", Cell(table, "D22").Value, "Final saved result is not truncated");
        });
        foreach (var (code, normal, bold) in new[]
        {
            ("LABCLCH", new[] { "A14", "A15", "A16", "A18", "A19", "A21", "A22", "A24", "A26" }, new[] { "A28" }),
            ("LABHEMA", new[] { "A14", "A16", "A17", "A19", "A20", "A21", "A22", "A23", "A24", "A25", "A26", "D14", "D16", "D17", "D18", "D19", "D21" }, new[] { "D24" }),
            ("LABSTOE", new[] { "A15", "A16", "A17", "A19" }, new[] { "A14" }),
            ("LABASSS", new[] { "A16", "A17", "A18", "A19", "A20", "A21" }, new[] { "A13", "C22" })
        })
            await runner.RunAsync($"Workbook report: {code} uses only the requested bold labels", () =>
            {
                var entry = Entry(code);
                foreach (var row in entry.Results) row.Result = "Unchanged <finding> & 123";
                var before = System.Text.Json.JsonSerializer.Serialize(entry.Results);
                var table = Worksheet(LabReportHtml.Build(entry));
                foreach (var address in normal)
                    Check(!((string?)Cell(table, address).Attribute("class") ?? "").Split(' ').Contains("worksheet-label"),
                        "Normal-weight label at " + address);
                foreach (var address in bold)
                    Check(((string?)Cell(table, address).Attribute("class") ?? "").Split(' ').Contains("worksheet-label"),
                        "Bold label at " + address);
                Equal(before, System.Text.Json.JsonSerializer.Serialize(entry.Results), "Formatting preserves stored results");
            });

        await runner.RunAsync("Clinical chemistry: historical REMARKS labels stay bold while test descriptions stay normal", () =>
        {
            var entry = Entry("LABCLCH");
            entry.Results = [new() { Test = "Cholesterol", Result = "100" }, new() { Test = "REMARKS", Result = "MiXeD 123 <saved>" }];
            var table = XDocument.Parse(TableFragment(LabReportHtml.Build(entry), "<table aria-label=\"Saved laboratory results\"")).Root!;
            var rows = table.Element("tbody")!.Elements("tr").ToArray();
            Check(!rows[0].Elements("td").First().Descendants("strong").Any(), "Ordinary test descriptions stay normal");
            Equal("REMARKS", rows[1].Elements("td").First().Element("strong")?.Value, "Historical remarks label is bold");
            Equal("MiXeD 123 <saved>", rows[1].Elements("td").ElementAt(1).Value, "Remarks value remains exact");
        });

        await runner.RunAsync("Urinalysis: partially filled standard reports keep worksheet positions and empty fields without units", () =>
        {
            var entry = Entry("LABURIA");
            var values = new Dictionary<string, string>
            {
                ["Color"] = "Yellow", ["Transparency"] = "Hazy", ["pH"] = "6", ["Specific Gravity"] = "1.025",
                ["Protein"] = "Negative", ["Glucose"] = "Negative", ["RBC"] = "0-2", ["Pus Cells"] = "0-2",
                ["Mucus Threads"] = "Moderate", ["Epithelial Cells"] = "Moderate"
            };
            foreach (var row in entry.Results)
            {
                row.Result = values.GetValueOrDefault(row.Test, "");
                row.Unit = "/hpf <saved unit>";
            }
            entry.Results = entry.Results.Select(SavedCopy).Reverse().ToList();
            var before = System.Text.Json.JsonSerializer.Serialize(entry.Results);
            var html = LabReportHtml.Build(entry);
            var table = Worksheet(html);
            Equal("UA", (string?)table.Attribute("data-sheet"), "Partial urinalysis retains its worksheet");
            foreach (var (address, value) in new[]
            {
                ("C13", "Yellow"), ("C14", "Hazy"), ("C15", "6"), ("C16", "1.025"), ("C19", "Negative"),
                ("C20", "Negative"), ("C27", "0-2"), ("C28", "0-2"), ("C17", "Moderate"), ("C26", "Moderate"),
                ("C23", ""), ("C24", ""), ("C25", ""), ("E15", ""), ("F17", ""), ("F22", ""), ("F24", "")
            }) Equal(value, Cell(table, address).Value, "Saved or blank result at " + address);
            Contains(Cell(table, "E22").Value, "Amorphous", "Blank-result labels remain present");
            Check(!table.Value.Contains("/hpf", StringComparison.Ordinal), "No worksheet unit values");
            Check(!html.Contains("<th scope=\"col\">Unit</th>", StringComparison.Ordinal), "No Unit heading");
            Equal(before, System.Text.Json.JsonSerializer.Serialize(entry.Results), "Hidden units remain saved and unchanged");
        });

        await runner.RunAsync("Urinalysis: pregnancy label and bold saved finding share one worksheet row", () =>
        {
            foreach (var value in new[] { "POSITIVE", "NEGATIVE", "Mixed <saved> & 123", "" })
            {
                var entry = Entry("LABURIA");
                entry.Results[0].Result = "Yellow";
                entry.Results.Single(row => row.Test == "PREGNANCY TEST").Result = value;
                var before = System.Text.Json.JsonSerializer.Serialize(entry.Results);
                var table = Worksheet(LabReportHtml.Build(entry));
                var label = Cell(table, "E28");
                var result = Cell(table, "F28");
                Equal("PREGNANCY TEST", label.Value, "Pregnancy label retains its text");
                Contains((string?)label.Attribute("style") ?? "", "font-weight:normal", "Pregnancy label is normal weight");
                Contains((string?)label.Attribute("style") ?? "", "text-align:right", "Pregnancy label ends on the Oil Globules label line");
                Contains((string?)result.Attribute("style") ?? "", "text-align:center", "Pregnancy finding centres under the Oil Globules finding");
                Equal(value, result.Value, "Saved pregnancy finding is next to its label");
                Check(ReferenceEquals(label.Parent, result.Parent), "Pregnancy finding and label occupy the same row");
                Equal(value, result.Element("strong")?.Value, "The entire saved finding is bold");
                Equal(26, (int?)result.Parent!.Attribute("data-row"), "No blank lane remains below the pregnancy finding");
                Equal(before, System.Text.Json.JsonSerializer.Serialize(entry.Results), "Printing does not rewrite pregnancy findings");
            }
        });
        await runner.RunAsync("Urinalysis: parasites remark prints on the line below its label", () =>
        {
            var entry = Entry("LABURIA");
            var parasites = entry.Results.Single(row => row.Test == "Parasites");
            parasites.Result = "None";
            parasites.Description = "No ova or larvae seen <mixed>";
            var table = Worksheet(LabReportHtml.Build(entry));
            var rows = table.Element("tbody")!.Elements("tr").ToArray();
            int LaneOf(string address) => Array.IndexOf(rows, Cell(table, address).Parent);
            var remark = Cell(table, "E15");
            Equal("No ova or larvae seen <mixed>", remark.Value, "Parasites remark prints in the worksheet");
            Equal("2", (string?)remark.Attribute("colspan"), "Parasites remark has the label and finding columns");
            Check(ReferenceEquals(remark, Cell(table, "F15")), "The remark owns the finding column beside it");
            var style = (string?)remark.Attribute("style") ?? "";
            Contains(style, "font-weight:normal", "Parasites remark reads as a statement, not a finding");
            Contains(style, "text-align:left", "Parasites remark opens under the Parasites label");
            Contains(style, "font-size:9pt", "Parasites remark matches the REMARKS line size");
            Equal(LaneOf("E26") + 1, LaneOf("E15"), "The remark opens on the line directly below Parasites");
            Equal("None", Cell(table, "F26").Value, "Parasites finding keeps its own cell");
            Contains(Cell(table, "E26").Value, "Parasites", "Parasites label keeps its text");
            Contains(Cell(table, "E27").Value, "Oil Globules", "Oil globules keeps the line under the remark");

            entry.Results.Single(row => row.Test == "REMARKS").Result = "General remark";
            var both = Worksheet(LabReportHtml.Build(entry));
            Check(Cell(both, "E15").Value != Cell(both, "F29").Value, "Parasites remark and panel remarks stay separate");
        });
        await runner.RunAsync("Urinalysis: mucus threads and epithelial cells print in the line after pus cells", () =>
        {
            var entry = Entry("LABURIA");
            entry.Results.Single(row => row.Test == "Mucus Threads").Result = "Moderate";
            entry.Results.Single(row => row.Test == "Epithelial Cells").Result = "Many";
            var table = Worksheet(LabReportHtml.Build(entry));
            var rows = table.Element("tbody")!.Elements("tr").ToArray();
            int LaneOf(string address) => Array.IndexOf(rows, Cell(table, address).Parent);
            Equal("Mucus Threads:", Cell(table, "A17").Value, "Mucus threads label is written into the left half");
            Equal("Epithelial Cells:", Cell(table, "A26").Value, "Epithelial cells label is written into the left half");
            Equal("Moderate", Cell(table, "C17").Value, "Mucus threads finding keeps its own cell");
            Equal("Many", Cell(table, "C26").Value, "Epithelial cells finding keeps its own cell");
            Equal("2", (string?)Cell(table, "A17").Attribute("colspan"), "Moved labels keep the merged label cell");
            Equal(LaneOf("C28") + 1, LaneOf("A17"), "Mucus threads follows pus cells");
            Equal(LaneOf("A17") + 1, LaneOf("A26"), "Epithelial cells follows mucus threads");
            Equal(0, LaneOf("E16"), "Crystals opens the right half with no gap left behind");
            Check(!rows.Any(row => row.Elements("td").Any(cell =>
                    (string?)cell.Attribute("data-cell") is "E13" or "F13" or "E14" or "F14")),
                "The two examinations leave the top of the right half");
        });
        await runner.RunAsync("Urinalysis: a note saved under pus cells by an older build is not printed", () =>
        {
            var entry = Entry("LABURIA");
            var pus = entry.Results.Single(row => row.Test == "Pus Cells");
            pus.Result = "25-50";
            pus.Description = "something lood kaayo";
            var table = Worksheet(LabReportHtml.Build(entry));
            var rows = table.Element("tbody")!.Elements("tr").ToArray();
            int LaneOf(string address) => Array.IndexOf(rows, Cell(table, address).Parent);
            Equal("25-50", Cell(table, "C28").Value, "Pus cells prints its finding only");
            Check(!Cell(table, "C28").Descendants("div").Any(), "No remarks line hangs under the pus cells finding");
            Check(!table.Value.Contains("something lood kaayo", StringComparison.Ordinal), "The saved note appears nowhere in the worksheet");
            Equal(LaneOf("A28"), LaneOf("E26"), "Pus cells and its finding share the line with Parasites");
            Equal(LaneOf("E26") + 1, LaneOf("A17"), "The parasites remarks line runs beside Mucus Threads");
        });
        await runner.RunAsync("Print alignment: UA moved labels share one vertical line and RESULT opens under Specimen", () =>
        {
            var uaEntry = Entry("LABURIA");
            foreach (var row in uaEntry.Results) row.Result = "Saved";
            var ua = Worksheet(LabReportHtml.Build(uaEntry));
            foreach (var address in new[] { "A17", "A26", "E28" })
                Contains((string?)Cell(ua, address).Attribute("style") ?? "", "text-align:right", $"UA {address} right-aligns to the RBC / Pus Cells line");
            Contains((string?)Cell(ua, "F28").Attribute("style") ?? "", "text-align:center", "UA pregnancy finding centres under the value column");

            foreach (var (code, resultColumn) in new[] { ("LABIMSER", 4), ("LABSTOE", 3) })
            {
                var entry = Entry(code);
                foreach (var row in entry.Results) row.Result = "Saved";
                var table = Worksheet(LabReportHtml.Build(entry));
                var percents = table.Element("colgroup")!.Elements("col")
                    .Select(col => double.Parse(((string?)col.Attribute("style"))!.Split(':')[1].TrimEnd('%'), System.Globalization.CultureInfo.InvariantCulture))
                    .ToArray();
                var beforeResult = percents.Take(resultColumn - 1).Sum();
                Check(Math.Abs(beforeResult - 100 * 378.48 / 755.52) < 0.05, $"{code} RESULT column must open under the patient block's Specimen label.");
            }
        });
        await runner.RunAsync("Clinical chemistry: reference range opens below the CLINICAL title", () =>
        {
            var entry = Entry("LABCLCH");
            foreach (var row in entry.Results) row.Result = "Saved";
            var html = LabReportHtml.Build(entry);
            Contains(html, ".worksheet[data-sheet=\"CHEM\"] { table-layout: fixed; }", "Fixed columns keep preview and print aligned");
            var table = Worksheet(html);
            var percentages = table.Element("colgroup")!.Elements("col")
                .Select(column => double.Parse(((string)column.Attribute("style")!)[6..^1], CultureInfo.InvariantCulture)).ToArray();
            Check(Math.Abs(percentages.Take(2).Sum() - 40) < 0.00001, "REFERENCE RANGE starts at the title's 40 percent alignment line, actual: " + string.Join(", ", percentages));
            Equal("REFERENCE RANGE (Conventional Units)", Cell(table, "C13").Value, "The complete conventional-units heading is retained");
        });

        await runner.RunAsync("Urinalysis: each half closes its own blank lanes and section headings join their first finding", () =>
        {
            var entry = Entry("LABURIA");
            foreach (var row in entry.Results) row.Result = "Saved";
            var table = Worksheet(LabReportHtml.Build(entry));
            var rows = table.Element("tbody")!.Elements("tr").ToArray();
            int LaneOf(string address) => Array.IndexOf(rows, Cell(table, address).Parent);
            Check(ReferenceEquals(Cell(table, "A18").Parent, Cell(table, "A19").Parent), "Chemical Reaction shares the Protein line.");
            Check(rows[LaneOf("A18")].Elements("td").Select(cell => (string?)cell.Attribute("data-cell"))
                .SequenceEqual(["A18", "A19", "C19", "D20", "E20", "F20"]), "The heading keeps its own column before the finding label.");
            Check(ReferenceEquals(Cell(table, "A22").Parent, Cell(table, "A23").Parent), "Cast shares the Hyaline line.");
            Equal(0, LaneOf("E16"), "Crystals opens the right half where the moved examinations used to sit.");
            Equal(LaneOf("E26") + 1, LaneOf("E15"), "The parasites statement closes the gap under its label.");
            Equal(LaneOf("A25") + 1, LaneOf("A27"), "RBC follows Fine Granular with no blank lane between.");
            Equal(27, (int)rows[^1].Attribute("data-row")!, "The slip ends with its longest half.");
        });
        await runner.RunAsync("Urinalysis: historical pregnancy findings are bold beside a normal label", () =>
        {
            var entry = Entry("LABURIA");
            entry.Results = [new() { Test = "PREGNANCY TEST", Result = "NEGATIVE" }];
            var table = XDocument.Parse(TableFragment(LabReportHtml.Build(entry), "<table aria-label=\"Saved laboratory results\"")).Root!;
            var cells = table.Element("tbody")!.Element("tr")!.Elements("td").ToArray();
            Check(!cells[0].Descendants("strong").Any(), "Historical pregnancy label is not bold");
            Equal("NEGATIVE", cells[1].Element("strong")?.Value, "Historical pregnancy finding is bold");
        });
        await runner.RunAsync("Skin slit smear: treatment finding starts after the DESCRIPTION prefix in its column", () =>
        {
            var entry = Entry("LABASSS");
            foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
            var before = System.Text.Json.JsonSerializer.Serialize(entry.Results);
            var table = Worksheet(LabReportHtml.Build(entry));
            Equal(1, (int?)Cell(table, "A13").Attribute("colspan") ?? 1, "Treatment label no longer occupies the description column");
            var result = Cell(table, "B13");
            Equal(3, (int?)result.Attribute("colspan"), "Treatment finding has the remaining columns for long text");
            var offset = result.Descendants("span").SingleOrDefault(span => (string?)span.Attribute("aria-hidden") == "true");
            Equal("DESCRIPTIO", offset?.Value, "Offset matches the heading up to its final N");
            Equal("Saved ONGOING TREATMENT", result.Descendants("span").Single(span => (string?)span.Attribute("class") == "value").Value,
                "Complete saved treatment finding remains visible");
            Equal("DESCRIPTION", Cell(table, "B15").Value, "Description header stays unchanged");
            Equal(before, System.Text.Json.JsonSerializer.Serialize(entry.Results), "Treatment alignment leaves saved results intact");
        });
        await runner.RunAsync("Hematology: left and right headers and findings share paired lanes", () =>
        {
            var entry = Entry("LABHEMA");
            foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
            var table = Worksheet(LabReportHtml.Build(entry));
            foreach (var address in new[] { "A13", "D13" })
            {
                Equal("TEST", Cell(table, address).Value, "TEST heading at " + address);
                Equal("th", Cell(table, address).Name.LocalName, "Heading uses a table header cell");
            }
            Equal("RESULT", Cell(table, "B13").Value, "Left RESULT heading");
            Equal("REFERENCE RANGE", Cell(table, "C13").Value, "Left REFERENCE RANGE heading");
            Equal("RESULT", Cell(table, "E13").Value, "Right RESULT heading");
            Equal("REFERENCE RANGE", Cell(table, "F13").Value, "Right REFERENCE RANGE heading");
            Check(ReferenceEquals(Cell(table, "A13").Parent, Cell(table, "D13").Parent), "Both header sets occupy the same top lane");
            Check(ReferenceEquals(Cell(table, "A14").Parent, Cell(table, "D14").Parent), "Hemoglobin and Hematocrit begin side by side");
            var rows = table.Element("tbody")!.Elements("tr").ToArray();
            (string Address, string Label)[] expected =
            [
                ("D14", "Hematocrit"), ("D16", "Platelet Count"), ("D17", "MCV"), ("D18", "MCH"),
                ("D19", "MCHC"), ("D21", "Blood Type"), ("D24", "REMARKS:")
            ];
            for (var index = 0; index < expected.Length; index++)
            {
                var cell = Cell(table, expected[index].Address);
                Check(ReferenceEquals(rows[index + 1], cell.Parent), expected[index].Label + " follows in the right lane");
                Check(cell.Value.StartsWith(expected[index].Label, StringComparison.Ordinal), expected[index].Label + " label is retained");
            }
            Check(ReferenceEquals(Cell(table, "D14").Parent, Cell(table, "E14").Parent)
                && ReferenceEquals(Cell(table, "D14").Parent, Cell(table, "F14").Parent), "Right test, result and reference range stay on one line");
            Equal(12, rows.Length, "Both lanes share one compact worksheet height");
            Check(ReferenceEquals(rows[^1], Cell(table, "A26").Parent), "Basophils closes the longer left lane");
        });

        await runner.RunAsync("Hematology: remarks label and finding print on one line at the top of the remarks box", () =>
        {
            foreach (var value in new[] { "Normal cells", "MiXeD <saved> & 123", new string('X', 2000) + " END-REMARKS", "First line\nSecond line" })
            {
                var entry = Entry("LABHEMA");
                foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
                entry.Results.Single(row => row.Test == "REMARKS").Result = value;
                var before = System.Text.Json.JsonSerializer.Serialize(entry.Results);
                var table = Worksheet(LabReportHtml.Build(entry));
                var result = Cell(table, "D24");
                Check(result.Value.StartsWith("REMARKS:", StringComparison.Ordinal), "Remarks label leads the line");
                Equal(value, result.Descendants().Single(element =>
                    ((string?)element.Attribute("class"))?.Split(' ').Contains("remarks-value") == true).Value,
                    "Entire remarks finding prints beside its label");
                Equal(3, (int?)result.Attribute("colspan"), "Remarks use the full right report half");
                Equal(1, (int?)result.Attribute("rowspan") ?? 1, "Remarks do not vertically center across several rows");
                Check(!table.Descendants().Any(cell => (string?)cell.Attribute("data-cell") == "E25"), "Old remarks result location and its blank lane are omitted");
                Check(Cell(table, "B26").Value.Contains("Saved Basophils", StringComparison.Ordinal), "Basophils row keeps its own result");
                Equal(before, System.Text.Json.JsonSerializer.Serialize(entry.Results), "No remarks content is truncated or rewritten");
            }
        });

        await runner.RunAsync("Urinalysis: historical reports hide units without losing custom saved findings", () =>
        {
            var entry = Entry("LABURIA");
            entry.Results =
            [
                new() { Test = "Historical RBC", Result = "0-2", Unit = "/hpf" },
                new() { Test = "Custom <test>", Result = "Mixed & saved", Unit = "unit sentinel" },
                new() { Test = "Blank", Result = " " }
            ];
            var before = System.Text.Json.JsonSerializer.Serialize(entry.Results);
            var html = LabReportHtml.Build(entry);
            var table = XDocument.Parse(TableFragment(html, "<table aria-label=\"Saved laboratory results\"")).Root!;
            Equal(2, table.Element("thead")!.Descendants("th").Count(), "Only Test and Result columns");
            Equal(2, table.Element("tbody")!.Elements("tr").Count(), "Historical empty rows remain omitted");
            Check(!table.Value.Contains("/hpf", StringComparison.Ordinal) && !table.Value.Contains("unit sentinel", StringComparison.Ordinal), "No historical unit values");
            Contains(table.Value, "Custom <test>", "Custom test remains printable");
            Contains(table.Value, "Mixed & saved", "Custom value remains printable");
            Equal(before, System.Text.Json.JsonSerializer.Serialize(entry.Results), "Historical rows remain unchanged");
        });

        await runner.RunAsync("Urinalysis: Excel alignment, emphasis and row spacing appear in the preview", () =>
        {
            var entry = Entry("LABURIA");
            foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
            var table = Worksheet(LabReportHtml.Build(entry));
            foreach (var (address, weight, alignment, size) in new[]
            {
                ("A13", "bold", "left", 10), ("B13", "normal", "right", 10), ("C13", "bold", "center", 12),
                ("A14", "normal", "right", 10), ("A17", "normal", "right", 10), ("C17", "bold", "center", 12),
                ("A26", "normal", "right", 10), ("C26", "bold", "center", 12), ("E16", "bold", "left", 10),
                ("E17", "normal", "right", 10), ("F17", "bold", "center", 12), ("A18", "bold", "left", 10),
                ("A22", "bold", "left", 10), ("E23", "bold", "left", 10)
            })
            {
                var style = (string?)Cell(table, address).Attribute("style") ?? "";
                Contains(style, "font-weight:" + weight, "Workbook font weight at " + address);
                Contains(style, "text-align:" + alignment, "Workbook alignment at " + address);
                Contains(style, "font-size:" + size + "pt", "Workbook font size at " + address);
            }
            Equal(2, (int?)Cell(table, "A14").Attribute("colspan"), "Merged left labels retain Excel layout");
            var first = table.Descendants("tr").Single(row => (string?)row.Attribute("data-row") == "13");
            Contains((string?)first.Attribute("style") ?? "", "height:17.25pt", "Workbook row spacing");
            Check(!table.Value.Contains("Moderate", StringComparison.Ordinal), "Workbook sample findings never replace saved values");
        });
        await runner.RunAsync("Urinalysis: workbook labels stay paired with their matching saved results", () =>
        {
            var entry = Entry("LABURIA");
            foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
            var table = Worksheet(LabReportHtml.Build(entry));
            foreach (var field in Category("LABURIA").Fields)
            {
                Equal(field.Test.ToUpperInvariant(), Cell(table, field.LabelCell).Value.Trim().TrimEnd(':').ToUpperInvariant(), "Worksheet label matches the saved test");
                Contains(Cell(table, ReportResultCell("LABURIA", field)).Value, "Saved " + field.Test, "Finding is beside its own label");
            }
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
                        Equal("120", Cell(table, field.ResultCell).Value, "One compact result cell for every sex");
                        Contains(Cell(table, field.ResultCell).ToString(), sex == "Male" ? "value below" : "value above", "Color uses persisted limits");
                    }
                    Check(before.SequenceEqual(entry.Results.Select(row => (row.LowerLimit, row.UpperLimit, row.ReferenceRange))), "Printing never applies current workbook limits or mutates saved rows.");
                    entry.Results.Single(row => row.Test == sexFields[0].Test).LowerLimit = "";
                    entry.Results.Single(row => row.Test == sexFields[0].Test).UpperLimit = "";
                    table = Worksheet(LabReportHtml.Build(entry));
                    var activeCell = sexFields[0].ResultCell;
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
        await runner.RunAsync("Workbook report: title places the laboratory type on its own centered line without an em dash", () =>
        {
            foreach (var code in new[] { "LABCLCH", "LABHEMA", "LABURIA" })
            {
                var html = LabReportHtml.Build(Entry(code));
                Contains(html, "<div class=\"title\"><h2>Laboratory Test Report</h2><h3>" + WebUtility.HtmlEncode(Category(code).Name) +
                    "</h3></div><table class=\"patient\"", "Laboratory type is the only text on the centered line below the title");
                Contains(html, "h3 { font-size: 10pt; margin: 0; display: block; }", "Laboratory type line is a centered block");
                Check(!html.Contains("—", StringComparison.Ordinal) && !html.Contains("\\2014", StringComparison.Ordinal),
                    "No em dash remains in the report title or headings.");
            }
        });
        await runner.RunAsync("Workbook report: body text uses 1.15 spacing and the results area uses 1.5 after the separator", () =>
        {
            foreach (var code in new[] { "LABCLCH", "LABHEMA", "LABURIA" })
            {
                var entry = Entry(code);
                entry.Results[0].Result = "5.2";
                var html = LabReportHtml.Build(entry);
                Contains(html, "font: 9pt Arial, sans-serif; line-height: 1.15;", "Body line spacing is 1.15");
                Contains(html, ".letterhead p { margin: 0; font-size: 8pt; line-height: 1.15; }", "Letterhead line spacing is 1.15");
                Contains(html, ".results { line-height: 1.5; }", "Results area line spacing is 1.5");
                var wrapper = html.IndexOf("<div class=\"result-divider\" role=\"separator\"></div><div class=\"results\">", StringComparison.Ordinal);
                var table = html.IndexOf("aria-label=\"Saved laboratory results\"", StringComparison.Ordinal);
                var signatures = html.IndexOf("</div><section class=\"signatures\"", StringComparison.Ordinal);
                Check(wrapper >= 0 && table > wrapper && signatures > table,
                    $"Results ordering broken for {code}: wrapper={wrapper}, results table={table}, signatories={signatures}");
            }
            var blank = Entry("LABCLCH");
            blank.Results = [];
            var emptyHtml = LabReportHtml.Build(blank);
            Contains(emptyHtml, "<div class=\"result-divider\" role=\"separator\"></div><div class=\"results\">" +
                "<p class=\"empty-results\">No test results entered.</p></div><section class=\"signatures\"",
                "Empty report message stays inside the spaced results region");
        });
        Console.WriteLine($"Workbook report results: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
    }

    private static LaboratoryCategory Category(string code) => LaboratoryCategory.All.Single(category => category.Code == code);

    private static string ReportResultCell(string code, LaboratoryField field) => (code, field.Test) switch
    {
        ("LABURIA", "PREGNANCY TEST") => "F28",
        ("LABHEMA", "REMARKS") => "D24",
        _ => field.ResultCell
    };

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
            foreach (var value in new[] { row.Test, row.Section, row.Result, row.Unit, row.Description, row.AfbField })
                Contains(html, WebUtility.HtmlEncode(value), "No generic saved text is dropped");
            Contains(html, WebUtility.HtmlEncode(entry.LaboratoryCode is "LABCLCH" or "LABHEMA" or "LABHGB"
                ? row.ReferenceRange.Replace("\n", " | ") : row.ReferenceRange), "All generic saved reference text is retained");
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
        TableFragment(html, "<table class=\"worksheet\""), @"<col(\s[^>]*)?>", "<col$1 />")).Root!;

    private static string TableFragment(string html, string opening)
    {
        var start = html.IndexOf(opening, StringComparison.Ordinal);
        Check(start >= 0, "Expected table exists: " + opening);
        var end = html.IndexOf("</table>", start, StringComparison.Ordinal);
        Check(end >= 0, "Expected table is closed.");
        return html[start..(end + 8)];
    }

    private static XElement Cell(XElement table, string address)
    {
        var target = Coordinate(address);
        return table.Descendants().Single(item =>
        {
            if ((string?)item.Attribute("data-cell") is not { } anchor) return false;
            var first = Coordinate(anchor);
            return target.Column >= first.Column && target.Column < first.Column + ((int?)item.Attribute("colspan") ?? 1)
                && target.Row >= first.Row && target.Row < first.Row + ((int?)item.Attribute("rowspan") ?? 1);
        });
    }
    private static (int Column, int Row) Coordinate(string address) => (address[0] - 'A' + 1, int.Parse(address[1..], CultureInfo.InvariantCulture));
    private static string Address(int column, int row) => ((char)('A' + column - 1)).ToString() + row.ToString(CultureInfo.InvariantCulture);
    private static string Footer(string html) => html[html.IndexOf("<section class=\"signatures\"", StringComparison.Ordinal)..];
    private static void Contains(string actual, string expected, string message) => Check(actual.Contains(expected, StringComparison.Ordinal), message);
    private static void Equal<T>(T expected, T actual, string message) => Check(EqualityComparer<T>.Default.Equals(expected, actual), message + $": expected '{expected}', actual '{actual}'.");
    private static void Check(bool condition, string message) { if (!condition) throw new TestFailure(message); }
}
