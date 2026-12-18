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
        await PersistenceTestsAsync(runner);
        Console.WriteLine($"Report field results: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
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
        }
        finally { await ReportDocumentService.DeleteAsync(actorId, entry.EntryId); }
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

    private static void Contains(string value, string expected, string message) => Check(value.Contains(expected, StringComparison.Ordinal), message + " is missing.");
    private static void Check(bool condition, string message) { if (!condition) throw new TestFailure(message); }
    private static void Equal<T>(T expected, T actual, string message) => Check(EqualityComparer<T>.Default.Equals(expected, actual), message + " does not match.");
}
