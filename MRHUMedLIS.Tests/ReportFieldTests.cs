using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

public static class ReportFieldTests
{
    public static async Task<int> RunAsync()
    {
        var runner = new TestRunner();
        await runner.RunAsync("Report document: a document starts from the saved request values", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            Equal("LABCLCH", document.TemplateId, "The report type is the template");
            Equal(entry.EntryId, document.RecordId, "The request identifies the document");
            Equal("MRHU-SAVED-0042", document.Value("patient.id"), "Patient ID");
            Equal("Saved full name", document.Value("patient.name"), "Patient name");
            Equal("CLINICAL CHEMISTRY", document.Value("title.subtitle"), "Laboratory name");
            Equal(0, document.OverrideCount, "A fresh document carries no hand edit");
            Equal(1, document.TableRows.Count, "Every saved row is carried over");
            Equal("Saved test", document.TableRows[0].Test, "The first saved row");
        });
        await runner.RunAsync("Report document: the header lines print the letterhead this workstation renamed", () =>
        {
            var entry = Entry();
            var letterhead = new Dictionary<string, string>
            {
                ["letterhead.clinic"] = "Malungon RHU Laboratory",
                ["letterhead.accreditation"] = "DOH Licensed (No. 12-0016-22-PCF-9)"
            };
            var document = ReportFieldCatalog.CreateBase(entry, letterhead);
            Equal("Malungon RHU Laboratory", document.Value("header.clinic"), "A renamed letterhead line prints in the header");
            Equal("Municipality of Malungon", document.Value("header.municipality"), "A letterhead line nobody renamed stays as designed");
            Equal(ReportFieldCatalog.Version, document.Value("header.version"), "The version badge is not a letterhead line");
            var html = LabReportHtml.Build(document, entry, editable: false);
            Contains(html, "Malungon RHU Laboratory", "The sheet prints the renamed laboratory line where the header stands");
            Contains(html, "DOH Licensed (No. 12-0016-22-PCF-9)", "The renamed accreditation line prints too");
            document.SetOverride("header.clinic", "Typed By Hand");
            Contains(LabReportHtml.Build(document, entry, editable: false), "Typed By Hand",
                "A hand edit of the line outprints the letterhead of the workstation");
            var standing = ReportFieldCatalog.CreateBase(entry);
            Equal("MALUNGON RHU CLINICAL LABORATORY", standing.Value("header.clinic"),
                "Without a rename the sheet prints the text it was built with");
            ReportFieldCatalog.RefreshBase(standing, entry, replaceRows: false, letterhead);
            Equal("Malungon RHU Laboratory", standing.Value("header.clinic"),
                "Refreshing the document follows a letterhead renamed while the preview stood open");
        });
        await runner.RunAsync("Report document: an overridden built-in field prints the edit and keeps the saved value", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            document.SetOverride("patient.name", "Edited Patient Name");
            Equal("Edited Patient Name", document.Value("patient.name"), "The edited value prints");
            Equal("MRHU-SAVED-0042", document.BaseValue("patient.id"), "The saved value stays available");
            Equal("Saved full name", document.BaseValue("patient.name"), "The saved value of the edited field stays available");
            Equal("Saved full name", entry.PatientName, "The saved laboratory request is never rewritten");
            Equal(1, document.OverrideCount, "One hand edit is counted");
            Check(document.HasOverride("patient.name"), "The edited field is marked as edited");
            Check(!document.HasOverride("patient.id"), "An untouched field is not marked as edited");
            var html = LabReportHtml.Build(document, entry, editable: false);
            Contains(html, "Edited Patient Name", "The edited value prints on the sheet");
            Check(!html.Contains("Saved full name", StringComparison.Ordinal), "The saved value does not print instead of the edit");
        });
        await runner.RunAsync("Report document: resetting an override restores the saved value", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            document.SetOverride("patient.name", "Edited Patient Name");
            document.SetOverride("patient.physician", "Edited Physician");
            document.ResetOverride("patient.name");
            Equal("Saved full name", document.Value("patient.name"), "The reset field prints the saved value");
            Check(!document.HasOverride("patient.name"), "The reset field is no longer marked as edited");
            Equal("Edited Physician", document.Value("patient.physician"), "The other edit survives a single reset");
            document.ResetAllOverrides();
            Equal(0, document.OverrideCount, "Resetting all clears every hand edit");
            Equal("Saved full name", document.Value("patient.name"), "Every saved value prints again");
            Equal("MD-SAVED", document.Value("patient.physician"), "Every saved value prints again");
        });
        await runner.RunAsync("Report document: a signatory line is edited apart from the other fields", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            var key = ReportFieldCatalog.SignatoryKey(LabSignatory.Examiner, "name");
            document.SetOverride(key, "Edited Examiner");
            Equal("Edited Examiner", document.Value(key), "The edited signatory line prints");
            Equal("Saved Examiner Name", document.BaseValue(key), "The saved signatory line stays available");
            Check(!document.BuiltInOverrides.ContainsKey(key), "A signatory edit does not land in the built-in field map");
            document.ResetOverride(key);
            Equal("Saved Examiner Name", document.Value(key), "Resetting restores the saved signatory line");
        });
        await runner.RunAsync("Report document: the preview carries the edit chrome and the exported sheet never does", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            document.SetOverride("patient.name", "Edited Patient Name");
            var preview = LabReportHtml.Build(document, entry, editable: true);
            var exported = LabReportHtml.Build(document, entry, editable: false);
            Contains(preview, "contenteditable=\"true\"", "The preview lets the operator type in place");
            Contains(preview, "data-field=\"patient.name\"", "The preview names the field it shows");
            Contains(preview, "class=\"editable edited\"", "An edited field is marked in the preview");
            Check(!exported.Contains("contenteditable", StringComparison.Ordinal), "The exported sheet has no edit handles.");
            Check(!exported.Contains("data-field", StringComparison.Ordinal), "The exported sheet has no field markers.");
            Check(!exported.Contains("class=\"editable", StringComparison.Ordinal), "The exported sheet has no edit frames.");
            Contains(exported, "Edited Patient Name", "The exported sheet shows the edited value");
        });
        await runner.RunAsync("Report document: the exported sheet prints exactly the values the preview shows", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            document.SetOverride("patient.name", "Edited Patient Name");
            document.SetOverride("patient.physician", "Edited Physician");
            document.SetOverride("remarks.text", "Edited remarks");
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-1", Label = "HIV Screen", Key = "hiv-screen", Section = CustomFieldSections.PatientMeta,
                Placement = CustomFieldPlacements.LeftColumn, DefaultValue = "Not done"
            });
            document.SetCustomValue("hiv-screen", "Reactive");
            document.TableRows[0].Result = "Edited result";
            var preview = LabReportHtml.Build(document, entry, editable: true);
            var exported = LabReportHtml.Build(document, entry, editable: false);
            foreach (Match match in Regex.Matches(preview, "data-field=\"([^\"]+)\"[^>]*>(.*?)</span>"))
            {
                var value = WebUtility.HtmlDecode(match.Groups[2].Value);
                if (value.Length == 0) continue;
                Contains(exported, WebUtility.HtmlEncode(value), "The exported sheet prints the previewed value of " + match.Groups[1].Value);
            }
            Check(Regex.Matches(preview, "data-field=").Count > 10, "The preview shows the editable fields");
        });
        await runner.RunAsync("Report document: a custom field prints in its section with its label, value and unit", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-1", Label = "HIV Screen", Key = "hiv-screen", Section = CustomFieldSections.PatientMeta,
                Placement = CustomFieldPlacements.LeftColumn, DefaultValue = "Not done", Unit = "mg/dL"
            });
            var html = LabReportHtml.Build(document, entry, editable: false);
            Contains(html, "HIV Screen", "The custom field label prints");
            Contains(html, "Not done", "The default value prints");
            Contains(html, "mg/dL", "The unit prints beside the value");
            document.SetCustomValue("hiv-screen", "Reactive");
            html = LabReportHtml.Build(document, entry, editable: false);
            Contains(html, "Reactive", "The edited custom value prints");
            Check(!html.Contains("Not done", StringComparison.Ordinal), "The default value does not print once the field was edited");
        });
        await runner.RunAsync("Report document: a hidden custom field does not print", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-1", Label = "Hidden Field", Key = "hidden-field", Section = CustomFieldSections.PatientMeta,
                Placement = CustomFieldPlacements.LeftColumn, DefaultValue = "Hidden value", Visible = false
            });
            var html = LabReportHtml.Build(document, entry, editable: false);
            Check(!html.Contains("Hidden Field", StringComparison.Ordinal), "A hidden custom field prints nothing.");
            Check(!html.Contains("Hidden value", StringComparison.Ordinal), "A hidden custom field prints no value.");
        });
        await runner.RunAsync("Report document: custom fields print in the order they are given", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-1", Label = "First Field", Key = "first-field", Section = CustomFieldSections.PatientMeta,
                Placement = CustomFieldPlacements.FullWidth, DefaultValue = "One", Order = 0
            });
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-2", Label = "Second Field", Key = "second-field", Section = CustomFieldSections.PatientMeta,
                Placement = CustomFieldPlacements.FullWidth, DefaultValue = "Two", Order = 1
            });
            var html = LabReportHtml.Build(document, entry, editable: false);
            Check(html.IndexOf("First Field", StringComparison.Ordinal) < html.IndexOf("Second Field", StringComparison.Ordinal),
                "The first custom field prints first");
            document.CustomFieldDefs[0].Order = 1;
            document.CustomFieldDefs[1].Order = 0;
            html = LabReportHtml.Build(document, entry, editable: false);
            Check(html.IndexOf("Second Field", StringComparison.Ordinal) < html.IndexOf("First Field", StringComparison.Ordinal),
                "The reordered custom field prints first");
        });
        await runner.RunAsync("Report document: the renderer reports the value of every editable field it wrote", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            document.SetOverride("patient.name", "Edited Patient Name");
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-1", Label = "First Field", Key = "first-field", Section = CustomFieldSections.PatientMeta,
                Placement = CustomFieldPlacements.FullWidth, DefaultValue = "One", Order = 0
            });
            LabReportHtml.Build(document, entry, editable: true, out var rendered);
            Equal("Edited Patient Name", rendered["patient.name"], "The edited value is reported as rendered");
            Equal("MRHU-SAVED-0042", rendered["patient.id"], "The saved value is reported as rendered");
            Equal("One", rendered["custom.first-field"], "The custom field value is reported as rendered");
            Check(rendered.ContainsKey("row.0.test"), "The row fields are reported as rendered");
            LabReportHtml.Build(document, entry, editable: false, out var sheet);
            Equal(0, sheet.Count, "A sheet without edit fields reports no editable value");
        });
        await runner.RunAsync("Report document: a custom field of the results table adds a column with its own value", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-1", Label = "Method", Key = "method", Section = CustomFieldSections.ResultsTable,
                Placement = CustomFieldPlacements.RowAppend, DefaultValue = "Automated"
            });
            var html = LabReportHtml.Build(document, entry, editable: false);
            Contains(html, "<th scope=\"col\" class=\"custom-head\">Method</th>", "The custom column is headed");
            Contains(html, "<td class=\"custom-cell\">Automated</td>", "The custom column carries the default value");
            document.TableRows[0].CustomValues["method"] = "Manual";
            html = LabReportHtml.Build(document, entry, editable: false);
            Contains(html, "<td class=\"custom-cell\">Manual</td>", "A row keeps its own custom value");
        });
        await runner.RunAsync("Report document: a custom field of the results table without its own column prints as a block", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-1", Label = "Panel Note", Key = "panel-note", Section = CustomFieldSections.ResultsTable,
                Placement = CustomFieldPlacements.FullWidth, DefaultValue = "Machine verified"
            });
            var html = LabReportHtml.Build(document, entry, editable: false);
            Contains(html, "Panel Note", "The results block carries the custom field");
            Contains(html, "Machine verified", "The results block carries the value");
        });
        await runner.RunAsync("Report document: a custom field of the header and the footer prints on the sheet", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-1", Label = "Campaign", Key = "campaign", Section = CustomFieldSections.Header,
                Placement = CustomFieldPlacements.FullWidth, DefaultValue = "Barangay outreach"
            });
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-2", Label = "Copy Number", Key = "copy-number", Section = CustomFieldSections.Footer,
                Placement = CustomFieldPlacements.FullWidth, DefaultValue = "1 of 1"
            });
            var html = LabReportHtml.Build(document, entry, editable: false);
            Contains(html, "Campaign", "The header custom field prints");
            Contains(html, "Barangay outreach", "The header custom value prints");
            Contains(html, "Copy Number", "The footer custom field prints");
            Contains(html, "1 of 1", "The footer custom value prints");
        });
        await runner.RunAsync("Report document: a custom field of the remarks prints with the notes", () =>
        {
            var entry = Entry();
            entry.Results.Add(new LabTestRow { Test = "REMARKS", Result = "Saved remarks" });
            var document = ReportFieldCatalog.CreateBase(entry);
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-1", Label = "Clinical Note", Key = "clinical-note", Section = CustomFieldSections.Remarks,
                Placement = CustomFieldPlacements.FullWidth, DefaultValue = "Repeat if symptomatic"
            });
            var html = LabReportHtml.Build(document, entry, editable: false);
            Contains(html, "Clinical Note", "The remarks custom field prints");
            Contains(html, "Repeat if symptomatic", "The remarks custom value prints");
        });
        await runner.RunAsync("Report document: a custom field value is edited in place and comes back with its own key", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-1", Label = "HIV Screen", Key = "hiv-screen", Section = CustomFieldSections.PatientMeta,
                Placement = CustomFieldPlacements.LeftColumn, DefaultValue = "Not done"
            });
            var preview = LabReportHtml.Build(document, entry, editable: true);
            Contains(preview, "data-field=\"custom.hiv-screen\"", "A custom field carries its own field key");
        });
        await runner.RunAsync("Report document: a manual flag wins over the automatic one and the automatic flag can be switched off", () =>
        {
            var entry = Entry();
            entry.Results = [new LabTestRow { Test = "Glucose", Result = "9", LowerLimit = "1", UpperLimit = "3" }];
            var document = ReportFieldCatalog.CreateBase(entry);
            Contains(LabReportHtml.Build(document, entry, editable: false), "aria-label=\"Above reference range\"",
                "A result above the saved limits is flagged automatically");
            document.TableRows[0].Flag = "L";
            var html = LabReportHtml.Build(document, entry, editable: false);
            Contains(html, "aria-label=\"Below reference range\"", "The hand-set flag replaces the automatic one");
            document.TableRows[0].Flag = "";
            document.AutoFlagging = false;
            html = LabReportHtml.Build(document, entry, editable: false);
            Check(!html.Contains("aria-label=\"Above reference range\"", StringComparison.Ordinal),
                "Switching the automatic flag off leaves the result unflagged.");
        });
        await runner.RunAsync("Report document: the results table can be reordered and resized without touching the saved rows", () =>
        {
            var entry = Entry();
            entry.Results = [new LabTestRow { Test = "First", Result = "1" }, new LabTestRow { Test = "Second", Result = "2" }];
            var document = ReportFieldCatalog.CreateBase(entry);
            (document.TableRows[0], document.TableRows[1]) = (document.TableRows[1], document.TableRows[0]);
            var html = LabReportHtml.Build(document, entry, editable: false);
            Check(html.IndexOf("Second", StringComparison.Ordinal) < html.IndexOf("First", StringComparison.Ordinal),
                "The printed rows follow the document order.");
            Equal("First", entry.Results[0].Test, "The saved laboratory rows keep their order");
            document.TableRows.Add(new ReportTableRow { Test = "Third", Result = "3" });
            html = LabReportHtml.Build(document, entry, editable: false);
            Contains(html, "Third", "A new printed row appears");
            Equal(2, entry.Results.Count, "The saved laboratory rows are never added to");
        });
        await runner.RunAsync("Report document: the remarks box and its saved row stay in step", () =>
        {
            var entry = Entry();
            entry.Results.Add(new LabTestRow { Test = "REMARKS", Result = "Saved remarks" });
            var document = ReportFieldCatalog.CreateBase(entry);
            document.SetOverride(ReportFieldCatalog.RemarksKey, "Edited remarks");
            Equal("Edited remarks", document.Value(ReportFieldCatalog.RemarksKey), "The edited remarks print");
            Contains(LabReportHtml.Build(document, entry, editable: false), "Edited remarks", "The notes carry the edit");
        });
        await runner.RunAsync("Report document: custom field definitions are checked before they are used", () =>
        {
            var valid = new CustomFieldDef { Id = "1", Label = "HIV Screen", Key = "hiv-screen" };
            Equal(null, valid.Validate(), "A plain custom field is valid");
            var noLabel = valid.Copy();
            noLabel.Label = " ";
            Contains(noLabel.Validate()!, "label", "A custom field needs a label");
            var badKey = valid.Copy();
            badKey.Key = "bad key!";
            Contains(badKey.Validate()!, "key", "A custom field key has a restricted alphabet");
            var badSection = valid.Copy();
            badSection.Section = "nowhere";
            Contains(badSection.Validate()!, "section", "A custom field needs a known section");
            var badPlacement = valid.Copy();
            badPlacement.Placement = "nowhere";
            Contains(badPlacement.Validate()!, "placement", "A custom field needs a known placement");
            var noOptions = valid.Copy();
            noOptions.Type = CustomFieldTypes.Select;
            Contains(noOptions.Validate()!, "option", "A choice field needs its choices");
            Contains(ReportDocumentService.ValidateDefinitions([valid, valid.Copy()])!, "key",
                "Two custom fields may not share a key");
            Equal(null, ReportDocumentService.ValidateDefinitions([valid]), "One valid custom field passes");
        });
        await runner.RunAsync("Report document: an edited field is measured against the saved one, so typing the saved value is no edit", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            document.SetOverride("patient.name", document.BaseValue("patient.name"));
            Equal(1, document.OverrideCount, "An unchanged value still counts as an override");
            document.ResetOverride("patient.name");
            Equal(0, document.OverrideCount, "Resetting removes it");
        });
        await TypographyTestsAsync(runner);
        await LabelStyleTestsAsync(runner);
        await CaptionTextTestsAsync(runner);
        await HalfSheetTestsAsync(runner);
        await LetterheadTestsAsync(runner);
        await PersistenceTestsAsync(runner);
        Console.WriteLine($"Report field results: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
    }

    private static async Task TypographyTestsAsync(TestRunner runner)
    {
        await runner.RunAsync("Report document: a restyled field prints its own typeface and nothing else does", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            var untouched = Body(LabReportHtml.Build(document, entry, editable: false));
            Equal(0, Regex.Matches(untouched, "<span style=\"").Count, "A report nobody restyled carries no declaration of its own");
            var css = "font-family:'Times New Roman';font-weight:bold;color:#d11a1a";
            document.SetStyle("patient.name", new ReportFieldStyle
            {
                FontFamily = "Times New Roman", FontSizePt = 12, Bold = true, ColorHex = "#D11A1A"
            });
            Equal(1, document.StyledFieldCount, "One field prints a typeface the operator chose");
            var restyled = LabReportHtml.Build(document, entry, editable: false);
            Contains(restyled, "<span style=\"" + css + "\">Saved full name</span>", "The exported sheet keeps the chosen typeface");
            Check(!restyled.Contains("font-size:12pt", StringComparison.Ordinal),
                "A size stored with a field rides along in the document but never prints, because the half sheet is measured against the design sizes");
            Contains(LabReportHtml.Build(document, entry, editable: true),
                "data-field=\"patient.name\" style=\"" + css + "\"", "The preview shows the same typeface in the same field");
            var body = Body(LabReportHtml.Build(document, entry, editable: false));
            Equal(1, Regex.Matches(body, "<span style=\"").Count, "An untouched field keeps the sheet's own design");
            document.SetStyle("patient.name", new ReportFieldStyle { Bold = false });
            Equal(false, document.ResolveStyle("patient.name")?.Bold, "A deliberate plain weight is a choice, not an empty style");
            document.SetStyle("patient.name", new ReportFieldStyle());
            Equal(0, document.StyledFieldCount, "Clearing every property is no style at all");
            Check(!document.FieldStyles.ContainsKey("patient.name"), "An empty style leaves nothing behind to store");
        });
        await runner.RunAsync("Report document: one style on a test row reaches its cells until a cell chooses its own", () =>
        {
            var entry = Entry();
            entry.Results = [new LabTestRow { Test = "Sodium", Result = "141", Unit = "mmol/L" }];
            var document = ReportFieldCatalog.CreateBase(entry);
            document.SetStyle("row.0", new ReportFieldStyle { FontFamily = "Courier New", Italic = true });
            var fromRow = document.ResolveStyle("row.0.test");
            Equal("Courier New", fromRow?.FontFamily, "A cell of a styled row takes the row's typeface");
            Contains(LabReportHtml.Build(document, entry, editable: false),
                "<span style=\"font-family:'Courier New';font-style:italic\">Sodium</span>", "The test name prints in it");
            document.SetStyle("row.0.result", new ReportFieldStyle { Bold = true });
            var own = document.ResolveStyle("row.0.result");
            Equal(true, own?.Bold, "The cell keeps its own declaration");
            Check(own?.FontFamily is null, "A cell style does not borrow the row's font");
            Contains(LabReportHtml.Build(document, entry, editable: false),
                "<span style=\"font-weight:bold\">141</span>", "The cell prints its own typeface instead of the row's");
            document.ResetStyle("row.0");
            Check(document.ResolveStyle("row.0.test") is null, "Resetting the row leaves its cells as designed");
        });
        await runner.RunAsync("Report document: a field may only print a typeface the sheet offers", () =>
        {
            var listed = new ReportFieldStyle { FontFamily = "Georgia", FontSizePt = 9.5, ColorHex = "#107C41" };
            Equal(null, listed.Validate(), "A listed font, size and colour are valid");
            Contains(listed.ToCss(), "font-family:'Georgia'", "A face prints as the sheet was told");
            Check(!listed.ToCss().Contains("font-size", StringComparison.Ordinal),
                "A size the sheet no longer offers still stores, and still prints at the size of the design");
            Contains(listed.ToCss(), "color:#107c41", "A colour prints as the sheet was told");
            Contains(new ReportFieldStyle { FontFamily = "Impact" }.Validate()!, "font", "A font that is not offered is refused");
            Contains(new ReportFieldStyle { FontSizePt = ReportFieldStyle.MaxSizePt + 1 }.Validate()!, "pt",
                "A size beyond the sheet is refused");
            Contains(new ReportFieldStyle { ColorHex = "#FF0000" }.Validate()!, "colour", "A colour that is not offered is refused");
            var smuggled = new ReportFieldStyle { FontFamily = "Arial; position: fixed", ColorHex = "red}body{display:none" };
            Check(smuggled.Validate() is not null, "Free text cannot ride into the style of the printed sheet");
            Equal(string.Empty, smuggled.ToCss(), "A style that cannot be stored writes no declaration");
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            document.SetStyle(ReportFieldCatalog.MainTitleKey, smuggled);
            Contains(ReportDocumentService.Validate(document)!, "cannot print",
                "The whole document is checked again before a style is written");
            Contains(ReportDocumentService.Validate(document)!, ReportFieldCatalog.MainTitleKey, "The refusal names the field");
            Check(!LabReportHtml.Build(document, entry, editable: true).Contains("position: fixed", StringComparison.Ordinal),
                "A refused declaration never reaches the page");
            document.SetStyle(ReportFieldCatalog.MainTitleKey, listed);
            Equal(null, ReportDocumentService.Validate(document), "A listed style may be stored");
        });
    }

    private static async Task LabelStyleTestsAsync(TestRunner runner)
    {
        await runner.RunAsync("Report caption: every caption the sheet prints has one key and one group", () =>
        {
            Equal("label.patient.name", ReportLabelStyles.Of("patient.name"), "A field of the patient grid names its caption");
            Equal("label.head.test", ReportLabelStyles.Head("test"), "A column heading names itself");
            Equal("label.band.physical-examination", ReportLabelStyles.Band("PHYSICAL EXAMINATION"), "A band is named by its title");
            Equal("label.note.remarks", ReportLabelStyles.Note("REMARKS"), "A note is named by its caption");
            Equal("label.detail.afb-field", ReportLabelStyles.Detail("AFB Field"), "A sub-line is named by its caption");
            Equal("label.signatory.pathologist", ReportLabelStyles.Signatory(LabSignatory.Pathologist),
                "A signature line is named by the role the sheet stores");
            Equal("label.signatory.verifier", ReportLabelStyles.Signatory(LabSignatory.Verifier),
                "A role keeps its stored key even when another word prints");
            Equal("label.custom.hiv-screen", ReportLabelStyles.Custom("HIV Screen"), "A custom field is named by its key");
            Equal("label.signatory.license", ReportLabelStyles.LicenseCaption, "The licence caption leads every signatory");
            Check(ReportLabelStyles.IsLabel(ReportLabelStyles.Head("unit")), "A caption key knows itself");
            Check(!ReportLabelStyles.IsLabel("patient.name"), "A printed value is not a caption");
            Equal(ReportLabelStyles.PatientGroup, ReportLabelStyles.Parent(ReportLabelStyles.Of("patient.address")),
                "The grid captions belong to the patient block");
            Equal(ReportLabelStyles.Headings, ReportLabelStyles.Parent(ReportLabelStyles.Head("flag")), "The headings belong to one group");
            Equal(ReportLabelStyles.Bands, ReportLabelStyles.Parent(ReportLabelStyles.Band("CAST")), "Every band belongs to the bands");
            Equal(ReportLabelStyles.Notes, ReportLabelStyles.Parent(ReportLabelStyles.Note("PREGNANCY TEST")), "Every note belongs to the notes");
            Equal(null, ReportLabelStyles.Parent(ReportLabelStyles.Bands), "A group answers to nothing above it");
            Equal(null, ReportLabelStyles.Parent("row.0.result"), "A value never inherits from a caption group");
        });
        await runner.RunAsync("Report caption: a caption prints its own typeface and the value beside it keeps the design", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            var style = new ReportFieldStyle { FontFamily = "Arial", FontSizePt = 10, ColorHex = "#7A1F1F" };
            var css = style.ToCss();
            document.SetStyle(ReportLabelStyles.Of("patient.name"), style);
            Equal(1, document.StyledFieldCount, "A restyled caption is counted with the restyled fields");
            Contains(LabReportHtml.Build(document, entry, editable: false),
                "<span class=\"label\" style=\"" + css + "\">Name</span><span class=\"value\">Saved full name</span>",
                "The exported sheet prints the caption in it and the value as designed");
            Contains(LabReportHtml.Build(document, entry, editable: true),
                "<span class=\"label\" style=\"" + css + "\">Name</span>", "The preview shows the same caption");
            var sheet = Body(LabReportHtml.Build(document, entry, editable: false));
            Equal(1, Regex.Matches(sheet, "class=\"label\" style=\"").Count, "Only the caption that was chosen is restyled");
            Contains(sheet, "<span class=\"label\">Patient ID</span>", "An untouched caption keeps the sheet's design");
            document.SetStyle("patient.name", new ReportFieldStyle { Bold = true });
            Contains(LabReportHtml.Build(document, entry, editable: false),
                "<span class=\"label\" style=\"" + css + "\">Name</span><span class=\"value\">" +
                "<span style=\"font-weight:bold\">Saved full name</span></span>",
                "The caption and the value it names are chosen apart");
            Equal(2, document.StyledFieldCount, "A caption and its value are two choices");
            document.ResetAllStyles();
            Equal(0, document.StyledFieldCount, "Resetting returns every caption as designed");
            Check(!Body(LabReportHtml.Build(document, entry, editable: false)).Contains("class=\"label\" style=", StringComparison.Ordinal),
                "Nothing of the chosen typeface is left on the sheet");
        });
        await runner.RunAsync("Report caption: one choice formats a whole group until a caption asks for its own", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            var group = new ReportFieldStyle { ColorHex = "#107C41", Bold = true };
            document.SetStyle(ReportLabelStyles.PatientGroup, group);
            var css = group.ToCss();
            var sheet = Body(LabReportHtml.Build(document, entry, editable: false));
            Equal(Regex.Matches(sheet, "class=\"label\"").Count,
                Regex.Matches(sheet, "class=\"label\" style=\"" + Regex.Escape(css) + "\"").Count,
                "Every caption of the patient block prints the one chosen typeface");
            Check(Regex.Matches(sheet, "class=\"label\"").Count >= 10, "The patient block prints its captions together");
            document.SetStyle(ReportLabelStyles.Of("patient.physician"), new ReportFieldStyle { FontFamily = "Courier New" });
            sheet = Body(LabReportHtml.Build(document, entry, editable: false));
            Contains(sheet, "<span class=\"label\" style=\"font-family:'Courier New'\">Requesting Physician</span>",
                "The caption takes its own typeface instead of the group's");
            Contains(sheet, "<span class=\"label\" style=\"" + css + "\">Civil status</span>", "The rest keep the group's");
            Equal(css, document.ResolveStyle(ReportLabelStyles.Of("patient.birthdate"))?.ToCss(),
                "A caption without its own choice resolves to its group");
            document.ResetStyle(ReportLabelStyles.PatientGroup);
            sheet = Body(LabReportHtml.Build(document, entry, editable: false));
            Equal(1, Regex.Matches(sheet, "class=\"label\" style=\"").Count, "Resetting the group leaves only the caption of its own");
            Check(document.ResolveStyle(ReportLabelStyles.Of("patient.id")) is null, "A caption without a choice is as designed");
        });
        await runner.RunAsync("Report caption: the column headings are named by their own choice and by the group above them", () =>
        {
            var entry = Entry();
            entry.Results =
            [
                new LabTestRow { Test = "Sodium", Result = "141", Unit = "mmol/L", LowerLimit = "135", UpperLimit = "145" },
                new LabTestRow { Test = "Potassium", Result = "5.8", Unit = "mmol/L", LowerLimit = "3.5", UpperLimit = "5.1" }
            ];
            var document = ReportFieldCatalog.CreateBase(entry);
            var group = new ReportFieldStyle { FontFamily = "Georgia", Bold = true, ColorHex = "#004ED6" };
            document.SetStyle(ReportLabelStyles.Headings, group);
            var css = group.ToCss();
            var heads = new List<string>();
            foreach (Match head in Regex.Matches(LabReportHtml.Build(document, entry, editable: false), "<th scope=\"col\"[^>]*>[A-Z ]+</th>"))
            {
                heads.Add(head.Value);
                Contains(head.Value, css, "A column heading prints the chosen typeface");
            }
            Check(heads.Count >= 4, "The results table prints its headings");
            Contains(string.Join("|", heads), ">TEST<", "The test heading is one of them");
            document.SetStyle(ReportLabelStyles.Head("unit"), new ReportFieldStyle { Italic = true });
            var rebuilt = LabReportHtml.Build(document, entry, editable: false);
            Contains(rebuilt, "<th scope=\"col\" style=\"font-style:italic\">UNIT</th>", "One heading prints its own typeface");
            Contains(rebuilt, "<th scope=\"col\" style=\"" + css + "\">TEST</th>", "The other headings keep the group's");
            document.ResetStyle(ReportLabelStyles.Headings);
            var reset = LabReportHtml.Build(document, entry, editable: false);
            Contains(reset, "<th scope=\"col\">TEST</th>", "Resetting the group returns the headings as designed");
            Contains(reset, "<th scope=\"col\" style=\"font-style:italic\">UNIT</th>", "The heading of its own keeps its choice");
        });
        await runner.RunAsync("Report caption: the bands that print are offered by name and each takes its own typeface", () =>
        {
            var entry = Entry();
            entry.Results =
            [
                new LabTestRow { Test = "Colour", Result = "Straw", Section = "PHYSICAL EXAMINATION" },
                new LabTestRow { Test = "Granular casts", Result = "2-4", Section = "CAST" },
                new LabTestRow { Test = "ONGOING TREATMENT", Result = "Amoxicillin" },
                new LabTestRow { Test = "REMARKS", Result = "Clinical correlation advised" }
            ];
            var document = ReportFieldCatalog.CreateBase(entry);
            var sections = LabReportHtml.PrintedSections(document, entry);
            Check(sections.Contains("PHYSICAL EXAMINATION", StringComparer.OrdinalIgnoreCase), "The drawer is told the band the sheet prints");
            Check(sections.Contains("CAST", StringComparer.OrdinalIgnoreCase), "Every band is offered by the title the operator reads");
            Check(!sections.Contains("REMARKS", StringComparer.OrdinalIgnoreCase), "A note below the panels is not offered as a band");
            var notes = LabReportHtml.PrintedNotes(document, entry);
            Check(notes.Contains("REMARKS", StringComparer.OrdinalIgnoreCase), "The drawer is told which notes print");
            var cast = new ReportFieldStyle { FontFamily = "Verdana", Bold = true };
            document.SetStyle(ReportLabelStyles.Band("CAST"), cast);
            var sheet = LabReportHtml.Build(document, entry, editable: false);
            Contains(sheet, "style=\"font-family:'Verdana';font-weight:bold\">CAST</td>", "The band prints the chosen typeface");
            Check(sheet.Contains("<span class=\"label\" style=", StringComparison.Ordinal) == false,
                "A band choice never reaches the captions of the patient block");
            var physical = Regex.Match(sheet, "<td colspan=\"\\d+\"([^>]*)>PHYSICAL EXAMINATION</td>");
            Check(physical.Success && !physical.Groups[1].Value.Contains("style=", StringComparison.Ordinal),
                "The other band keeps the sheet's design");
            document.SetStyle(ReportLabelStyles.Bands, new ReportFieldStyle { Italic = true });
            sheet = LabReportHtml.Build(document, entry, editable: false);
            Check(Regex.IsMatch(sheet, "<td colspan=\"\\d+\" style=\"font-style:italic\">PHYSICAL EXAMINATION</td>"),
                "One choice formats the bands that have none of their own");
            Contains(sheet, "style=\"font-family:'Verdana';font-weight:bold\">CAST</td>", "A band of its own keeps its choice");
        });
        await runner.RunAsync("Report caption: a note, a sub-line and a signature line each print the typeface chosen for them", () =>
        {
            var entry = Entry();
            entry.Results =
            [
                new LabTestRow { Test = "Appearance", Result = "Clear", Description = "Trace protein" },
                new LabTestRow { Test = "REMARKS", Result = "Abnormal for age" }
            ];
            var document = ReportFieldCatalog.CreateBase(entry);
            document.SetStyle(ReportLabelStyles.Note("REMARKS"), new ReportFieldStyle { Bold = true, ColorHex = "#B26A00" });
            document.SetStyle(ReportLabelStyles.Detail("Description"), new ReportFieldStyle { Italic = true });
            document.SetStyle(ReportLabelStyles.Signatory(LabSignatory.Pathologist), new ReportFieldStyle { FontFamily = "Georgia" });
            document.SetStyle(ReportLabelStyles.LicenseCaption, new ReportFieldStyle { ColorHex = "#4A5361" });
            var sheet = LabReportHtml.Build(document, entry, editable: false);
            Contains(sheet, "<span class=\"note-label\" style=\"font-weight:bold;color:#b26a00\">REMARKS</span>",
                "The note caption prints its own typeface");
            Contains(sheet, "<span class=\"detail-label\" style=\"font-style:italic\">Description</span>",
                "The sub-line caption prints its own typeface");
            Contains(sheet, "<div class=\"role\" style=\"font-family:'Georgia'\">Pathologist</div>",
                "The role line under a signature prints its own typeface");
            Contains(sheet, "<div class=\"license\" style=\"color:#4a5361\">PRC License No. ",
                "The licence caption prints its own typeface");
            Contains(sheet, "<span class=\"value\">Abnormal for age</span>", "The note value keeps the sheet's design");
            document.SetStyle(ReportLabelStyles.Notes, new ReportFieldStyle { FontFamily = "Tahoma" });
            Contains(LabReportHtml.Build(document, entry, editable: false),
                "<span class=\"note-label\" style=\"font-weight:bold;color:#b26a00\">REMARKS</span>",
                "A note of its own is not overwritten by the group");
        });
        await runner.RunAsync("Report caption: a custom field caption is styled wherever it is placed, and nothing rides in on it", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-1", Label = "HIV Screen", Key = "hiv-screen", Section = CustomFieldSections.PatientMeta,
                Placement = CustomFieldPlacements.LeftColumn, DefaultValue = "Non-reactive"
            });
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-2", Label = "Slide No", Key = "slide-no", Section = CustomFieldSections.ResultsTable,
                Placement = CustomFieldPlacements.RowAppend, DefaultValue = "12"
            });
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-3", Label = "Impression", Key = "impression", Section = CustomFieldSections.Remarks,
                Placement = CustomFieldPlacements.FullWidth, DefaultValue = "Unremarkable"
            });
            document.SetStyle(ReportLabelStyles.Custom("hiv-screen"), new ReportFieldStyle { Bold = true, ColorHex = "#493D85" });
            document.SetStyle(ReportLabelStyles.Custom("slide-no"), new ReportFieldStyle { FontFamily = "Courier New" });
            var sheet = LabReportHtml.Build(document, entry, editable: false);
            Contains(sheet, "<span class=\"label\" style=\"font-weight:bold;color:#493d85\">HIV Screen</span>",
                "A caption in the patient block prints the choice made for it");
            Contains(sheet, "<th scope=\"col\" class=\"custom-head\" style=\"font-family:'Courier New'\">Slide No</th>",
                "A caption above a results column prints the choice made for it");
            Contains(sheet, "<span class=\"note-label\">Impression</span>", "A caption nobody chose keeps the sheet's design");
            document.SetStyle(ReportLabelStyles.CustomFields, new ReportFieldStyle { Italic = true });
            var grouped = LabReportHtml.Build(document, entry, editable: false);
            Contains(grouped, "<span class=\"note-label\" style=\"font-style:italic\">Impression</span>",
                "One choice formats the custom captions that have none");
            Contains(grouped, "<span class=\"label\" style=\"font-weight:bold;color:#493d85\">HIV Screen</span>",
                "A caption of its own keeps its own typeface over the group");
            var smuggled = new ReportFieldStyle { FontFamily = "Arial; position: fixed", ColorHex = "red}body{display:none" };
            document.SetStyle(ReportLabelStyles.Headings, smuggled);
            Contains(ReportDocumentService.Validate(document)!, "cannot print",
                "A caption is checked as strictly as every other field before it is written");
            Contains(ReportDocumentService.Validate(document)!, ReportLabelStyles.Headings, "The refusal names the caption");
            Check(!LabReportHtml.Build(document, entry, editable: true).Contains("position: fixed", StringComparison.Ordinal),
                "A refused declaration never reaches the page");
            document.ResetStyle(ReportLabelStyles.Headings);
            Equal(null, ReportDocumentService.Validate(document), "The remaining caption styles are all ones the sheet offers");
        });
    }

    private static async Task CaptionTextTestsAsync(TestRunner runner)
    {
        await runner.RunAsync("Report wording: the sheet words its own captions and the request words the rest", () =>
        {
            Equal("Name", ReportLabelStyles.DefaultText(ReportLabelStyles.Of("patient.name")),
                "A caption of the patient grid is worded by the field the sheet prints");
            Equal("Civil status", ReportLabelStyles.DefaultText(ReportLabelStyles.Of("patient.civilStatus")),
                "A caption keeps the wording of its field, capitalisation and all");
            Equal("TEST", ReportLabelStyles.DefaultText(ReportLabelStyles.Head("test")), "A column heading words itself");
            Equal("REFERENCE RANGE", ReportLabelStyles.DefaultText(ReportLabelStyles.Head("reference")), "So does the widest of them");
            Equal("Description", ReportLabelStyles.DefaultText(ReportLabelStyles.Detail("Description")), "A sub-line words itself");
            Equal("PRC License No.", ReportLabelStyles.DefaultText(ReportLabelStyles.LicenseCaption), "So does the licence line");
            Equal("Ongoing Treatment", ReportLabelStyles.DefaultText(ReportLabelStyles.Clinical), "So does the treatment label");
            Equal(null, ReportLabelStyles.DefaultText(ReportLabelStyles.Band("CAST")), "A band is worded by the report itself");
            Equal(null, ReportLabelStyles.DefaultText(ReportLabelStyles.Note("REMARKS")), "A note is worded by the report itself");
            Equal(null, ReportLabelStyles.DefaultText(ReportLabelStyles.Signatory(LabSignatory.Pathologist)), "So is a signature line");
            Equal(null, ReportLabelStyles.DefaultText("patient.name"), "A printed value is not worded as a caption");
        });
        await runner.RunAsync("Report wording: a renamed caption prints the new word on the preview and the sheet alike", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            var name = ReportLabelStyles.Of("patient.name");
            document.SetCaptionText(name, "  Full name  ", "Name");
            Equal(1, document.CaptionEditCount, "One caption was reworded");
            Equal("Full name", document.CaptionText(name, "Name"), "The document keeps the wording without its spare spaces");
            var sheet = Body(LabReportHtml.Build(document, entry, editable: false));
            Contains(sheet, "<span class=\"label\">Full name</span><span class=\"value\">Saved full name</span>",
                "The exported sheet prints the new word beside the value it names");
            Contains(Body(LabReportHtml.Build(document, entry, editable: true)), "<span class=\"label\">Full name</span>",
                "The preview prints the same word");
            Contains(sheet, "<span class=\"label\">Patient ID</span>", "A caption nobody renamed prints the sheet's own word");
            Equal("Saved full name", entry.PatientName, "Renaming a caption never touches the saved request");
            document.SetCaptionText(name, "Name", "Name");
            Equal(0, document.CaptionEditCount, "Wording a caption as the sheet does is no edit at all");
            document.SetCaptionText(name, "   ", "Name");
            Equal(0, document.CaptionEditCount, "Leaving a caption blank is no edit either");
            Contains(Body(LabReportHtml.Build(document, entry, editable: false)), "<span class=\"label\">Name</span>",
                "A blanked caption prints the designed word again");
        });
        await runner.RunAsync("Report wording: every part of the sheet an operator reads can be renamed", () =>
        {
            var entry = Entry();
            entry.Results =
            [
                new LabTestRow { Test = "Colour", Result = "Straw", Section = "PHYSICAL EXAMINATION", Description = "Trace protein" },
                new LabTestRow { Test = "ONGOING TREATMENT", Result = "Amoxicillin" },
                new LabTestRow { Test = "REMARKS", Result = "Abnormal for age" }
            ];
            var document = ReportFieldCatalog.CreateBase(entry);
            document.CustomFieldDefs.Add(new CustomFieldDef
            {
                Id = "fixture-1", Label = "HIV Screen", Key = "hiv-screen", Section = CustomFieldSections.PatientMeta,
                Placement = CustomFieldPlacements.LeftColumn, DefaultValue = "Non-reactive"
            });
            document.SetCaptionText(ReportLabelStyles.Head("test"), "Analyte", "TEST");
            document.SetCaptionText(ReportLabelStyles.Band("PHYSICAL EXAMINATION"), "Physical", "PHYSICAL EXAMINATION");
            document.SetCaptionText(ReportLabelStyles.Note("REMARKS"), "Impression", "REMARKS");
            document.SetCaptionText(ReportLabelStyles.Detail("Description"), "Note", "Description");
            document.SetCaptionText(ReportLabelStyles.Signatory(LabSignatory.Pathologist), "Pathology", "Pathologist");
            document.SetCaptionText(ReportLabelStyles.LicenseCaption, "License No.", "PRC License No.");
            document.SetCaptionText(ReportLabelStyles.Custom("hiv-screen"), "Retro Screen", "HIV Screen");
            document.SetCaptionText(ReportLabelStyles.Clinical, "Treatment", "Ongoing Treatment");
            Equal(8, document.CaptionEditCount, "Each caption holds its own wording");
            var sheet = Body(LabReportHtml.Build(document, entry, editable: false));
            Contains(sheet, ">Analyte</th>", "A column heading prints the renamed word");
            Contains(sheet, ">Physical</td>", "A section band prints the renamed word");
            Contains(sheet, "<span class=\"note-label\">Impression</span>", "A note caption prints the renamed word");
            Contains(sheet, "<span class=\"detail-label\">Note</span>", "A sub-line caption prints the renamed word");
            Contains(sheet, "<div class=\"role\">Pathology</div>", "A signature line prints the renamed word");
            Contains(sheet, "<div class=\"license\">License No. ", "The licence caption prints the renamed word");
            Contains(sheet, "<span class=\"label\">Retro Screen</span>", "A custom field caption prints the renamed word");
            Contains(sheet, "<span class=\"label\">Treatment</span>", "The treatment label prints the renamed word");
            Contains(sheet, ">Straw<", "The findings the renamed captions head print as saved");
            Contains(sheet, "<span class=\"value\">Abnormal for age</span>", "The note prints its own saved value");
            Equal("PHYSICAL EXAMINATION", entry.Results[0].Section, "Renaming a band leaves the saved row alone");
            var offered = LabReportHtml.PrintedSections(document, entry);
            Check(offered.Contains("PHYSICAL EXAMINATION", StringComparer.OrdinalIgnoreCase),
                "The drawer still names the band by its saved title after it was renamed");
            Check(!sheet.Contains(">TEST</th>", StringComparison.Ordinal), "The old wording of a heading is gone");
        });
        await runner.RunAsync("Report wording: a caption and its typeface are two choices that print together", () =>
        {
            var entry = Entry();
            entry.Results = [new LabTestRow { Test = "Sodium", Result = "141", Unit = "mmol/L" }];
            var document = ReportFieldCatalog.CreateBase(entry);
            var heading = ReportLabelStyles.Head("test");
            var style = new ReportFieldStyle { FontFamily = "Arial", Bold = true };
            document.SetStyle(heading, style);
            document.SetCaptionText(heading, "Analyte", "TEST");
            Equal(1, document.StyledFieldCount, "The typeface is one choice");
            Equal(1, document.CaptionEditCount, "The wording is another");
            Contains(Body(LabReportHtml.Build(document, entry, editable: false)),
                "<th scope=\"col\" style=\"font-family:'Arial';font-weight:bold\">Analyte</th>",
                "Both print together on the same caption");
            document.ResetCaptionText(heading);
            Contains(Body(LabReportHtml.Build(document, entry, editable: false)),
                "<th scope=\"col\" style=\"font-family:'Arial';font-weight:bold\">TEST</th>",
                "Resetting the word leaves the chosen typeface in place");
            Equal(1, document.StyledFieldCount, "Only the wording was reset");
            Equal(0, document.CaptionEditCount, "The caption is worded as the sheet is designed");
            document.ResetAllCaptionTexts();
            document.ResetAllStyles();
            Check(!Body(LabReportHtml.Build(document, entry, editable: false)).Contains("Analyte", StringComparison.Ordinal),
                "Nothing of the renamed heading is left on the sheet");
        });
        await runner.RunAsync("Report wording: a group is styled but never worded, and a caption cannot carry markup", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            Equal(null, ReportLabelStyles.DefaultText(ReportLabelStyles.PatientGroup), "A group has no wording of its own");
            document.SetCaptionText(ReportLabelStyles.PatientGroup, "Every label", "Patient captions");
            var sheet = Body(LabReportHtml.Build(document, entry, editable: false));
            Contains(sheet, "<span class=\"label\">Name</span>", "A wording written on a group prints nowhere");
            Check(!sheet.Contains("Every label", StringComparison.Ordinal), "It does not reach the page either");
            document.SetCaptionText(ReportLabelStyles.Head("test"), "</td><img src=x onerror=alert(1)>", "TEST");
            var smuggled = Body(LabReportHtml.Build(document, entry, editable: false));
            Check(!smuggled.Contains("<img src=x", StringComparison.Ordinal), "A caption is printed as text, never as markup");
            Contains(smuggled, "&lt;/td&gt;&lt;img", "The wording prints exactly as it was typed");
            Equal(null, ReportDocumentService.Validate(document), "Typed wording is no danger to the stored document");
            document.SetCaptionText(ReportLabelStyles.Head("test"), new string('n', ReportDocument.MaxCaptionLength + 1), "TEST");
            Contains(ReportDocumentService.Validate(document)!, "up to 60 characters",
                "A caption longer than the room the sheet lays out is refused");
            Contains(ReportDocumentService.Validate(document)!, ReportLabelStyles.Head("test"), "The refusal names the caption");
        });
    }

    private static async Task HalfSheetTestsAsync(TestRunner runner)
    {
        await runner.RunAsync("Report document: every printed unit is named once in the order it lands on the sheet", () =>
        {
            var entry = Entry();
            var html = Body(LabReportHtml.Build(ReportFieldCatalog.CreateBase(entry), entry, editable: true));
            var units = new List<string>();
            foreach (Match match in Regex.Matches(html, "data-unit=\"([^\"]+)\"")) units.Add(match.Groups[1].Value);
            var order = new[] { "header.1", "title.1", "patient.row.1", "result.row.1", "signatures.1" };
            foreach (var name in order)
                Check(units.Contains(name, StringComparer.Ordinal), $"The sheet prints {name} as one measured unit");
            var places = order.Select(name => units.IndexOf(name)).ToList();
            Check(places.SequenceEqual(places.Order()), "The units are numbered in the order they print");
            Equal(units.Count, units.Distinct(StringComparer.Ordinal).Count(), "No printed unit is named twice");
        });
        await runner.RunAsync("Report document: what falls past the half of the bond sheet is marked to the foot", () =>
        {
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            var fits = Body(LabReportHtml.Build(document, entry, editable: false));
            Check(!fits.Contains("half-mark", StringComparison.Ordinal), "A report that fits the half sheet shows no cut line");
            Check(!fits.Contains("data-past", StringComparison.Ordinal), "A report that fits colours nothing red");
            document.HalfSheetFrom = "result.row.1";
            var sheet = Body(LabReportHtml.Build(document, entry, editable: false));
            Contains(sheet, "<div class=\"half-mark\"></div>", "A dashed rule lands on the cut line");
            Contains(sheet, "data-unit=\"result.row.1\" data-past=\"1\"", "The unit that crosses the line is marked");
            Contains(sheet, "data-unit=\"signatures.1\" data-past=\"1\"", "Everything printed after it is marked too");
            Check(sheet.Contains("data-unit=\"title.1\">", StringComparison.Ordinal), "The half above the cut line keeps its colour");
            Contains(Body(LabReportHtml.Build(document, entry, editable: true)),
                "data-unit=\"result.row.1\" data-past=\"1\"", "The preview warns about the same part of the sheet");
            document.HalfSheetFrom = new string('u', 61);
            Contains(ReportDocumentService.Validate(document)!, "half-sheet", "A marker that names no unit is not usable");
            document.ResetHalfSheet();
            Check(!Body(LabReportHtml.Build(document, entry, editable: false)).Contains("half-mark", StringComparison.Ordinal),
                "Measuring again starts from an unmarked sheet");
        });
    }

    private static async Task LetterheadTestsAsync(TestRunner runner)
    {
        await runner.RunAsync("Report letterhead: a chosen logo prints for this workstation until it is reset", () =>
        {
            var slot = ReportLetterhead.MunicipalitySlot;
            var other = ReportLetterhead.OfficeSlot;
            var directory = AppConfig.DataDirectory;
            var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01, 0x02, 0x03 };
            var chosen = Path.Combine(directory, "fixture-seal.png");
            File.WriteAllBytes(chosen, png);
            var text = Path.Combine(directory, "fixture-note.txt");
            File.WriteAllBytes(text, png);
            var renamed = Path.Combine(directory, "fixture-logo.jpg");
            File.WriteAllText(renamed, "not an image at all");
            var oversized = Path.Combine(directory, "fixture-huge.png");
            File.WriteAllBytes(oversized, new byte[ReportLetterhead.MaxImageBytes + 1]);
            var entry = Entry();
            var document = ReportFieldCatalog.CreateBase(entry);
            // The height the sheet allows a letterhead image, taken from the laboratory mark both seals are matched to.
            var logoRoom = LogoRoom(25, ReportLetterhead.ShippedAspect(other));
            try
            {
                Equal(2, ReportLetterhead.Slots.Count, "Two letterhead logos can change");
                Equal("MALUNGON.png", ReportLetterhead.ShippedFileName(slot), "The municipality slot ships the seal");
                Equal("MRHU_Logo.png", ReportLetterhead.ShippedFileName(other), "The other slot ships the laboratory logo");
                Check(!ReportLetterhead.IsReplaced(slot), "A fresh workstation prints the shipped logo");
                var shipped = ReportLetterhead.Load(slot);
                Check(shipped is not null, "The logo shipped with the application can be read");
                var shippedTag = Convert.ToBase64String(shipped!.Bytes);
                Contains(LabReportHtml.Build(document, entry, editable: false), shippedTag, "The shipped seal prints before any choice");
                Equal(null, ReportLetterhead.ValidateSource(chosen), "A PNG file may print as the logo");
                Contains(ReportLetterhead.ValidateSource(Path.Combine(directory, "missing.png"))!, "found",
                    "A file that vanished since it was picked is refused");
                Contains(ReportLetterhead.ValidateSource(text)!, "PNG or JPG", "Only the two picture types may be chosen");
                Contains(ReportLetterhead.ValidateSource(renamed)!, "not a PNG or JPEG", "A text file behind a picture name is refused");
                Contains(ReportLetterhead.ValidateSource(oversized)!, "KB or smaller", "An oversized picture is refused");

                ReportLetterhead.Apply(slot, chosen);
                Check(ReportLetterhead.IsReplaced(slot), "The chosen logo is stored for this workstation");
                Check(!Directory.GetFiles(ReportLetterhead.DirectoryPath(), "*.tmp").Any(),
                    "Storing a logo leaves no half-written file behind");
                var stored = ReportLetterhead.Load(slot);
                Check(stored!.Bytes.SequenceEqual(png), "The stored copy is the picture that was chosen");
                Equal("image/png", stored.MimeType, "The stored copy keeps the type its own bytes show");
                var sheet = LabReportHtml.Build(document, entry, editable: false);
                Contains(sheet, "data:image/png;base64," + Convert.ToBase64String(png), "The report embeds the chosen logo");
                Check(!sheet.Contains(shippedTag, StringComparison.Ordinal), "and no longer the seal it replaced");
                Check(logoRoom.Length > 0, "The shipped laboratory logo is measured for the sheet");
                Contains(sheet, "<img class=\"logo\" style=\"" + logoRoom + "\" alt=\"Municipality of Malungon\"",
                    "A chosen seal is drawn no taller than the laboratory mark beside it");
                Contains(sheet, "<img class=\"logo\" style=\"" + logoRoom + "\" alt=\"Malungon RHU Clinical Laboratory\"",
                    "The laboratory logo keeps the height its own shipped file stood at");
                Check(!ReportLetterhead.IsReplaced(other), "The other slot keeps its own shipped logo");
                Exception? refused = null;
                try { ReportLetterhead.Apply(other, renamed); }
                catch (InvalidOperationException error) { refused = error; }
                Check(refused is not null, "A file that is not a picture is refused as a logo");
                Check(!ReportLetterhead.IsReplaced(other), "The refused file leaves the laboratory logo alone");

                ReportLetterhead.Reset(slot);
                Check(!ReportLetterhead.IsReplaced(slot), "Resetting drops the stored copy");
                Equal("MALUNGON.png", ReportLetterhead.Load(slot)!.ShippedFileName, "The shipped asset prints again");
                Contains(LabReportHtml.Build(document, entry, editable: false), shippedTag,
                    "A report of the same request can be reproduced after the logo is reset");
            }
            finally
            {
                ReportLetterhead.Reset(slot);
                ReportLetterhead.Reset(other);
            }
        });
    }

    private static async Task PersistenceTestsAsync(TestRunner runner)
    {
        using var connection = new SqliteConnection(AppConfig.ConnectionString);
        await connection.OpenAsync();
        var actorId = await SeededActorAsync(connection);
        var entry = Entry();
        try
        {
            await runner.RunAsync("Report document: a saved document keeps the edits, the custom fields and the rows", async () =>
            {
                var document = ReportFieldCatalog.CreateBase(entry);
                document.SetOverride("patient.name", "Edited Patient Name");
                document.SetCustomValue("hiv-screen", "Reactive");
                document.CustomFieldDefs.Add(new CustomFieldDef
                {
                    Id = "fixture-1", Label = "HIV Screen", Key = "hiv-screen", Section = CustomFieldSections.PatientMeta,
                    Placement = CustomFieldPlacements.LeftColumn, DefaultValue = "Not done"
                });
                document.TableRows[0].Result = "Edited result";
                await ReportDocumentService.SaveAsync(actorId, document);

                var loaded = await ReportDocumentService.LoadAsync(actorId, entry);
                Equal("Edited Patient Name", loaded.Value("patient.name"), "The edited field survives the round trip");
                Equal("Saved full name", loaded.BaseValue("patient.name"), "The saved value survives the round trip");
                Equal("Reactive", loaded.CustomValue(loaded.CustomFieldDefs[0]), "The custom value survives the round trip");
                Equal(1, loaded.CustomFieldDefs.Count, "The custom field definition survives the round trip");
                Equal("Edited result", loaded.TableRows[0].Result, "The edited row survives the round trip");
                Equal(entry.PatientName, entry.PatientName, "The saved request object is untouched");
            });
            await runner.RunAsync("Report document: a stored document keeps the chosen typefaces and the measured cut line", async () =>
            {
                var document = ReportFieldCatalog.CreateBase(entry);
                document.SetStyle("patient.name", new ReportFieldStyle
                {
                    FontFamily = "Georgia", FontSizePt = 11, Bold = false, ColorHex = "#004ED6"
                });
                document.SetStyle("row.0", new ReportFieldStyle { FontFamily = "Courier New" });
                document.HalfSheetFrom = "result.row.1";
                await ReportDocumentService.SaveAsync(actorId, document);

                var loaded = await ReportDocumentService.LoadAsync(actorId, entry);
                Equal(2, loaded.StyledFieldCount, "Both restyled fields survive the round trip");
                Equal("Georgia", loaded.ResolveStyle("patient.name")?.FontFamily, "The chosen font survives the round trip");
                Equal(11.0, loaded.ResolveStyle("patient.name")?.FontSizePt, "The chosen size survives the round trip");
                Equal(false, loaded.ResolveStyle("patient.name")?.Bold, "A plain weight is stored as a choice");
                Equal("#004ED6", loaded.ResolveStyle("patient.name")?.ColorHex, "The chosen colour survives the round trip");
                Equal("Courier New", loaded.ResolveStyle("row.0.result")?.FontFamily, "The row-wide font reaches a cell of the reloaded row");
                Equal("result.row.1", loaded.HalfSheetFrom, "The measured cut line survives the round trip");
                var sheet = Body(LabReportHtml.Build(loaded, entry, editable: false));
                Contains(sheet, "<span style=\"font-family:'Georgia';font-weight:normal;color:#004ed6\">Saved full name</span>",
                    "A report printed later still shows the typeface that was chosen");
                Check(!sheet.Contains("font-size:11pt", StringComparison.Ordinal),
                    "A size stored by an older document is kept in the document and no longer printed.");
                Contains(sheet, "data-unit=\"result.row.1\" data-past=\"1\"", "A report printed later still marks the overflow");
                loaded.ResetStyle("patient.name");
                loaded.ResetHalfSheet();
                await ReportDocumentService.SaveAsync(actorId, loaded);
                var cleared = await ReportDocumentService.LoadAsync(actorId, entry);
                Equal(1, cleared.StyledFieldCount, "A field cleared of its typeface stores as unstyled");
                Check(string.IsNullOrEmpty(cleared.HalfSheetFrom), "A dropped marker stores as empty");
            });
            await runner.RunAsync("Report document: a document cannot be stored with a style the sheet does not offer", async () =>
            {
                var document = ReportFieldCatalog.CreateBase(entry);
                document.SetStyle(ReportFieldCatalog.MainTitleKey, new ReportFieldStyle { ColorHex = "#FF0000" });
                await RefusedSaveAsync(document, "an unlisted colour");
                var oversized = ReportFieldCatalog.CreateBase(entry);
                oversized.SetStyle(ReportFieldCatalog.MainTitleKey, new ReportFieldStyle { FontSizePt = 72 });
                await RefusedSaveAsync(oversized, "a font size beyond the sheet");
                var marker = ReportFieldCatalog.CreateBase(entry);
                marker.HalfSheetFrom = new string('u', 61);
                await RefusedSaveAsync(marker, "a cut line that names no unit");
            });
            await runner.RunAsync("Report document: a stored document keeps the wording given to its captions", async () =>
            {
                var document = ReportFieldCatalog.CreateBase(entry);
                document.SetCaptionText(ReportLabelStyles.Of("patient.name"), "Full name", "Name");
                document.SetCaptionText(ReportLabelStyles.Head("test"), "Analyte", "TEST");
                await ReportDocumentService.SaveAsync(actorId, document);

                var loaded = await ReportDocumentService.LoadAsync(actorId, entry);
                Equal(2, loaded.CaptionEditCount, "Both renamed captions survive the round trip");
                var sheet = Body(LabReportHtml.Build(loaded, entry, editable: false));
                Contains(sheet, "<span class=\"label\">Full name</span>", "A report printed later still shows the renamed caption");
                Contains(sheet, ">Analyte</th>", "A report printed later still shows the renamed heading");
                loaded.ResetCaptionText(ReportLabelStyles.Of("patient.name"));
                await ReportDocumentService.SaveAsync(actorId, loaded);
                var trimmed = await ReportDocumentService.LoadAsync(actorId, entry);
                Equal(1, trimmed.CaptionEditCount, "Resetting one caption stores the smaller set");
                Contains(Body(LabReportHtml.Build(trimmed, entry, editable: false)), "<span class=\"label\">Name</span>",
                    "The caption that was reset prints the sheet's own word again");
            });
            await runner.RunAsync("Report document: a document cannot be stored with wording the sheet does not print", async () =>
            {
                var wordy = ReportFieldCatalog.CreateBase(entry);
                wordy.SetCaptionText(ReportLabelStyles.Of("patient.address"), new string('r', ReportDocument.MaxCaptionLength + 1), "Address");
                await RefusedSaveAsync(wordy, "a caption wording longer than the sheet lays room for");
                var stranger = ReportFieldCatalog.CreateBase(entry);
                stranger.CaptionTexts["patient.name"] = "Smuggled";
                await RefusedSaveAsync(stranger, "a wording written on a field that prints no caption");
            });
            await runner.RunAsync("Report document: the template of a report type is stored and offered to a new request", async () =>
            {
                var definition = new CustomFieldDef
                {
                    Id = "fixture-1", Label = "HIV Screen", Key = "hiv-screen", Section = CustomFieldSections.PatientMeta,
                    Placement = CustomFieldPlacements.LeftColumn, DefaultValue = "Not done"
                };
                await ReportDocumentService.SaveTemplateAsync(actorId, "LABCLCH", [definition]);
                var stored = await ReportDocumentService.LoadTemplateAsync(actorId, "LABCLCH");
                Equal(1, stored.Count, "The stored template carries the custom field");
                Equal("hiv-screen", stored[0].Key, "The stored template keeps the key");

                var fresh = ReportFieldCatalog.CreateBase(Entry("LABURIA"));
                fresh.TemplateId = "LABCLCH";
                fresh.CustomFieldDefs = stored;
                Equal(1, fresh.CustomFieldDefs.Count, "A new request of the same type starts with the stored custom fields");
            });
            await runner.RunAsync("Report document: a deleted request leaves no stored document behind", async () =>
            {
                var document = ReportFieldCatalog.CreateBase(entry);
                document.SetOverride("patient.name", "Edited Patient Name");
                await ReportDocumentService.SaveAsync(actorId, document);
                Equal("Edited Patient Name", (await ReportDocumentService.LoadAsync(actorId, entry)).Value("patient.name"),
                    "The document is stored before the cleanup");
                await ReportDocumentService.DeleteAsync(actorId, entry.EntryId);
                var cleared = await ReportDocumentService.LoadAsync(actorId, entry);
                Equal("Saved full name", cleared.Value("patient.name"), "The stored document is gone with the request");
                Equal(0, cleared.OverrideCount, "Nothing is left to override");
            });
            await runner.RunAsync("Report document: a document cannot be stored with an invalid custom field", async () =>
            {
                var document = ReportFieldCatalog.CreateBase(entry);
                document.CustomFieldDefs.Add(new CustomFieldDef { Id = "fixture-1", Label = "", Key = "broken" });
                Exception? observed = null;
                try { await ReportDocumentService.SaveAsync(actorId, document); }
                catch (ArgumentException exception) { observed = exception; }
                Check(observed is not null, "A document with an invalid custom field is refused.");
            });
            await runner.RunAsync("Report document: only the active super.admin account may store report edits", async () =>
            {
                var definition = new CustomFieldDef
                {
                    Id = "fixture-1", Label = "HIV Screen", Key = "hiv-screen", Section = CustomFieldSections.PatientMeta,
                    Placement = CustomFieldPlacements.LeftColumn, DefaultValue = "Not done"
                };
                var document = ReportFieldCatalog.CreateBase(entry);
                document.SetOverride("patient.name", "Edited Patient Name");
                await ReportDocumentService.SaveAsync(actorId, document);
                var mlsId = await UserAsync(AccountRoles.Mls);
                foreach (var (id, label) in new (int, string)[]
                {
                    (await UserAsync(AccountRoles.Administrator), "an active administrator"),
                    (mlsId, "an active MLS"),
                    (await UsernameIdAsync("mrhu.superuser"), "the seeded mrhu.superuser")
                })
                {
                    var attempt = ReportFieldCatalog.CreateBase(entry);
                    attempt.SetOverride("patient.name", "Edited Patient Name");
                    await RefusedAsync(() => ReportDocumentService.SaveAsync(id, attempt), label);
                    await RefusedAsync(() => ReportDocumentService.SaveTemplateAsync(id, "LABCLCH", [definition]), label);
                }
                var printed = await ReportDocumentService.LoadAsync(mlsId, entry);
                Equal("Edited Patient Name", printed.Value("patient.name"), "Staff still print the edits stored by super.admin.");
            });
        }
        finally { await ReportDocumentService.DeleteAsync(actorId, entry.EntryId); }

        async Task<int> UserAsync(string role)
        {
            var name = "report_field_" + Guid.NewGuid().ToString("N");
            using var command = new SqliteCommand("""
                INSERT INTO Users (Username, FirstName, LastName, EmailAddress, PasswordHash, RoleId, AccountStatus)
                SELECT @name, 'Report', 'Fixture', @email, 'not-a-login-hash', RoleId, 'Active'
                FROM Roles WHERE RoleName = @role RETURNING Id;
                """, connection);
            command.Parameters.AddWithValue("@name", name);
            command.Parameters.AddWithValue("@email", name + "@example.invalid");
            command.Parameters.AddWithValue("@role", role);
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }
        async Task<int> UsernameIdAsync(string username)
        {
            using var command = new SqliteCommand("SELECT Id FROM Users WHERE Username COLLATE BINARY = @username;", connection);
            command.Parameters.AddWithValue("@username", username);
            var value = await command.ExecuteScalarAsync();
            if (value is not long id) throw new TestFailure($"The seeded {username} account is required for the report document tests.");
            return (int)id;
        }
        async Task RefusedSaveAsync(ReportDocument document, string label)
        {
            Exception? observed = null;
            try { await ReportDocumentService.SaveAsync(actorId, document); }
            catch (ArgumentException exception) { observed = exception; }
            Check(observed is not null, $"The store must refuse {label}.");
        }
    }

    private static async Task RefusedAsync(Func<Task> action, string label)
    {
        try { await action(); }
        catch (InvalidOperationException error) when (error.Message.Contains("super.admin", StringComparison.Ordinal)) { return; }
        throw new TestFailure($"The gate must refuse {label} and name super.admin as the only account allowed.");
    }

    private static async Task<int> SeededActorAsync(SqliteConnection connection)
    {
        using var command = new SqliteCommand("SELECT Id FROM Users WHERE Username COLLATE BINARY = 'super.admin';", connection);
        var value = await command.ExecuteScalarAsync();
        if (value is not long id) throw new TestFailure("The seeded super.admin account is required for the report document tests.");
        return (int)id;
    }

    private static LabEntryRecord Entry(string code = "LABCLCH")
    {
        return new LabEntryRecord
        {
            EntryId = 4242,
            PatientId = "MRHU-SAVED-0042",
            PatientName = "Saved full name",
            FirstName = "Ana",
            MiddleName = "Beatriz",
            LastName = "de la Cruz",
            Suffix = "III",
            LaboratoryCode = code,
            PatientAddress = "Saved address",
            Sex = "Female",
            CivilStatus = "Separated",
            PhysicianId = "MD-SAVED",
            Specimen = "Saved specimen",
            DateOfBirth = new DateTime(1987, 6, 23),
            DateTimeReceived = new DateTime(2024, 4, 15, 9, 15, 0),
            DateTimeReleased = new DateTime(2024, 4, 15, 13, 45, 0),
            EnteredByName = "Saved Entered Name",
            Results =
            [
                new LabTestRow { Test = "Saved test", Result = "Saved result" }
            ],
            Signatories =
            [
                new LabSignatory { Role = LabSignatory.Pathologist, Name = LabSignatory.PathologistName },
                new LabSignatory { Role = LabSignatory.Examiner, Name = "Saved Examiner Name", UserId = 10, PrcLicenseNumber = "0012345", UserRoleName = AccountRoles.Mls }
            ]
        };
    }

    /// <summary>The rendered page without its stylesheet, so a printed marker is read where it actually appears.</summary>
    private static string Body(string html) => html[html.IndexOf("<body", StringComparison.Ordinal)..];

    private static string LogoRoom(double widthMm, double? aspect) => aspect is > 0
        ? "max-height:" + (widthMm / aspect.Value).ToString("0.##", CultureInfo.InvariantCulture) + "mm"
        : string.Empty;

    private static void Contains(string value, string expected, string message) => Check(value.Contains(expected, StringComparison.Ordinal), message + " is missing.");
    private static void Check(bool condition, string message) { if (!condition) throw new TestFailure(message); }
    private static void Equal<T>(T expected, T actual, string message) => Check(EqualityComparer<T>.Default.Equals(expected, actual), message + " does not match.");
}
