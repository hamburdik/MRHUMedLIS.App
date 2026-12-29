using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

public static class WorkbookReportTests
{
    // Printed columns and reference placement per laboratory, matching LabReportHtml's layout map. A slip
    // that has to fit the top half of the long bond sheet earns more columns; the maternal composite folds
    // its ranges under the test name instead of spending a column on them.
    private static readonly (string Code, int Columns, bool InlineReference)[] Layouts =
    [
        ("LABCLCH", 1, false), ("LABIMSER", 1, false), ("LABCODP", 1, false), ("LABGRAM", 1, false),
        ("LABSTOE", 1, false), ("LABASSS", 1, false), ("LABHEMA", 2, false), ("LABHGB", 2, false),
        ("LABURIA", 2, false), ("LABMAHP", 3, true)
    ];

    // Pure HTML/model tests: no application startup, login, configuration or database access.
    public static async Task<int> RunAsync()
    {
        var runner = new TestRunner();
        foreach (var layout in Layouts)
        {
            await runner.RunAsync($"Structured report: {layout.Code} prints every saved field beside its test", () =>
            {
                var entry = Entry(layout.Code);
                for (var index = 0; index < entry.Results.Count; index++)
                {
                    var row = entry.Results[index];
                    row.Result = "Saved result " + index;
                    row.Unit = "saved <unit> & " + index;
                    row.ReferenceRange = index % 3 == 0
                        ? $"Saved reference {index} first\nsecond\nthird" : "Saved reference " + index;
                    row.Description = "Saved <description> & " + index;
                    row.AfbField = "Saved <AFB> & " + index;
                }
                // Emulate persistence: no display-only template metadata; deliberately reverse saved order.
                entry.Results = entry.Results.Select(SavedCopy).Reverse().ToList();
                var html = Html(entry);
                var dom = Dom(html);
                Equal(Printed(entry).Length, Findings(dom).Count, "Every entered finding prints once; the rest print as statements");
                foreach (var row in entry.Results)
                {
                    if (IsStatement(row.Test))
                    {
                        Contains(Statement(dom, row.Test), row.Result, "Statement finding for " + row.Test);
                        continue;
                    }
                    var finding = Finding(dom, row.Test);
                    Equal(1, Findings(dom).Count(item => (string?)item.Elements("td").First().Attribute("data-test") == row.Test),
                        "Test label prints exactly once: " + row.Test);
                    Equal(row.Result, ResultText(finding), "Result is paired with its own test, not its saved position");
                    Equal(row.Unit, layout.InlineReference ? Span(finding, "unit-inline") : Cell(finding, "unit")!.Value, "Saved unit is exact");
                    Equal(Reference(row.ReferenceRange, layout.InlineReference, entry.Sex), ReferenceText(finding, layout.InlineReference),
                        "Every saved reference line survives in one cell");
                    var detail = Detail(finding);
                    Check(detail is not null, "Description and AFB get their own sub-line for " + row.Test);
                    Contains(detail!.Value, row.Description, "Saved description");
                    Contains(detail.Value, row.AfbField, "Saved AFB field");
                    Contains(detail.Value, "Description", "Description label");
                    Contains(detail.Value, "AFB Field", "AFB label");
                }
                var findings = Findings(dom).Aggregate(string.Empty, (left, row) => left + row.Value);
                Check(!findings.Contains("LOIS CAITLIN", StringComparison.Ordinal) && !findings.Contains("Alconcel", StringComparison.Ordinal),
                    "Template staff never leak into the findings area.");
            });
            await runner.RunAsync($"Structured report: {layout.Code} heads its saved sections", () =>
            {
                var entry = Entry(layout.Code);
                foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
                var bands = BandTitles(Dom(Html(entry)));
                var saved = entry.Results.Where(row => !IsStatement(row.Test) && row.Section.Trim().Length > 0)
                    .Select(row => row.Section.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var folded = layout.Code == "LABMAHP" ? new[] { "Cast", "Crystals", "Others" } : [];
                foreach (var section in saved.Except(folded, StringComparer.OrdinalIgnoreCase))
                    Check(bands.Any(band => band.Equals(section, StringComparison.OrdinalIgnoreCase)),
                        "Saved section " + section + " still heads its findings.");
                Check(bands.All(band => band.Length > 0), "Band rows carry a title.");
                Check(!Findings(Dom(Html(entry))).Any(row => row.Elements("td").First().Value.Contains("Section", StringComparison.Ordinal)),
                    "Section names never appear as findings.");
            });
            await runner.RunAsync($"Structured report: empty {layout.Code} displays no test details", () =>
            {
                var entry = Entry(layout.Code);
                foreach (var row in entry.Results) row.Result = "   ";
                var html = Html(entry);
                Contains(html, "No test results entered.", "Empty report message");
                Check(!html.Contains("aria-label=\"Saved laboratory results\"", StringComparison.Ordinal), "Empty report has no result table.");
                Check(!html.Contains("<section class=\"notes\"", StringComparison.Ordinal), "Empty report has no notes block.");
            });
            if (layout.Code != "LABURIA")
            await runner.RunAsync($"Structured report: partial {layout.Code} hides blank tests and empty columns", () =>
            {
                var entry = Entry(layout.Code);
                foreach (var row in entry.Results)
                {
                    row.Result = "";
                    row.Unit = "";
                    row.ReferenceRange = "";
                    row.Description = "";
                    row.AfbField = "";
                    row.LowerLimit = "";
                    row.UpperLimit = "";
                }
                var grid = entry.Results.Where(row => !IsStatement(row.Test)).ToArray();
                var entered = grid[0];
                var blank = grid.Length > 1 ? grid[1] : entry.Results[^1];
                entered.Result = "Entered value";
                var html = Html(entry);
                var dom = Dom(html);
                Equal(1, Findings(dom).Count, "Only the entered test prints");
                Equal("Entered value", ResultText(Finding(dom, entered.Test)), "Entered result");
                Check(!html.Contains("data-test=\"" + WebUtility.HtmlEncode(blank.Test) + "\"", StringComparison.Ordinal),
                    "Blank test is hidden: " + blank.Test);
                foreach (var heading in new[] { "UNIT", "REFERENCE RANGE", "FLAG" })
                    Check(!html.Contains(">" + heading + "</th>", StringComparison.Ordinal), "Empty " + heading + " column is hidden.");
                entered.Result = "25";
                entered.Unit = "mg/dL";
                entered.ReferenceRange = "10-20";
                entered.LowerLimit = "12";
                entered.UpperLimit = "18";
                html = Html(entry);
                if (!layout.InlineReference)
                {
                    Contains(html, "<th scope=\"col\">UNIT</th>", "Populated Unit column");
                    Contains(html, "<th scope=\"col\">REFERENCE RANGE</th>", "Populated reference-range column");
                    Contains(html, "<th scope=\"col\" class=\"flag-head\">FLAG</th>", "A populated limit gains the Flag column");
                }
                else
                {
                    foreach (var heading in new[] { "UNIT", "REFERENCE RANGE", "FLAG" })
                        Check(!html.Contains("<th scope=\"col\">" + heading + "</th>", StringComparison.Ordinal),
                            "A narrow composite column carries no " + heading + " heading.");
                    Contains(html, "class=\"unit-inline\"", "A narrow column rides the unit inline instead");
                }
            });
            await runner.RunAsync($"Structured report: {layout.Code} encodes every saved field and stays well formed", () =>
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
                    row.Section = "Section" + unsafeText;
                }
                var html = Html(entry);
                var dom = Dom(html);
                Contains(html, WebUtility.HtmlEncode(unsafeText), "Encoded text");
                Check(!html.Contains("<script", StringComparison.OrdinalIgnoreCase) && !html.Contains("<img src='https", StringComparison.OrdinalIgnoreCase),
                    "Saved data cannot become markup.");
                foreach (var row in entry.Results)
                    Contains(Rendered(dom, row.Test), unsafeText, "Saved finding round-trips for " + row.Test);
                var bands = BandTitles(dom);
                Check(bands.Length > 0 && bands.All(band => band == "Section" + unsafeText),
                    "Modified saved sections are kept as headings, never discarded.");
                AssertTagBalance(html, dom);
            });
            await runner.RunAsync($"Structured report: {layout.Code} flows every row into its printed columns once", () =>
            {
                var entry = Entry(layout.Code);
                foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
                var html = Html(entry);
                var dom = Dom(html);
                Equal(layout.Columns, dom.Descendants("table").Count(table => Classes(table).Contains("findings")),
                    $"Findings tables for {layout.Code}");
                var columns = dom.Descendants("div").Where(div => Classes(div).Contains("column")).ToArray();
                Equal(layout.Columns > 1 ? layout.Columns : 0, columns.Length, "Multi-column reports wrap each table in its own column");
                var tests = Findings(dom).Select(row => (string?)row.Elements("td").First().Attribute("data-test")).ToArray();
                Equal(Printed(entry).Length, tests.Length, "No finding is dropped or duplicated across columns");
                Check(tests.Distinct(StringComparer.Ordinal).SequenceEqual(tests, StringComparer.Ordinal), "Each test prints exactly once in the whole slip.");
                if (columns.Length == 0) return;
                foreach (var column in columns)
                {
                    var titles = new List<string>();
                    foreach (var row in column.Descendants("tr"))
                    {
                        if (Classes(row).Contains("detail"))
                            Check(row.Elements("td").Single().Attribute("colspan") is not null, "A detail line spans its column's full width.");
                        if (!Classes(row).Contains("band")) continue;
                        var title = row.Element("td")!.Value;
                        Check(!titles.Contains(title), "A section band is not restarted inside one column: " + title);
                        titles.Add(title);
                    }
                }
                var heights = columns.Select(column => column.Descendants("tr").Count()).ToArray();
                Check(heights.Max() - heights.Min() <= 3,
                    "Columns stay level so one cannot overrun the half sheet: " + string.Join(", ", heights));
            });
            await runner.RunAsync($"Structured report: {layout.Code} sizes its value columns to one table", () =>
            {
                var entry = Entry(layout.Code);
                foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
                var html = Html(entry);
                var groups = Regex.Matches(html, "<colgroup>(.*?)</colgroup>");
                Check(groups.Count > 0, "Column widths are declared for every findings table.");
                foreach (var group in groups.Cast<Match>())
                {
                    var widths = Regex.Matches(group.Groups[1].Value, "width:([0-9.]+)%")
                        .Select(match => double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
                    Equal(100.0, Math.Round(widths.Sum(), 3), "Column widths fill the table exactly");
                    Check(widths.All(width => width > 1), "No value column is starved to nothing.");
                }
                Check(!html.Contains("data-cell", StringComparison.Ordinal) && !html.Contains("data-sheet", StringComparison.Ordinal)
                    && !html.Contains("class=\"worksheet\"", StringComparison.Ordinal), "The cell-grid reconstruction is gone.");
            });
        }

        await runner.RunAsync("Structured report: section bands follow the clinical reading order", () =>
        {
            foreach (var (code, order) in new (string, string[])[]
            {
                ("LABURIA", ["Physical Examination", "Chemical Reaction", "Microscopic Examination", "Cast", "Crystals", "Others"]),
                ("LABHEMA", ["Blood Count", "Leukocyte differential"]),
                ("LABMAHP", ["General Findings", "Physical Examination", "Chemical Reaction", "Microscopic Examination"])
            })
            {
                var entry = Entry(code);
                foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
                var seen = BandTitles(Dom(Html(entry))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                Check(seen.SequenceEqual(order, StringComparer.OrdinalIgnoreCase),
                    code + " bands read " + string.Join(", ", seen) + ", expected " + string.Join(", ", order));
            }
            var fecal = Entry("LABSTOE");
            foreach (var row in fecal.Results) row.Result = "Saved " + row.Test;
            var fecalBands = BandTitles(Dom(Html(fecal)));
            Check(fecalBands.SequenceEqual(new[] { "PHYSICAL EXAMINATION", "Microscopic Examination" }, StringComparer.OrdinalIgnoreCase),
                "Fecal sections head their findings without inventing labels: " + string.Join(", ", fecalBands));
        });
        await runner.RunAsync("Structured report: the maternal composite borrows panels without losing findings", () =>
        {
            var entry = Entry("LABMAHP");
            foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
            var dom = Dom(Html(entry));
            Check(entry.Results.Any(row => row.Test == "Coarse Granular"), "The composite still offers cast findings.");
            foreach (var test in new[] { "Hemoglobin", "HBsAg (Hepatitis B Surface Antigen)", "Blood Type", "Rapid Syphilis Test",
                "Random Blood Glucose", "Color", "Protein", "Mucus Threads" })
                Equal("Saved " + test, ResultText(Finding(dom, test)), "Maternal finding prints for " + test);
            var general = dom.Descendants("tr").Single(row => Classes(row).Contains("band") && row.Element("td")!.Value == "General Findings");
            Equal("Hemoglobin", (string?)general.ElementsAfterSelf("tr").First().Elements("td").First().Attribute("data-test"),
                "The screening assays lead the composite instead of burying under microscopy");
            Check(!BandTitles(dom).Any(title => title is "Cast" or "Crystals" or "Others"),
                "The narrow composite has no room to band casts, crystals and other findings separately.");
            Equal("Microscopic Examination", BandFor(dom, "Hyaline"), "A saved cast joins the microscopy band above it.");
        });
        await runner.RunAsync("Structured report: reference ranges keep every saved line", () =>
        {
            foreach (var code in new[] { "LABHEMA", "LABCLCH" })
                foreach (var sex in new[] { "Female", "Male", "" })
                {
                    var entry = Entry(code);
                    entry.Sex = sex;
                    foreach (var row in entry.Results) row.Result = "Saved finding";
                    var saved = entry.Results[0];
                    saved.ReferenceRange = "Male=140-170 g/L\r\nFemale=120-140 g/L";
                    var before = saved.ReferenceRange;
                    var cell = Cell(Finding(Dom(Html(entry)), saved.Test), "reference")!;
                    Equal("Male=140-170 g/L | Female=120-140 g/L", cell.Value, "Both sex ranges share one reference cell for every patient");
                    Check(!cell.Descendants("br").Any(), "Reference lines are joined with text, not markup.");
                    Equal(before, saved.ReferenceRange, "Formatting never rewrites saved references");
                }
            var partial = Entry("LABCLCH");
            foreach (var row in partial.Results) row.Result = "Saved finding";
            var labelled = partial.Results[0];
            labelled.ReferenceRange = "Normal: <100 mg/dL        Pre-diabetes: 100-125 mg/dL\nDiabetes: >125 mg/dL\r\n\r\nSaved <note> & qualifier";
            var source = labelled.ReferenceRange;
            var printed = Cell(Finding(Dom(Html(partial)), labelled.Test), "reference")!.Value;
            Equal("Normal: <100 mg/dL | Pre-diabetes: 100-125 mg/dL | Diabetes: >125 mg/dL | Saved <note> & qualifier", printed,
                "Every saved reference interval and label survives compact formatting");
            Equal(source, labelled.ReferenceRange, "The source reference is unchanged");
        });
        await runner.RunAsync("Structured report: the maternal slip shows only this patient's reference line", () =>
        {
            foreach (var (sex, expected) in new[]
            {
                ("Female", "Female=120-140 g/L"), ("Male", "Male=140-170 g/L"), ("", "Male=140-170 g/L | Female=120-140 g/L")
            })
            {
                var entry = Entry("LABMAHP");
                entry.Sex = sex;
                foreach (var row in entry.Results) row.Result = "Saved";
                entry.Results.Single(row => row.Test == "Hemoglobin").ReferenceRange = "Male=140-170 g/L\nFemale=120-140 g/L";
                var cell = Finding(Dom(Html(entry)), "Hemoglobin").Elements("td").First();
                Equal(expected, cell.Descendants("span").Single(span => Classes(span).Contains("reference-text")).Value,
                    "A narrow column prints the range that applies to " + (sex.Length == 0 ? "an unknown sex" : sex));
            }
        });
        await runner.RunAsync("Structured report: flags use only saved limits and explain themselves once", () =>
        {
            var entry = Entry("LABCLCH");
            foreach (var row in entry.Results) { row.Result = "Saved"; row.LowerLimit = ""; row.UpperLimit = ""; }
            var inferred = entry.Results[0];
            inferred.ReferenceRange = "0-1";
            inferred.Result = "900";
            var plain = Html(entry);
            Check(!plain.Contains("value above", StringComparison.Ordinal) && !plain.Contains("value below", StringComparison.Ordinal),
                "Reference text must not supply an inferred numeric limit.");
            Check(!plain.Contains("below reference range", StringComparison.Ordinal), "No flag key without flags.");
            inferred.LowerLimit = "1";
            inferred.UpperLimit = "3";
            var flagged = Html(entry);
            Contains(flagged, "<td class=\"finding value above\">900</td>", "Above-range result keeps the saved value exact");
            Contains(flagged, "<td class=\"flag flag-high\" aria-label=\"Above reference range\">H</td>", "Flag column marks the high result");
            Contains(flagged, ".flag-high { color: #D11A1A; }", "High is the established red");
            Contains(flagged, ".flag-low { color: #004ED6; }", "Low is the established blue");
            Equal(1, Regex.Matches(flagged, "below reference range").Count, "The flag key prints once per report.");
            var low = entry.Results[1];
            low.Result = "0.5";
            low.LowerLimit = "1";
            low.UpperLimit = "3";
            Contains(Html(entry), "<td class=\"flag flag-low\" aria-label=\"Below reference range\">L</td>", "Low result gains its own flag");
            var exclusive = entry.Results[2];
            exclusive.Result = "200";
            exclusive.UpperLimit = "<200";
            Contains(Html(entry), "<td class=\"finding value above\">200</td>", "An exclusive upper limit flags its boundary value");
            var before = entry.Results.Select(row => (row.LowerLimit, row.UpperLimit, row.ReferenceRange)).ToArray();
            Html(entry);
            Check(before.SequenceEqual(entry.Results.Select(row => (row.LowerLimit, row.UpperLimit, row.ReferenceRange))),
                "Rendering never applies current workbook limits or mutates saved rows.");
        });
        await runner.RunAsync("Structured report: narrow columns carry the flag beside the finding", () =>
        {
            var entry = Entry("LABMAHP");
            foreach (var row in entry.Results) { row.Result = "Saved"; row.LowerLimit = ""; row.UpperLimit = ""; row.Unit = ""; }
            var hemoglobin = entry.Results.Single(row => row.Test == "Hemoglobin");
            hemoglobin.Result = "9";
            hemoglobin.Unit = "g/dL";
            hemoglobin.LowerLimit = "11";
            hemoglobin.UpperLimit = "16";
            var html = Html(entry);
            var dom = Dom(html);
            foreach (var heading in new[] { "UNIT", "REFERENCE RANGE", "FLAG" })
                Check(!html.Contains("<th scope=\"col\">" + heading + "</th>", StringComparison.Ordinal),
                    "A three-up column cannot carry a " + heading + " heading.");
            var cell = ResultCell(Finding(dom, "Hemoglobin"));
            Contains((string?)cell.Attribute("class") ?? "", "below", "The low haemoglobin keeps its blue below-range styling");
            Equal("9", string.Concat(cell.Nodes().OfType<XText>().Select(text => text.Value)).Trim(), "Only the saved value prints as the finding");
            Equal("L", Span(Finding(dom, "Hemoglobin"), "flag-low"), "The flag letter rides beside the finding");
            Equal("g/dL", Span(Finding(dom, "Hemoglobin"), "unit-inline"), "The unit rides beside the finding");
            Contains(html, "below reference range", "The key still explains the letters.");
        });
        await runner.RunAsync("Structured report: remarks, pregnancy and treatment print as statements", () =>
        {
            var urinalysis = Entry("LABURIA");
            foreach (var row in urinalysis.Results) row.Result = "";
            urinalysis.Results.Single(row => row.Test == "Color").Result = "Yellow";
            urinalysis.Results.Single(row => row.Test == "PREGNANCY TEST").Result = "NEGATIVE";
            urinalysis.Results.Single(row => row.Test == "REMARKS").Result = "Saved <remark> & note";
            var dom = Dom(Html(urinalysis));
            Check(dom.Descendants("td").All(cell => (string?)cell.Attribute("data-test") != "PREGNANCY TEST"),
                "Pregnancy is a separate assay, not a microscopy finding.");
            var pregnancy = StatementNode(dom, "PREGNANCY TEST");
            Equal("true", (string?)pregnancy.Elements("span").Last().Attribute("data-pregnancy"), "Pregnancy statement is marked");
            Equal("NEGATIVE", pregnancy.Elements("span").Last().Element("strong")?.Value, "The entire pregnancy finding is bold");
            Contains(Statement(dom, "REMARKS"), "Saved <remark> & note", "Remarks statement prints its saved text");
            Check(dom.Descendants("td").All(cell => (string?)cell.Attribute("data-test") != "REMARKS"), "Remarks never joins the findings grid.");
            Equal(1, dom.Descendants("section").Count(section => Classes(section).Contains("notes")), "One bordered notes block");
            Contains(Finding(dom, "Color").Value, "Yellow", "Findings stay out of the notes block");

            urinalysis.Results.Clear();
            urinalysis.Results.Add(new LabTestRow { Test = "PREGNANCY TEST", Result = " " });
            Contains(Html(urinalysis), "No test results entered.", "A blank pregnancy finding prints nothing.");

            var skin = Entry("LABASSS");
            foreach (var row in skin.Results) row.Result = "Saved " + row.Test;
            var skinDom = Dom(Html(skin));
            var clinical = skinDom.Descendants("div").Single(div => Classes(div).Contains("clinical"));
            Equal("Ongoing Treatment", clinical.Elements("span").First().Value, "Treatment keeps its label");
            Contains(clinical.Value, "Saved ONGOING TREATMENT", "Treatment finding prints inside the clinical block");
            Check(skinDom.Descendants("td").All(cell => (string?)cell.Attribute("data-test") != "ONGOING TREATMENT"),
                "Treatment never occupies a findings row.");
            Equal(0, skinDom.Descendants("tr").Count(row => Classes(row).Contains("band")),
                "A panel saved without sections prints as one unsectioned table.");
        });
        foreach (var (code, bold) in new[]
                 {
                     ("LABGRAM", false), ("LABCLCH", false), ("LABHEMA", true), ("LABHGB", true), ("LABURIA", true),
                     ("LABSTOE", false), ("LABASSS", false), ("LABIMSER", false), ("LABMAHP", false), ("LABCODP", false), ("LEGACY", false)
                 })
            await runner.RunAsync($"Structured report: {code} remarks use only the requested bold scope", () =>
            {
                foreach (var value in new[] { "Normal cells", "Mixed CASE remark", "123.45", "  aB <5 & >2 +/% #µ  \nNext line" })
                {
                    var entry = Entry(code);
                    entry.Results = [new() { Test = "REMARKS", Result = value }, new() { Test = "Other", Result = "Other 123" }];
                    var before = JsonSerializer.Serialize(entry.Results);
                    var html = Html(entry);
                    var dom = Dom(html);
                    var printed = StatementNode(dom, "REMARKS").Elements("span").Last();
                    Equal(value, printed.Value, "Entire remarks value retains case, whitespace and symbols");
                    Equal(bold, Classes(printed).Contains("remarks-value"), "Remarks weight for " + code);
                    Equal(bold ? 1 : 0, dom.Descendants().Count(element => Classes(element).Contains("remarks-value")),
                        "Only the remarks value is restyled");
                    Contains(html, ".remarks-value { font-weight: bold; }", "Bold applies to screen and print");
                    Equal("Other 123", ResultText(Finding(dom, "Other")), "Other results keep their styling");
                    Check(!Classes(ResultCell(Finding(dom, "Other"))).Contains("remarks-value"), "Other findings never inherit the weight.");
                    Equal(before, JsonSerializer.Serialize(entry.Results), "Rendering never mutates saved results");
                }
            });
        await runner.RunAsync("Structured report: retired categories retain names and saved rows", () =>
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
                var html = Html(entry);
                var dom = Dom(html);
                Contains(html, "<h3>" + WebUtility.HtmlEncode(category.Name) + "</h3>", "Historical report title remains mapped");
                Equal(Printed(entry).Length, Findings(dom).Count, "Historical findings remain printable for " + code);
                foreach (var row in entry.Results.Where(row => !IsStatement(row.Test)))
                    Equal(row.Result, ResultText(Finding(dom, row.Test)), "Historical finding stays with its test");
            }
        });
        await runner.RunAsync("Structured report: editable fecal units stay exact, including blank and edited", () =>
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
                var dom = Dom(Html(entry));
                Equal("  <color unit> &  ", Cell(Finding(dom, "Color"), "unit")!.Value, "Units keep whitespace and encoded text");
                Equal("", Cell(Finding(dom, "Consistency"), "unit")!.Value, "A blank unit prints blank, never a default");
                Equal(first, Cell(Finding(dom, "DIRECT FECAL SMEAR"), "unit")!.Value, "Primary smear unit is never replaced by a template unit");
                Equal(second, Cell(Finding(dom, "DIRECT FECAL SMEAR (additional)"), "unit")!.Value, "Additional smear keeps its own exact unit, even blank");
                Equal(" <cell unit> & ", Cell(Finding(dom, "CELL STRUCTURE"), "unit")!.Value, "Cell-structure unit is editable too");
                Check(before.SequenceEqual(entry.Results.Select(row => (row.Test, row.Result, row.Unit))),
                    "Rendering does not mutate saved units or order.");
            }
        });
        await runner.RunAsync("Structured report: fecal occult blood prints only when a finding is saved", () =>
        {
            var entry = Entry("LABSTOE");
            foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
            var occult = entry.Results.Single(row => row.Test == LaboratoryCategory.FecalOccultBloodTest);
            occult.Result = "POSITIVE";
            var dom = Dom(Html(entry));
            var printed = Findings(dom).Select(row => (string?)row.Elements("td").First().Attribute("data-test")).ToList();
            Equal("POSITIVE", ResultText(Finding(dom, occult.Test)), "The occult blood finding prints beside its own label");
            Equal("/lpf", Cell(Finding(dom, occult.Test), "unit")!.Value, "The occult blood unit prints exactly as saved");
            Equal("Microscopic Examination", BandFor(dom, occult.Test), "Occult blood reads inside the microscopy band");
            Equal(printed.IndexOf(occult.Test) + 1, printed.IndexOf(LaboratoryCategory.AdditionalFecalSmearTest),
                "Occult blood prints directly above the additional smear");
            occult.Result = " ";
            Check(!Html(entry).Contains("FECAL OCCULT BLOOD", StringComparison.Ordinal),
                "An occult blood assay left blank after Proceed is omitted from the sheet.");
            entry.Results.Remove(occult);
            Check(!Html(entry).Contains("FECAL OCCULT BLOOD", StringComparison.Ordinal),
                "A removed occult blood row is omitted from the sheet.");
        });
        await runner.RunAsync("Structured report: blank units hide the unit column without inventing /lpf", () =>
        {
            var entry = Entry("LABSTOE");
            for (var index = 0; index < entry.Results.Count; index++)
            {
                entry.Results[index].Result = "Saved finding " + index;
                entry.Results[index].Unit = "";
                entry.Results[index].ReferenceRange = "Saved reference " + index;
            }
            var html = Html(entry);
            Check(!html.Contains("<th scope=\"col\">UNIT</th>", StringComparison.Ordinal)
                && !html.Contains("/lpf", StringComparison.Ordinal) && !html.Contains("/hpf", StringComparison.Ordinal),
                "Blank units do not acquire template defaults.");
            Contains(html, "<th scope=\"col\">REFERENCE RANGE</th>", "Saved references still print.");
        });
        await runner.RunAsync("Structured report: custom, removed and added skin rows keep saved order and detail", () =>
        {
            foreach (var edit in new[] { "rename", "remove", "add", "combined" })
            {
                var entry = Entry("LABASSS");
                for (var index = 0; index < entry.Results.Count; index++)
                {
                    var row = entry.Results[index];
                    row.Result = "Saved <finding> & " + index;
                    row.Description = "Saved <description> & " + index;
                    row.AfbField = "Saved <AFB> & " + index;
                    row.Unit = " <unit> & ";
                    row.ReferenceRange = "Saved <reference>";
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
                var html = Html(entry);
                var dom = Dom(html);
                var expected = GroupedBySection(Printed(entry));
                var printed = Findings(dom);
                Equal(expected.Length, printed.Count, "Custom and description-only skin findings print exactly once");
                for (var index = 0; index < expected.Length; index++)
                {
                    Equal(expected[index].Test, (string?)printed[index].Elements("td").First().Attribute("data-test"), "Saved skin test, grouped under its section and in saved order");
                    Equal(expected[index].Result, ResultText(printed[index]), "Saved skin result paired with its test");
                }
                var added = expected.SingleOrDefault(row => row.Test.StartsWith("Added ", StringComparison.Ordinal));
                if (added is not null)
                {
                    var detail = Detail(Finding(dom, added.Test));
                    Contains(detail!.Value, "Description-only <saved> & finding", "A finding with only a description still prints");
                    Contains(detail.Value, "Custom <AFB>", "AFB text survives without a result");
                    Contains(BandTitles(dom).Aggregate(string.Empty, (left, right) => left + right), "Saved <skin section> &",
                        "An editable row's saved section heads its findings");
                }
                if (edit is "rename" or "combined") Check(!html.Contains("RIGHT EARLOBE", StringComparison.Ordinal), "Renamed skin labels are never restored.");
                if (edit is "remove" or "combined") Check(!html.Contains("LEFT EARLOBE", StringComparison.Ordinal), "Removed skin rows and their details are never restored.");
                Check(!html.Contains("<script", StringComparison.OrdinalIgnoreCase) && !html.Contains("<img src='https", StringComparison.OrdinalIgnoreCase),
                    "Custom skin fields cannot become executable markup.");
                Check(before.SequenceEqual(entry.Results.Select(row => (row.Test, row.Result, row.Description, row.AfbField, row.Unit))),
                    "Rendering leaves saved skin rows intact.");
            }
        });
        await runner.RunAsync("Structured report: renamed and added fecal smears survive without restoring defaults", () =>
        {
            var entry = Entry("LABSTOE");
            foreach (var row in entry.Results) row.Result = "Saved " + row.Test;
            var optional = entry.Results.Single(row => row.Test == "DIRECT FECAL SMEAR (additional)");
            optional.Test = "Ova <script>alert(\"test\")</script> & 'custom'";
            optional.Result = "Finding <img src='https://invalid.test' onerror='x'> & \"saved\"";
            optional.Unit = "<unit> & /lpf";
            optional.Description = "Saved <description> & detail";
            var added = LaboratoryCategory.CreateAdditionalFecalSmearRow();
            added.Test = "Parasite <one> & \"ova\"";
            added.Result = "Saved custom finding";
            added.Unit = "<custom> & /lpf";
            var blank = LaboratoryCategory.CreateAdditionalFecalSmearRow();
            blank.Test = "Unreported <parasite> & test";
            blank.Result = " \t";
            entry.Results.Insert(entry.Results.FindIndex(row => row.Test == "CELL STRUCTURE"), added);
            entry.Results.Insert(entry.Results.FindIndex(row => row.Test == "CELL STRUCTURE"), blank);
            entry.Results = entry.Results.Select(SavedCopy).ToList();
            var html = Html(entry);
            var dom = Dom(html);
            Equal(Printed(entry).Length, Findings(dom).Count, "Every entered fecal finding prints exactly once, and a blank one never does");
            Contains(html, WebUtility.HtmlEncode(optional.Test), "Renamed optional smear keeps its saved label");
            Equal(optional.Result, ResultText(Finding(dom, optional.Test)), "Renamed smear result stays with its test");
            Contains(html, "DIRECT FECAL SMEAR", "The saved section heading prints for added smears");
            Check(!html.Contains("DIRECT FECAL SMEAR (additional)", StringComparison.Ordinal), "Printing does not restore the original optional label.");
            Check(!html.Contains(WebUtility.HtmlEncode(blank.Test), StringComparison.Ordinal),
                "A name, section and unit alone do not constitute a finding.");
            Check(!html.Contains("<script", StringComparison.OrdinalIgnoreCase) && !html.Contains("<img src='https", StringComparison.OrdinalIgnoreCase),
                "Custom fecal test names and findings cannot become markup.");
            var order = Findings(dom).Select(row => (string?)row.Elements("td").First().Attribute("data-test")).ToList();
            Equal("DIRECT FECAL SMEAR", BandFor(dom, added.Test), "An added smear keeps its own saved section instead of joining microscopy.");
            Check(BandTitles(dom).SequenceEqual(new[] { "PHYSICAL EXAMINATION", "Microscopic Examination", "DIRECT FECAL SMEAR" }, StringComparer.OrdinalIgnoreCase),
                "Declared bands lead and the added saved section follows: " + string.Join(", ", BandTitles(dom)));
            Check(order.Contains(added.Test) && order.Count == Printed(entry).Length, "Both custom smears print once.");
        });
        await runner.RunAsync("Structured report: serology panels keep exact labels, findings and order", () =>
        {
            string[] tests = ["HBsAG", "Rapid Syphilis Test", "HIV 1/2", "Dengue NS1 Antigen", "Dengue IgG", "Dengue IgM", "Typhidot", "Rapid Malaria Test"];
            var entry = Entry("LABIMSER");
            Equal(tests.Length + 1, entry.Results.Count, "Eight current serology tests and the closing remarks line");
            Check(tests.SequenceEqual(entry.Results.Take(tests.Length).Select(row => row.Test)), "Current exact test labels and order");
            for (var index = 0; index < entry.Results.Count; index++) entry.Results[index].Result = "Saved SERO " + index;
            entry.Results = entry.Results.Select(SavedCopy).Reverse().ToList();
            var html = Html(entry);
            var dom = Dom(html);
            Check(tests.Reverse().SequenceEqual(Findings(dom).Select(row => (string?)row.Elements("td").First().Attribute("data-test"))),
                "An unsectioned panel prints in the saved order, so reversing storage reverses the slip");
            foreach (var test in tests)
                Equal("Saved SERO " + Array.IndexOf(tests, test), ResultText(Finding(dom, test)), "Saved result matched by test: " + test);
            var results = ResultsRegion(html);
            Check(!results.Contains("ALCONCEL", StringComparison.OrdinalIgnoreCase)
                && !results.Contains("EHIDIO", StringComparison.OrdinalIgnoreCase)
                && !results.Contains("LOIS", StringComparison.OrdinalIgnoreCase), "No bundled signature or license artifacts leak into the findings.");
            var historical = Entry("LABIMSER");
            historical.Results = new[] { "HBsAg (Hepatitis B Surface Antigen)", "Blood Type", "Dengue NS1 Antigen", "Dengue IgG",
                "Dengue IgM", "Rapid Syphilis Test", "HIV 1/2" }.Select((test, index) => new LabTestRow
                {
                    Test = test, Result = "Historical finding " + index, Unit = "Old <unit> " + index,
                    Description = "Historical <description> " + index, ReferenceRange = "Saved old <reference> " + index
                }).ToList();
            var historicalDom = Dom(Html(historical));
            var rows = Findings(historicalDom);
            Equal(7, rows.Count, "All seven older reference-data tests remain printable");
            for (var index = 0; index < rows.Count; index++)
            {
                Equal(historical.Results[index].Test, (string?)rows[index].Elements("td").First().Attribute("data-test"),
                    "Original label and saved order, not a renamed current label");
                Equal(historical.Results[index].Result, ResultText(rows[index]), "Original result remains paired with its test");
            }
            foreach (var current in new[] { "Typhidot", "Rapid Malaria Test" })
                Check(!historicalDom.Value.Contains(current, StringComparison.Ordinal), "Current panel cannot overwrite or add tests to historical panels.");
            var communicable = Entry("LABCODP");
            foreach (var row in communicable.Results) row.Result = "Saved communicable result";
            var communicableDom = Dom(Html(communicable));
            Check(new[] { "HBsAg (Hepatitis B Surface Antigen)", "HIV 1/2", "Rapid Syphilis Test" }
                    .SequenceEqual(Findings(communicableDom).Select(row => (string?)row.Elements("td").First().Attribute("data-test"))),
                "Communicable rows print only what was saved");
            Equal("Saved communicable result", ResultText(Finding(communicableDom, "Rapid Syphilis Test")), "Communicable findings stay with their tests");
        });
        await runner.RunAsync("Structured report: generic legacy, incomplete, modified and extra rows retain saved detail", () =>
        {
            foreach (var code in new[] { "", "UNKNOWN", "LEGACY" })
            {
                var entry = Entry(code);
                entry.Results = Enumerable.Range(0, 3).Select(index => new LabTestRow
                {
                    Test = "Legacy <test> " + index, Result = "Legacy result " + index, Unit = "<unit> " + index,
                    ReferenceRange = "Saved <reference> " + index + "\nsecond " + index, Section = "Saved <section> " + index,
                    Description = "Saved <description> " + index, AfbField = "Saved <AFB> " + index
                }).ToList();
                var html = Html(entry);
                var dom = Dom(html);
                var rows = Findings(dom);
                Contains(html, "<h3>Legacy Laboratory Request</h3>", "An unmapped code keeps its legacy title");
                Equal(3, rows.Count, "Every unmatched saved row prints for " + (code.Length == 0 ? "blank" : code));
                for (var index = 0; index < rows.Count; index++)
                {
                    Equal("Legacy <test> " + index, (string?)rows[index].Elements("td").First().Attribute("data-test"), "Saved row order is preserved.");
                    Equal("Legacy result " + index, ResultText(rows[index]), "Saved result stays paired with its test");
                    Contains(rows[index].Value, "<unit> " + index, "No generic saved text is dropped");
                    Contains(rows[index].Value, "Saved <reference> " + index + " | second " + index, "All generic saved reference text is retained");
                    var detail = Detail(rows[index])!;
                    Contains(detail.Value, "Saved <description> " + index, "Generic description survives");
                    Contains(detail.Value, "Saved <AFB> " + index, "Generic AFB survives");
                }
                Check(BandTitles(dom).SequenceEqual(new[] { "Saved <section> 0", "Saved <section> 1", "Saved <section> 2" }, StringComparer.Ordinal),
                    "Distinct saved sections stay distinct in the generic renderer.");
                AssertTagBalance(html, dom);
            }
            var edited = Entry("LABCLCH");
            foreach (var row in edited.Results) row.Result = "Saved " + row.Test;
            edited.Results.RemoveAt(0);
            edited.Results[0].Test = "Edited test";
            edited.Results.Add(new() { Test = "Extra saved test", Result = "Extra result", Description = "Extra description",
                AfbField = "Extra AFB", Unit = "Extra unit", ReferenceRange = "Extra reference" });
            var editedDom = Dom(Html(edited));
            Equal(Printed(edited).Length, Findings(editedDom).Count, "Removed, renamed and extra rows all print once");
            Contains(editedDom.Value, "Extra description", "An added row's description prints");
            Check(!editedDom.Value.Contains("Cholesterol", StringComparison.Ordinal), "A renamed saved row is never restored to its template label.");
        });
        await runner.RunAsync("Structured report: gram stain prints its finding once and never repeats the specimen", () =>
        {
            var entry = Entry("LABGRAM");
            entry.Specimen = "Whole blood";
            entry.Results.Single(row => row.Test == "RESULT").Result = "Saved <finding> & result";
            entry.Results.Single(row => row.Test == "REMARKS").Result = "Saved <remarks> & note";
            entry.Results = entry.Results.Select(SavedCopy).Reverse().ToList();
            var html = Html(entry);
            var dom = Dom(html);
            Equal("Saved <finding> & result", ResultText(Finding(dom, "RESULT")), "Gram result prints beside its own label");
            Contains(Statement(dom, "REMARKS"), "Saved <remarks> & note", "Gram remarks print as a statement");
            Check(!ResultsRegion(html).Contains("SPECIMEN", StringComparison.OrdinalIgnoreCase), "The specimen type stays in the patient details, not the findings");
            Equal(1, Regex.Matches(html, "Whole blood").Count, "Specimen remains only in the patient-details section");
            AssertTagBalance(html, dom);
        });
        await runner.RunAsync("Structured report: headings and long content survive in one self-contained document", () =>
        {
            foreach (var category in LaboratoryCategory.All)
            {
                var entry = Entry(category.Code);
                foreach (var row in entry.Results) row.Result = "Saved finding";
                var markup = Html(entry);
                Contains(markup, "<h3>" + WebUtility.HtmlEncode(category.Name) + "</h3>", "Laboratory type is present, including URINALYSIS");
                Check(!Regex.IsMatch(markup, @">\s*FINDINGS\s*:?\s*<", RegexOptions.IgnoreCase), "No static FINDINGS label remains");
                Equal(1, Regex.Matches(markup, "role=\"separator\"").Count, "Exactly one patient/results separator remains");
                Contains(markup, "<th scope=\"col\">TEST</th>", "Every laboratory names its columns");
                Contains(markup, "<th scope=\"col\" class=\"finding-head\">RESULT</th>",
                    "Every laboratory heads its centered results with the aligned RESULT column");
                AssertTagBalance(markup, Dom(markup));
            }
            var crowded = Entry("LABCLCH");
            crowded.Specimen = new string('Z', 20000) + "\nEND-SPECIMEN";
            crowded.Results = Enumerable.Range(1, 150).Select(index => new LabTestRow
            {
                Test = $"Unique row {index:D4}", Result = "Saved result", ReferenceRange = "First line\nSecond line",
                Section = index % 2 == 0 ? "Shared section" : ""
            }).ToList();
            var html = Html(crowded);
            var dom = Dom(html);
            for (var index = 1; index <= 150; index++) Contains(html, $"Unique row {index:D4}", "Untruncated result");
            Equal(150, Findings(dom).Count, "A long report keeps every row instead of clipping the overflow");
            Contains(html, "END-SPECIMEN", "Long specimen text survives");
            Contains(html, ".findings thead { display: table-header-group; }", "Headings repeat for a report that spills onto another page.");
            Check(!html.Contains("<link", StringComparison.OrdinalIgnoreCase), "No external assets.");
        });
        await runner.RunAsync("Report tables: result grids are borderless while the separator and signatures remain", () =>
        {
            var html = Html(Entry("LABCLCH"));
            Contains(html, "th, td { border: none;", "All default result cells are borderless");
            Contains(html, ".result-divider { border-top:", "The single patient/results separator remains");
            Contains(html, ".signatory .name {", "Signature name lines remain");
            Contains(html, ".findings td { border-bottom: 0.5pt solid #EAEEF2;", "Findings use hairline row rules instead of a grid");
            Contains(html, ".band td { background: #EEF1F5;", "Section bands read as bands, not as data");
            Contains(html, ".findings .test { font-weight: normal; }", "Test names stay regular weight under the bold heading");
            Contains(html, ".findings .finding { text-align: center; font-weight: bold;", "Findings are the emphasized column");
            Contains(html, ".findings th.finding-head, .findings th.flag-head { text-align: center; }",
                "The RESULT and FLAG headings sit centered over their values instead of drifting to the left edge");
        });
        await runner.RunAsync("Half-sheet contract: the findings area and the patient block shrink for print, the letterhead and signatory do not", () =>
        {
            foreach (var code in new[] { "LABURIA", "LABMAHP", "LABCLCH", "LABHEMA", "LEGACY" })
            {
                var html = Html(Entry(code));
                Contains(html, "@page { size: 8.5in 13in; margin: 0.2mm 8mm 6mm; }", code + " prints on the full long bond sheet");
                Contains(html, "padding: 0.2mm 8mm 6mm;", code + " preview matches the printed margins");
                Check(!html.Contains("size: 8.5in 6.5in", StringComparison.Ordinal) && !html.Contains("zoom:", StringComparison.Ordinal),
                    code + " never shrinks the page box, which would move the 0.2 mm top margin on long bond paper.");
                var print = PrintBlock(html);
                Contains(print, ".findings td, .findings th { font-size: 8.5pt; padding: 0.05mm 0.7mm; line-height: 1.09; }",
                    code + " compacts the findings area, and only in print");
                Contains(print, ".patient td { padding: 0.15mm 1.2mm; }",
                    code + " pays for every custom patient field in line spacing rather than in sheet depth");
                foreach (var untouched in new[] { ".letterhead", ".signatory", "body {", "@page" })
                    Check(!print.Contains(untouched, StringComparison.Ordinal), code + " print rules leave " + untouched + " alone.");
                Contains(html, ".signatory .license { font-size: 8pt; margin-top: 0.3mm; }", code + " signatory license size is unchanged");
                Contains(html, ".letterhead p { margin: 0; font-size: 8pt; line-height: 1.15; }", code + " letterhead size is unchanged");
                Check(!html.Contains("6.5pt", StringComparison.Ordinal), code + " has no unreadably small text.");
            }
            Contains(Html(Entry("LABURIA")), ".columns { display: grid; align-items: start; }", "Two-up slips share one compact results region");
            Check(!Html(Entry("LABCLCH")).Contains(".columns {", StringComparison.Ordinal),
                "A single-column laboratory carries no multi-column stylesheet.");
        });
        await runner.RunAsync("Patient details: the selected specimen type stays bold in full, partial and empty reports", () =>
        {
            foreach (var code in new[] { "LABGRAM", "LABURIA", "LABCLCH" })
                foreach (var filled in new[] { 0, 1, 2 })
                {
                    var entry = Entry(code);
                    entry.Specimen = "Whole blood <saved> & specimen";
                    for (var index = 0; index < filled; index++) entry.Results[index].Result = "Saved finding";
                    var dom = Dom(Html(entry));
                    var patient = dom.Descendants("table").Single(table => Classes(table).Contains("patient"));
                    var specimen = patient.Descendants("td").Single(cell => cell.Element("span")?.Value == "Specimen");
                    Equal(entry.Specimen, specimen.Elements("span").Last().Value, "Patient specimen stays HTML encoded");
                    Check(specimen.Descendants("strong").Any(), $"The specimen type is bold in a {code} report");
                }
        });
        await runner.RunAsync("Patient details: letterhead and saved layout match workbook metadata", () =>
        {
            var entry = Entry("LABCLCH");
            entry.PatientId = "Saved <ID>";
            entry.PatientName = "Unsplit <Patient> & Name";
            entry.PatientAddress = "Saved <address>";
            entry.CivilStatus = "Saved <status>";
            entry.PhysicianId = "Saved <physician>";
            entry.Specimen = "Saved <specimen>";
            entry.Sex = "Female <sex>";
            var html = Html(entry);
            foreach (var text in new[] { "Municipality of Malungon", "Municipal Health Office", "MALUNGON RHU CLINICAL LABORATORY",
                "Imelda St., Poblacion, Malungon, Sarangani Province", "malungon.mho@gmail.com",
                "DOH Accredited (License No. 12-0016-22-PCF-1)" }) Contains(html, text, "Letterhead");
            foreach (var value in new[] { entry.PatientId, entry.PatientName, entry.PatientAddress, entry.CivilStatus, entry.PhysicianId, entry.Specimen, entry.Sex })
                Contains(html, WebUtility.HtmlEncode(value), "Encoded saved patient metadata");
            var patient = Dom(html).Descendants("table").Single(table => Classes(table).Contains("patient"));
            var rows = patient.Descendants("tr").ToArray();
            var labels = rows.Select(row => row.Descendants("span").Where(span => Classes(span).Contains("label")).Select(span => span.Value).ToArray()).ToArray();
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
            Contains(Html(entry), "Not yet released", "Unreleased value");
        });
        await runner.RunAsync("Signatories: fixed and account-linked block is shared by every layout", () =>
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
                    Equal(expected, Footer(html), "The exact existing footer is shared by single- and multi-column reports");
                    Contains(html, $"{LabSignatory.PathologistName}</div><div class=\"license\">PRC License No. 0057095</div><div class=\"role\">Pathologist</div>", "Fixed pathologist identity");
                    Contains(html, "Saved &lt;examiner&gt;, RMT</div><div class=\"license\">PRC License No. 0012345</div><div class=\"role\">Examiner</div>", "Account-linked examiner");
                    Contains(html, Convert.ToBase64String(signatures[1].Signature!), "Exact examiner signature bytes");
                    Check(html.Contains("Saved &lt;verifier&gt;, RMT</div><div class=\"license\">PRC License No. 0076543</div><div class=\"role\">Validator</div>", StringComparison.Ordinal) == includeVerifier &&
                        html.Contains(Convert.ToBase64String(signatures[2].Signature!), StringComparison.Ordinal) == includeVerifier,
                        "Verifier identity/license/role/signature follow the switch together.");
                    Check(!html.Contains("Workbook replacement", StringComparison.Ordinal) && !html.Contains("0072844", StringComparison.Ordinal) &&
                        !html.Contains(Convert.ToBase64String(signatures[0].Signature!), StringComparison.Ordinal),
                        "No sample staff/license or mismatched pathologist signature leaks.");
                }
            }
            signatures[0].Name = LabSignatory.PathologistName;
            var signed = Entry("LABCLCH");
            signed.Signatories = signatures;
            Contains(Html(signed), Convert.ToBase64String(signatures[0].Signature!), "Matching fixed pathologist signature retained");
            signatures[1].PrcLicenseNumber = "<license>&";
            Contains(Html(signed), "PRC License No. &lt;license&gt;&amp;", "Encoded account license");
            signatures[1].UserId = null;
            Check(!Html(signed).Contains("&lt;license&gt;&amp;", StringComparison.Ordinal), "Unlinked license is not printed.");
        });
        await runner.RunAsync("Version: every laboratory stamps the build in the top-right letterhead corner", () =>
        {
            var expected = "v" + typeof(LabReportHtml).Assembly.GetName().Version!.ToString(4);
            foreach (var layout in Layouts)
            {
                var entry = Entry(layout.Code);
                foreach (var row in entry.Results) row.Result = "Saved finding";
                var markup = Html(entry);
                var stamp = Dom(markup).Descendants("div").Single(node => Classes(node).Contains("version"));
                var value = stamp.Value.Trim();
                Check(Regex.IsMatch(value, @"^v\d+\.\d+\.\d+\.\d+$"), $"{layout.Code} stamps v<major>.<minor>.<patch>.<build>: " + value);
                Check(Version.Parse(value.TrimStart('v')) >= new Version(2, 2, 0, 1),
                    $"{layout.Code} must not stamp a build older than the released 2.2.0.1: " + value);
                Equal(expected, value, $"{layout.Code} stamps the running application version");
                Check(markup.Contains(".version { position: absolute; top: 0; right: 0;", StringComparison.Ordinal)
                    && markup.Contains("margin: 0 4mm 1mm; position: relative; }", StringComparison.Ordinal)
                    && markup.Contains("padding-top: 3mm; margin: 0 4mm 1mm;", StringComparison.Ordinal),
                    $"{layout.Code} pins the stamp to the corner and keeps a header band under it, so neither seal rides over it.");
            }
        });
        await runner.RunAsync("Typography: readable screen and print text with the laboratory logo", () =>
        {
            var entry = Entry("LABHEMA");
            foreach (var row in entry.Results) row.Result = "Saved finding";
            entry.Results[0].ReferenceRange = "10-20";
            entry.Results[0].LowerLimit = "10";
            entry.Results[0].UpperLimit = "20";
            entry.Results[0].Result = "25";
            var html = Html(entry);
            var logo = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "MRHU_Logo.png"));
            Contains(html, "alt=\"Malungon RHU Clinical Laboratory\" src=\"data:image/png;base64," + Convert.ToBase64String(logo), "Bundled MRHU logo is embedded");
            Check(!html.Contains("alt=\"Department of Health\"", StringComparison.Ordinal), "Previous DOH logo is not rendered.");
            Contains(html, "color: #111; background: #fff; font: 9pt \"Segoe UI\", Arial, sans-serif; line-height: 1.15;",
                "Opaque high-contrast print text in the clinical typeface stack");
            Contains(html, "font-size: 10.5pt;", "Larger screen preview text");
            Contains(html, ".below { color: #004ED6; }", "Below-range blue is unchanged");
            Contains(html, ".above { color: #D11A1A; }", "Above-range red is unchanged");
            Contains(html, "font-variant-numeric: tabular-nums;", "Numeric findings align in columns");
            Contains(html, "<th scope=\"col\" class=\"flag-head\">FLAG</th>", "The flag heading is marked for its own spacing rule");
            Contains(html, ".findings th.flag-head { white-space: nowrap; }",
                "FLAG stays on one line instead of breaking as FLA/G in the narrow flag column");
        });
        await runner.RunAsync("Typography: logo sizes and the title line hold across every category and legacy layout", () =>
        {
            foreach (var code in LaboratoryCategory.All.Select(category => category.Code).Append("LEGACY"))
            {
                var html = Html(Entry(code));
                Contains(html, ".logo { width: 25mm; height: 25mm; object-fit: contain; flex-shrink: 0; }",
                    "Both letterhead seals are drawn in the one box");
                Contains(html, "<img class=\"logo\"" + LogoRoom("MRHU_Logo.png", 25) + " alt=\"Municipality of Malungon\"",
                    "The seal is held to the height the laboratory mark already takes");
                Contains(html, "<img class=\"logo\"" + LogoRoom("MRHU_Logo.png", 25) + " alt=\"Malungon RHU Clinical Laboratory\"",
                    "The laboratory logo keeps the room its own shipped file stood at");
                Check(!html.Contains("—", StringComparison.Ordinal) && !html.Contains("\\2014", StringComparison.Ordinal),
                    "No em dash remains in the report title or headings.");
            }
            foreach (var code in new[] { "LABCLCH", "LABHEMA", "LABURIA" })
            {
                var html = Html(Entry(code));
                Contains(html, "<div class=\"title\" data-unit=\"title.1\"><h2>Laboratory Test Report</h2><h3>" +
                    WebUtility.HtmlEncode(Category(code).Name) + "</h3></div><table class=\"patient\"",
                    "Laboratory type is the only text on the centered line below the title");
                Contains(html, "h3 { font-size: 10pt; margin: 0; display: block;", "Laboratory type line is a centered block");
                var entry = Entry(code);
                entry.Results[0].Result = "5.2";
                var filled = Html(entry);
                Contains(filled, ".results { line-height: 1.5; }", "Results area keeps its airier screen spacing");
                Contains(filled, ".letterhead p { margin: 0; font-size: 8pt; line-height: 1.15; }", "Letterhead line spacing is 1.15");
                var wrapper = filled.IndexOf("<div class=\"result-divider\" role=\"separator\"></div><div class=\"results\">", StringComparison.Ordinal);
                var table = filled.IndexOf("aria-label=\"Saved laboratory results\"", StringComparison.Ordinal);
                var signatures = filled.IndexOf("</div><section class=\"signatures\"", StringComparison.Ordinal);
                Check(wrapper >= 0 && table > wrapper && signatures > table, $"Results ordering broken for {code}");
            }
            var blank = Entry("LABCLCH");
            blank.Results = [];
            Contains(Html(blank), "<div class=\"result-divider\" role=\"separator\"></div><div class=\"results\">" +
                "<p class=\"empty-results\" data-unit=\"results.1\">No test results entered.</p></div><section class=\"signatures\"",
                "Empty report message stays inside the spaced results region");
        });
        Console.WriteLine($"Workbook report results: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
    }

    private static LaboratoryCategory Category(string code) => LaboratoryCategory.All.Single(category => category.Code == code);

    private static LabEntryRecord Entry(string code)
    {
        var category = LaboratoryCategory.All.FirstOrDefault(item => item.Code == code);
        return new LabEntryRecord
        {
            LaboratoryCode = code, PatientName = "Saved patient", PatientId = "Saved ID", PatientAddress = "Saved address",
            DateOfBirth = new DateTime(1987, 6, 23), DateTimeReceived = new DateTime(2024, 4, 15, 9, 15, 0),
            DateTimeReleased = new DateTime(2024, 4, 15, 13, 45, 0), Specimen = "Saved specimen",
            Results = category?.CreateRows().ToList() ?? []
        };
    }

    private static LabTestRow SavedCopy(LabTestRow row) => new()
    {
        Test = row.Test, Section = row.Section, Result = row.Result, Unit = row.Unit, ReferenceRange = row.ReferenceRange,
        LowerLimit = row.LowerLimit, UpperLimit = row.UpperLimit, Description = row.Description, AfbField = row.AfbField
    };

    private static string Html(LabEntryRecord entry) => LabReportHtml.Build(entry);

    // The room a letterhead image is drawn in: as wide as the sheet draws that slot and no taller than the artwork
    // shipped with it, so a picture of another shape is fitted inside the same rectangle.
    private static string LogoRoom(string fileName, double widthMm)
    {
        var head = new byte[24];
        using (var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Assets", fileName)))
        {
            if (stream.Read(head, 0, head.Length) < head.Length) return string.Empty;
        }
        var imageWidth = (head[16] << 24) | (head[17] << 16) | (head[18] << 8) | head[19];
        var imageHeight = (head[20] << 24) | (head[21] << 16) | (head[22] << 8) | head[23];
        if (imageWidth <= 0 || imageHeight <= 0) return string.Empty;
        var aspect = (double)imageWidth / imageHeight;
        return " style=\"max-height:" + (widthMm / aspect).ToString("0.##", CultureInfo.InvariantCulture) + "mm\"";
    }

    // Pregnancy is an assay and remarks a free-text note, so both close the slip as statements; ongoing
    // treatment is clinical context rather than a performed test.
    private static bool IsStatement(string test) =>
        LaboratoryCategory.IsRemarks(test) || test.Trim().Equals("PREGNANCY TEST", StringComparison.OrdinalIgnoreCase)
        || test.Trim().Equals("ONGOING TREATMENT", StringComparison.OrdinalIgnoreCase);

    private static bool HasEntry(LabTestRow row) => !string.IsNullOrWhiteSpace(row.Result) || !string.IsNullOrWhiteSpace(row.Description)
        || !string.IsNullOrWhiteSpace(row.AfbField);

    private static LabTestRow[] Printed(LabEntryRecord entry) =>
        entry.Results.Where(row => HasEntry(row) && !IsStatement(row.Test)).ToArray();

    // The report keeps findings together per saved section: a row joins its own band instead of staying at
    // its raw saved position, while rows inside one band keep the order they were saved in.
    private static LabTestRow[] GroupedBySection(LabTestRow[] rows)
    {
        var titles = new List<string>();
        var byTitle = new Dictionary<string, List<LabTestRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var title = row.Section.Trim();
            if (!byTitle.TryGetValue(title, out var group))
            {
                group = [];
                byTitle[title] = group;
                titles.Add(title);
            }
            group.Add(row);
        }
        return titles.SelectMany(title => byTitle[title]).ToArray();
    }

    // Mirrors the report's own compact rendering of a saved reference block.
    private static string Reference(string saved, bool inline, string sex)
    {
        var parts = Regex.Split(saved, @"\r\n|\r|\n|[ \t]{2,}(?=[A-Za-z][A-Za-z -]*:)").Select(part => part.Trim())
            .Where(part => part.Length > 0).ToList();
        if (!inline || sex.Trim().Length == 0) return string.Join(" | ", parts);
        return parts.FirstOrDefault(part => part.StartsWith(sex.Trim(), StringComparison.OrdinalIgnoreCase)) ?? string.Join(" | ", parts);
    }

    /// <summary>Parses the report body the way the print engine has to: unbalanced or malformed markup fails here first.</summary>
    private static XElement Dom(string html)
    {
        var start = html.IndexOf("<body>", StringComparison.Ordinal);
        Check(start >= 0, "Report has a body.");
        var body = html[(start + 6)..html.LastIndexOf("</body>", StringComparison.Ordinal)];
        body = Regex.Replace(body, "<(col|img|br|hr|input|meta)((?:\\s[^>]*)?)>", "<$1$2 />");
        body = body.Replace("&nbsp;", "&#160;").Replace("&middot;", "&#183;");
        return XDocument.Parse("<root>" + body + "</root>").Root!;
    }

    private static void AssertTagBalance(string html, XElement dom)
    {
        foreach (var tag in new[] { "table", "thead", "tbody", "colgroup", "tr", "th", "td", "div", "span", "section" })
            Equal(Regex.Matches(html, "<" + tag + "[ >]").Count, dom.Descendants(tag).Count(), "Every <" + tag + "> is opened once and closed.");
    }

    private static List<XElement> Findings(XElement root) => root.Descendants("tr")
        .Where(row => (string?)row.Elements("td").FirstOrDefault()?.Attribute("data-test") is not null).ToList();

    private static XElement Finding(XElement root, string test) => root.Descendants("td")
        .Single(cell => (string?)cell.Attribute("data-test") == test).Parent!;

    private static XElement ResultCell(XElement row) => row.Elements("td").ElementAt(1);

    private static string ResultText(XElement row) => string.Concat(ResultCell(row).Nodes().OfType<XText>().Select(text => text.Value)).Trim();

    private static XElement? Cell(XElement row, string className) => row.Elements("td")
        .FirstOrDefault(cell => Classes(cell).Contains(className));

    private static string ReferenceText(XElement row, bool inline) => inline
        ? string.Join(" | ", row.Elements("td").First().Descendants("span").Where(span => Classes(span).Contains("reference-text")).Select(span => span.Value))
        : Cell(row, "reference")?.Value ?? string.Empty;

    private static string Span(XElement row, string className) => row.Descendants("span")
        .Single(span => Classes(span).Contains(className)).Value;

    private static XElement? Detail(XElement row) => row.ElementsAfterSelf("tr").FirstOrDefault(item => Classes(item).Contains("detail"));

    private static string[] BandTitles(XElement root) => root.Descendants("tr")
        .Where(row => Classes(row).Contains("band")).Select(row => row.Element("td")!.Value).ToArray();

    // The band a finding prints under: the last heading above it inside its own column's table.
    private static string BandFor(XElement root, string test)
    {
        var row = Finding(root, test);
        return row.Ancestors("table").Single().Descendants("tr")
            .Where(item => Classes(item).Contains("band") && item.ElementsAfterSelf("tr").Contains(row))
            .Select(item => item.Element("td")!.Value).Last();
    }

    private static XElement StatementNode(XElement root, string test)
    {
        var note = root.Descendants("div").FirstOrDefault(div => Classes(div).Contains("note")
            && div.Elements("span").FirstOrDefault(span => Classes(span).Contains("note-label"))?.Value == test);
        if (note is not null) return note;
        if (test.Trim().Equals("ONGOING TREATMENT", StringComparison.OrdinalIgnoreCase))
            return root.Descendants("div").Single(div => Classes(div).Contains("clinical"));
        throw new TestFailure("No statement block prints for " + test);
    }

    private static string Statement(XElement root, string test) => StatementNode(root, test).Value;

    private static string Rendered(XElement root, string test) =>
        IsStatement(test) ? Statement(root, test) : Finding(root, test).Value;

    private static string[] Classes(XElement element) => ((string?)element.Attribute("class") ?? string.Empty)
        .Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static string PrintBlock(string html)
    {
        var start = html.IndexOf("@media print {", StringComparison.Ordinal);
        Check(start >= 0, "The report has print-only rules.");
        return html[start..html.IndexOf("</style>", start, StringComparison.Ordinal)];
    }

    private static string Footer(string html) => html[html.IndexOf("<section class=\"signatures\"", StringComparison.Ordinal)..];

    // The printed findings and notes, i.e. everything the saved rows control between the divider and the signatures.
    private static string ResultsRegion(string html)
    {
        var start = html.IndexOf("<div class=\"results\">", StringComparison.Ordinal);
        var end = html.IndexOf("<section class=\"signatures\"", StringComparison.Ordinal);
        Check(start >= 0 && end > start, "The report has a results region.");
        return html[start..end];
    }

    private static void Contains(string actual, string expected, string message) => Check(actual.Contains(expected, StringComparison.Ordinal), message);
    private static void Equal<T>(T expected, T actual, string message) => Check(EqualityComparer<T>.Default.Equals(expected, actual), message + $": expected '{expected}', actual '{actual}'.");
    private static void Check(bool condition, string message) { if (!condition) throw new TestFailure(message); }
}
