using System.Collections;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

public static class ReportWorkflowTests
{
    private const string EntryType = "MRHUMedLIS.App.Models.LabEntryRecord";
    private const string AdminType = "MRHUMedLIS.App.Services.LabAdminService";
    private const string HtmlType = "MRHUMedLIS.App.Services.LabReportHtml";
    private static readonly string[] TextFields =
        ["PatientId", "PatientName", "FirstName", "MiddleName", "LastName", "Suffix", "LaboratoryCode",
         "PatientAddress", "Sex", "CivilStatus", "PhysicianId", "Specimen"];
    private static readonly string[] ResultFields =
        ["Section", "Test", "Result", "Unit", "ReferenceRange", "LowerLimit", "UpperLimit", "Description", "AfbField"];
    private static readonly (string Code, string Name)[] Categories =
    [
        ("LABCLCH", "CLINICAL CHEMISTRY"), ("LABIMSER", "IMMUNOSEROLOGY"),
        ("LABMAHP", "MATERNAL HEALTH PROGRAM"), ("LABCODP", "COMMUNICABLE DISEASE PROGRAM"),
        ("LABHEMA", "HEMATOLOGY"), ("LABASSS", "ACID-FAST STAINING FOR SKIN SLIT SMEAR"),
        ("LABSTOE", "FECALYSIS"), ("LABURIA", "URINALYSIS"),
        ("LABGRAM", "GRAM STAIN"), ("LABHGB", "HEMOGLOBIN")
    ];

    public static async Task<int> RunAsync()
    {
        var runner = new TestRunner();
        await runner.RunAsync("Report API: saved entry retains separately editable metadata and typed results", () =>
        {
            var type = RequiredType(EntryType);
            foreach (var name in TextFields) Property(type, name, typeof(string));
            foreach (var name in new[] { "EntryId", "CreatedByUserId" }) Property(type, name, typeof(int));
            foreach (var name in new[] { "DateOfBirth", "DateTimeReceived" }) Property(type, name, typeof(DateTime));
            Property(type, "DateTimeReleased", typeof(DateTime?));
            Property(type, "EnteredByName", typeof(string));
            Property(type, "EnteredByRoleName", typeof(string));
            Property(type, "PregnancyStatus", typeof(string));
            Property(type, "Results", typeof(List<LabTestRow>));
            var releasedText = type.GetProperty("ReleasedText");
            Check(releasedText?.PropertyType == typeof(string) && releasedText.SetMethod is null, "ReleasedText must be a computed read-only display value.");
            var entry = Entry();
            Set(entry, "DateTimeReleased", null);
            Equal("Not Yet Released", Value<string>(entry, "ReleasedText"), "Unreleased display");
            Set(entry, "DateTimeReleased", new DateTime(2024, 4, 15, 13, 45, 0));
            Equal("2024-04-15 13:45", Value<string>(entry, "ReleasedText"), "Released display");
            var category = type.GetProperty("LaboratoryName");
            Check(category?.PropertyType == typeof(string) && category.GetMethod?.IsPublic == true && category.SetMethod is null,
                "LaboratoryName must be a computed read-only category name.");
        });
        await runner.RunAsync("Report API: administrator methods expose frozen asynchronous contracts", () =>
        {
            var entry = RequiredType(EntryType);
            var list = typeof(List<>).MakeGenericType(entry);
            var listing = Method(AdminType, "GetEntriesAsync", [typeof(int), typeof(string)], typeof(Task<>).MakeGenericType(list));
            Check(Equals("", listing.GetParameters()[1].DefaultValue), "Search must default to empty.");
            Method(AdminType, "GetEntryAsync", [typeof(int), typeof(int)], typeof(Task<>).MakeGenericType(entry));
            Method(AdminType, "UpdateReleasedAsync", [typeof(int), typeof(int), typeof(DateTime?), typeof(DateTime), typeof(string)], typeof(Task));
            Method(AdminType, "UpdateSignatoriesAsync", [typeof(int), typeof(int), typeof(IReadOnlyList<LabSignatory>), typeof(string)], typeof(Task<string>));
            Check(RequiredType(AdminType).GetMethod("UpdateReceivedAsync") is null, "Received date/time is fixed at submission and must no longer be editable.");
            Method(AdminType, "RecordPdfAsync", [typeof(int), typeof(int)], typeof(Task));
            Method(HtmlType, "Build", [entry], typeof(string));
            Method(AdminType, "GetEntriesAsync", [typeof(int), typeof(string), typeof(LaboratoryEntryFilter)], typeof(Task<List<LabEntryRecord>>));
            Method(AdminType, "GetStatusAsync", [typeof(int), typeof(LaboratoryEntryGrouping)], typeof(Task<List<LaboratoryStatusSlice>>));
            const string auditType = "MRHUMedLIS.App.Services.AuditService";
            var auditListing = Method(auditType, "GetEntriesAsync", [typeof(int), typeof(string)], typeof(Task<List<ActivityLogEntry>>));
            Check(Equals("", auditListing.GetParameters()[1].DefaultValue), "Audit search must still default to empty.");
            Method(auditType, "GetEntriesAsync", [typeof(int), typeof(string), typeof(ActivityUserFilter)], typeof(Task<List<ActivityLogEntry>>));
            Method(auditType, "GetActivitySummaryAsync", [typeof(int)], typeof(Task<List<LaboratoryStatusSlice>>));
        });
        foreach (var (code, name) in Categories)
            await runner.RunAsync($"Report HTML: {code} uses the saved category and every saved result", () =>
            {
                var entry = Entry(code);
                var rows = LaboratoryCategory.All.Single(c => c.Code == code).CreateRows().ToList();
                for (var i = 0; i < rows.Count; i++)
                {
                    rows[i].Test = $"Saved {code} row {i:D3}";
                    rows[i].Result = $"Edited result {i:D3}";
                }
                Set(entry, "Results", rows);
                Equal(name, Value<string>(entry, "LaboratoryName"), "Category mapping");
                var html = Html(entry);
                Contains(html, "MALUNGON RHU CLINICAL LABORATORY", "Facility heading");
                Contains(html, "DOH Accredited (License No. 12-0016-22-PCF-1)", "Workbook facility letterhead");
                Contains(html, "Laboratory Test Report", "Form heading");
                Check(!html.Contains("Laboratory Result Form", StringComparison.Ordinal), "Previous form heading is removed.");
                Contains(html, $"<h3>{name}</h3>", "Saved category heading, including urinalysis");
                foreach (var text in new[] { "Pathologist", LabSignatory.PathologistName, "aria-label=\"Examiner\"", "aria-label=\"Validator\"", "PRC License No. 0057095" })
                    Contains(html, text, "Signatory line");
                Check(!html.Contains("Medical Technologist", StringComparison.Ordinal), "Unassigned staff lines do not invent a profession.");
                // Section bands group the slip by saved section, so the printed sequence need not match the raw
                // saved sequence; what must hold is that the printed rows are exactly the saved rows.
                var labels = System.Text.RegularExpressions.Regex.Matches(html, "data-test=\"([^\"]*)\"")
                    .Select(match => match.Groups[1].Value).ToArray();
                Equal(rows.Count, labels.Length, "Every saved row prints exactly once.");
                Check(rows.Select(row => row.Test).OrderBy(test => test, StringComparer.Ordinal)
                        .SequenceEqual(labels.OrderBy(test => test, StringComparer.Ordinal), StringComparer.Ordinal),
                    "All saved rows must appear, not a fresh template.");
                foreach (var row in rows) Contains(html, row.Result, "Saved result value");
            });
        await runner.RunAsync("Report HTML: all patient and result text is HTML encoded", () =>
        {
            const string unsafeText = "<script>alert(\"x\")</script><img src='https://invalid.test' onerror='x'>&";
            var entry = Entry();
            foreach (var field in TextFields) Set(entry, field, field + unsafeText);
            Set(entry, "EnteredByName", "EnteredByName" + unsafeText);
            var row = new LabTestRow();
            foreach (var field in ResultFields) Set(row, field, field + unsafeText);
            Set(entry, "Results", new List<LabTestRow> { row });
            var html = Html(entry);
            Check(!html.Contains("<script", StringComparison.OrdinalIgnoreCase) && !html.Contains("<img src='https", StringComparison.OrdinalIgnoreCase),
                "Patient data must never become markup or a network request.");
            string[] printed = ["PatientId", "PatientName", "PatientAddress", "Sex", "CivilStatus", "PhysicianId", "Specimen"];
            foreach (var field in printed.Concat(ResultFields.Except(["LowerLimit", "UpperLimit"])))
                Contains(html, WebUtility.HtmlEncode(field + unsafeText), "Encoded " + field);
        });
        await runner.RunAsync("Report HTML: saved demographics and minute-precision receipt/release timestamps survive culture changes", () =>
        {
            var oldCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                var html = Html(Entry());
                foreach (var text in new[] { "MRHU-SAVED-0042", "Saved full name", ">Name<", ">Age/Sex<", ">Birthdate<",
                             "Saved address", "Female", "Separated", "Requesting Physician", "MD-SAVED", "Saved specimen", "1987-06-23",
                             "2024-04-15 09:15<", "2024-04-15 13:45<" })
                    Contains(html, text, "Stored demographic " + text);
                foreach (var text in new[] { "Laboratory code", "Laboratory Request Number", "Physician ID", "Entered by", "Saved Entered Name",
                             ">Ana<", ">Beatriz<", ">de la Cruz<", ">III<", "Last name", "First name", "Middle name", ">Suffix<" })
                    Check(!html.Contains(text, StringComparison.Ordinal), "The report no longer shows " + text);
                Check(!html.Contains("09:15:00", StringComparison.Ordinal) && !html.Contains("13:45:00", StringComparison.Ordinal),
                    "Report timestamps show hours and minutes without seconds or fractions.");
                Check(!html.Contains("Creator user ID", StringComparison.Ordinal), "The report shows the entering staff name, not a USER ID.");
            }
            finally { CultureInfo.CurrentCulture = oldCulture; }
        });
        await runner.RunAsync("Report HTML: patients under one year print an age in months", () =>
        {
            foreach (var (birth, age) in new (DateTime, string)[]
                     {
                         (new DateTime(2024, 4, 15), "0 months"), (new DateTime(2024, 3, 15), "1 month"),
                         (new DateTime(2023, 4, 16), "11 months"), (new DateTime(2023, 4, 15), "1")
                     })
            {
                var entry = Entry();
                Set(entry, "DateOfBirth", birth);
                Contains(Html(entry), age + " / Female", $"Age from {birth:yyyy-MM-dd} to the 2024-04-15 collection");
            }
        });
        await runner.RunAsync("Report HTML: MLS footer uses name-credentials, license, profession and Validator display role", () =>
        {
            var entry = (LabEntryRecord)Entry();
            entry.Signatories =
            [
                new() { Role = LabSignatory.Pathologist, Name = "Other pathologist", Signature = [0xFF, 0xD8, 0xFF, 0x01] },
                new() { Role = LabSignatory.Examiner, Name = "Test Middle Examiner", UserId = 10, PrcLicenseNumber = "0012345", UserRoleName = AccountRoles.Mls },
                new() { Role = LabSignatory.Verifier, Name = "Test Middle Validator", UserId = 11, PrcLicenseNumber = "0076543", UserRoleName = AccountRoles.Mls }
            ];
            var html = LabReportHtml.Build(entry, includeVerifier: true);
            Contains(html, $"{LabSignatory.PathologistName}</div><div class=\"license\">PRC License No. 0057095</div><div class=\"role\">Pathologist</div>", "Fixed pathologist name, license and profession in order");
            Contains(LabReportHtml.Build(new LabEntryRecord()), "PRC License No. 0057095", "Pathologist license does not require a saved signatory");
            Check(!html.Contains("Other pathologist", StringComparison.Ordinal), "Other pathologist names cannot appear.");
            Check(!html.Contains("image/jpeg;base64", StringComparison.Ordinal), "A different pathologist's signature cannot appear below the fixed name.");
            foreach (var signatory in entry.Signatories.Skip(1))
                Contains(html, $"{signatory.Name}, RMT</div><div class=\"license\">PRC License No. {signatory.PrcLicenseNumber}</div><div class=\"role\">{(signatory.Role == LabSignatory.Verifier ? "Validator" : "Examiner")}</div>", "Staff name, license and signing role order");
            Contains(html, "aria-label=\"Validator\"", "Display role is Validator");
            Check(!html.Contains("Verifier", StringComparison.OrdinalIgnoreCase), "Persisted Verifier role is not a report label.");
            Check(html.IndexOf("aria-label=\"Pathologist\"", StringComparison.Ordinal) < html.IndexOf("aria-label=\"Examiner\"", StringComparison.Ordinal)
                && html.IndexOf("aria-label=\"Examiner\"", StringComparison.Ordinal) < html.IndexOf("aria-label=\"Validator\"", StringComparison.Ordinal),
                "Pathologist, examiner and validator remain left, center and right.");
            html = LabReportHtml.Build(entry, includeVerifier: false);
            Check(!html.Contains("Test Middle Validator", StringComparison.Ordinal) && !html.Contains("0076543", StringComparison.Ordinal)
                && !html.Contains("aria-label=\"Validator\"", StringComparison.Ordinal), "The excluded validator and their license are removed.");
            Equal(2, html.Split("class=\"signatory\"").Length - 1, "No-validator report retains exactly two signature columns");
            Check(html.IndexOf(LabSignatory.PathologistName, StringComparison.Ordinal) < html.IndexOf("Test Middle Examiner", StringComparison.Ordinal), "Pathologist stays left of the examiner.");
            entry.Signatories[1].PrcLicenseNumber = "<script>&";
            Contains(LabReportHtml.Build(entry), "PRC License No. &lt;script&gt;&amp;", "License HTML encoding");
            entry.Signatories[1].UserId = null;
            Check(!LabReportHtml.Build(entry).Contains("&lt;script&gt;&amp;", StringComparison.Ordinal), "Unlinked licenses are not printed.");
        });
        await runner.RunAsync("Report model: Validator is display-only and account choices retain raw names", () =>
        {
            Equal("Verifier", LabSignatory.Verifier, "Persisted role constant");
            Check(LabSignatory.Roles.SequenceEqual(new[] { "Pathologist", "Examiner", "Verifier" }), "Persisted role set is unchanged.");
            Equal("Validator", LabSignatory.DisplayRoleName(LabSignatory.Verifier), "Explicit display mapping");
            Equal("Examiner", LabSignatory.DisplayRoleName(LabSignatory.Examiner), "Other labels are unchanged");
            var signatory = new LabSignatory { Role = LabSignatory.Verifier };
            Equal("", signatory.UserRoleName, "Unknown historical role defaults empty");
            Contains(signatory.Validate()!, "validator", "Missing-name validation uses display role");
            signatory.Name = new string('A', LabSignatory.MaxNameLength + 1);
            Contains(signatory.Validate()!, "validator", "Long-name validation uses display role");
            signatory.Name = "Full Raw Name";
            signatory.Signature = new byte[LabSignatory.MaxSignatureBytes + 1];
            Contains(signatory.Validate()!, "validator", "Signature-size validation uses display role");
            signatory.Signature = [1, 2, 3];
            Contains(signatory.Validate()!, "validator", "Signature-type validation uses display role");
            var choice = new LabSignatoryUser(7, "Full Raw Name", "0001234");
            var (id, name, license) = choice;
            Equal(7, id, "Three-position choice constructor and deconstruction remain valid");
            Equal("Full Raw Name", name, "Choice name stays raw");
            Equal("0001234", license, "Choice license stays raw");
            Equal("", choice.UserRoleName, "Legacy choice role defaults empty");
            Equal("Full Raw Name", (choice with { UserRoleName = AccountRoles.Mls }).Name, "Adding role attribution never decorates dropdown names");
        });
        await runner.RunAsync("Report HTML: RMT requires known MLS attribution, is not duplicated and never mutates source", () =>
        {
            foreach (var role in new[] { AccountRoles.Mls, AccountRoles.Administrator, AccountRoles.Superuser, "Unknown", "" })
                foreach (var deleted in new[] { false, true })
                    foreach (var name in new[] { "Full Middle Name", "Full Middle Name, RMT", "Full Middle Name, rMt ", "Full Middle Name RmT", "Full Middle Name,RMT", "Full Middle Name ARMT", "" })
                    {
                        var entry = (LabEntryRecord)Entry();
                        var staff = new LabSignatory { Role = LabSignatory.Examiner, Name = name, UserRoleName = role,
                            UserId = 10, PrcLicenseNumber = "0001234", IsUserDeleted = deleted, Signature = [0xFF, 0xD8, 0xFF, 0x01] };
                        entry.Signatories = [staff, new() { Role = LabSignatory.Pathologist, Name = LabSignatory.PathologistName, UserRoleName = AccountRoles.Mls }];
                        var before = (staff.Role, staff.Name, staff.UserRoleName, staff.UserId, staff.PrcLicenseNumber, staff.IsUserDeleted, Bytes: Convert.ToBase64String(staff.Signature!));
                        var expected = name.Trim();
                        if (role == AccountRoles.Mls && (expected == "Full Middle Name" || expected == "Full Middle Name ARMT")) expected += ", RMT";
                        var html = LabReportHtml.Build(entry);
                        Contains(html, $"<div class=\"name\">{expected}</div><div class=\"license\">PRC License No. 0001234</div><div class=\"role\">Examiner</div>",
                            "Only known MLS roles gain RMT, while the signing role remains Examiner, including deleted accounts");
                        Check(!html.Contains(LabSignatory.PathologistName + ", RMT", StringComparison.Ordinal), "Pathologist never gains RMT.");
                        Equal(before, (staff.Role, staff.Name, staff.UserRoleName, staff.UserId, staff.PrcLicenseNumber, staff.IsUserDeleted, Convert.ToBase64String(staff.Signature!)), "Report leaves every source signatory field unchanged");
                        Equal(html, LabReportHtml.Build(entry), "Repeated rendering is stable");
                        staff.Role = LabSignatory.Verifier;
                        Contains(LabReportHtml.Build(entry), $"<div class=\"name\">{expected}</div><div class=\"license\">PRC License No. 0001234</div><div class=\"role\">Validator</div>",
                            "Validator uses the same role-conditional credential and duplicate rules");
                        Equal(name, staff.Name, "Validator rendering leaves the raw name unchanged");
                    }
        });
        await runner.RunAsync("Report HTML: pregnancy status never prints in worksheet, generic or empty reports", () =>
        {
            foreach (var code in new[] { "LABIMSER", "LABURIA", "UNKNOWN" })
            {
                var entry = (LabEntryRecord)Entry(code);
                entry.Results = LaboratoryCategory.All.FirstOrDefault(category => category.Code == code)?.CreateRows().ToList()
                    ?? [new() { Test = "Saved custom test" }];
                foreach (var row in entry.Results) row.Result = "Saved finding";
                foreach (var mode in new[] { "complete", "custom", "empty" })
                {
                    if (mode == "custom") entry.Results[0].Test = "Renamed saved test";
                    if (mode == "empty") entry.Results.Clear();
                    var baseline = LabReportHtml.Build(entry);
                    foreach (var status in new[] { "Pregnant", "Not Pregnant", "Private pregnancy <status> & sentinel" })
                    {
                        entry.PregnancyStatus = status;
                        Equal(baseline, LabReportHtml.Build(entry), "Pregnancy metadata cannot change report content in " + mode);
                        Equal(status, entry.PregnancyStatus, "Printing does not erase private pregnancy metadata");
                    }
                    entry.PregnancyStatus = "";
                }
            }
        });
        await runner.RunAsync("Report HTML: tests without an entered result are omitted and each section is headed once", () =>
        {
            var entry = Entry("LABURIA");
            Set(entry, "Results", new List<LabTestRow>
            {
                new() { Section = "PHYSICAL EXAMINATION", Test = "COLOR", Result = "Yellow" },
                new() { Section = "PHYSICAL EXAMINATION", Test = "CLARITY", Result = "Clear" },
                new() { Section = "CHEMICAL EXAMINATION", Test = "GLUCOSE", ReferenceRange = "Negative" },
                new() { Section = "MICROSCOPIC EXAMINATION", Test = "WBC", Unit = "/hpf", Result = "  " },
                new() { Section = "MICROSCOPIC EXAMINATION", Test = "RBC", Unit = "/hpf", Result = "0-2" }
            });
            var html = Html(entry);
            foreach (var text in new[] { "COLOR", "Yellow", "CLARITY", "RBC", "0-2", "MICROSCOPIC EXAMINATION" }) Contains(html, text, "Entered test");
            foreach (var text in new[] { "GLUCOSE", "CHEMICAL EXAMINATION", "WBC" })
                Check(!html.Contains(text, StringComparison.Ordinal), "Blank test is omitted: " + text);
            Equal(1, html.Split("PHYSICAL EXAMINATION").Length - 1, "Section heading printed once");
            Set(entry, "Results", new List<LabTestRow> { new() { Test = "GLUCOSE" } });
            Contains(Html(entry), "No test results entered.", "Empty report message");
        });
        await runner.RunAsync("PDF files: comma-separated patient name and full laboratory name", PdfExportTests.FileNames);
        await runner.RunAsync("PDF files: new naming preserves dated folders and duplicate protection", PdfExportTests.DuplicatePaths);
        await runner.RunAsync("PDF close: an existing PDF for the same report is detected across dated folders", PdfExportTests.ExistingPdfDetection);
        await runner.RunAsync("PDF close: Yes waits for validated export/audit and ignores repeated close", PdfExportTests.CloseSaveWaitsForSuccessAsync);
        await runner.RunAsync("PDF close: No waits for warning acknowledgement without saving", PdfExportTests.CloseNoWaitsForAcknowledgementAsync);
        await runner.RunAsync("PDF close: Cancel and unsuccessful save stay open and prompt again", PdfExportTests.CloseCancelAndUnsuccessfulSaveStayOpenAsync);
        await runner.RunAsync("PDF close: validation, export/audit and dialog errors stay visible and allow retry", PdfExportTests.CloseErrorsStayVisibleAndCanRetryAsync);
        await runner.RunAsync("PDF close: expiry bypasses confirmation and stops subsequent operations", PdfExportTests.CloseExpiryStopsFurtherWorkAsync);
        await runner.RunAsync("PDF auto-save: concurrent exports and racing files never overwrite existing PDFs", PdfExportTests.AutomaticSaveNeverOverwritesAsync);
        await runner.RunAsync("PDF auto-save: failure and expiry leave no new PDF or temporary files", PdfExportTests.AutomaticSaveFailuresAndExpiryLeaveNoNewPdfAsync);
        await runner.RunAsync("Report HTML: municipality line uses a 0.02 cm top margin in print and preview", PdfExportTests.Layout);
        await runner.RunAsync("Report HTML: identical page margins for every laboratory and a urinalysis slip that fits the top half sheet", PdfExportTests.UniformPage);
        await runner.RunAsync("Report HTML: the patient block prints compact, its measuring pass agrees, and blank lines cost nothing", PdfExportTests.HalfSheetSpacing);
        await runner.RunAsync("Report HTML: an unreleased entry prints 'Not yet released'", () =>
        {
            var entry = Entry();
            Set(entry, "DateTimeReleased", null);
            var html = Html(entry);
            Contains(html, "Date &amp; Time Released", "Workbook release label");
            Contains(html, "Not yet released", "Unreleased value");
        });
        await runner.RunAsync("Report HTML: legacy category and unsplit patient name are preserved without invented names", () =>
        {
            var entry = Entry();
            foreach (var field in new[] { "LaboratoryCode", "FirstName", "MiddleName", "LastName", "Suffix" }) Set(entry, field, "");
            Set(entry, "PatientName", "Unsplit Legacy <Patient>");
            Equal("Legacy Laboratory Request", Value<string>(entry, "LaboratoryName"), "Legacy category");
            var html = Html(entry);
            Contains(html, "Unsplit Legacy &lt;Patient&gt;", "Legacy saved name");
            Contains(html, "Legacy Laboratory Request", "Legacy heading");
            foreach (var field in new[] { "FirstName", "MiddleName", "LastName", "Suffix" }) Equal("", Value<string>(entry, field), "No name invention");
            Set(entry, "LaboratoryCode", "UNKNOWN");
            Equal("Legacy Laboratory Request", Value<string>(entry, "LaboratoryName"), "Unknown code fallback");
        });
        await runner.RunAsync("Report HTML: result colors use only saved limits, never template reference text", () =>
        {
            var entry = Entry();
            Set(entry, "Results", new List<LabTestRow>
            {
                new() { Test = "No saved limits", Result = "900", ReferenceRange = "0-1" }
            });
            var html = Html(entry);
            Check(!html.Contains("value above", StringComparison.Ordinal), "Reference text must not supply an inferred numeric limit.");
            Contains(html, "<th scope=\"col\">REFERENCE RANGE</th>", "Populated reference range is displayed.");
            Set(entry, "Results", new List<LabTestRow>
            {
                new() { Test = "High result", Result = "4", LowerLimit = "1", UpperLimit = "3", Description = "Saved description", AfbField = "Saved AFB" },
                new() { Test = "Low result", Result = "0.5", LowerLimit = "1", UpperLimit = "3" },
                new() { Test = "Exclusive upper", Result = "200", UpperLimit = "<200" }
            });
            html = Html(entry);
            foreach (var text in new[] { "<td class=\"finding value above\">4</td>", "<td class=\"finding value below\">0.5</td>", "<td class=\"finding value above\">200</td>", "Saved description", "Saved AFB" })
                Contains(html, text, "Saved result detail");
            Check(!html.Contains("<th scope=\"col\">REFERENCE RANGE</th>", StringComparison.Ordinal), "Empty reference-range column is hidden.");
            Check(!html.Contains("Entered", StringComparison.Ordinal), "Fixed limits are not printed as entered values.");
            Check(!html.Contains("diagnosis", StringComparison.OrdinalIgnoreCase), "Report must not add a diagnosis.");
        });
        await runner.RunAsync("Report HTML: long multipage reports are self-contained and retain all rows", () =>
        {
            var entry = Entry();
            Set(entry, "Specimen", new string('Z', 20000) + "\nEND-SPECIMEN");
            Set(entry, "Results", Enumerable.Range(1, 150).Select(i => new LabTestRow
            {
                Test = $"Unique row {i:D4}", Result = "Saved result", ReferenceRange = "First line\nSecond line"
            }).ToList());
            var html = Html(entry);
            for (var i = 1; i <= 150; i++) Contains(html, $"Unique row {i:D4}", "Untruncated result");
            foreach (var required in new[] { "charset=\"utf-8\"", "size: 8.5in 13in", "<thead", "table-header-group", "overflow-wrap", "pre-wrap", "END-SPECIMEN" })
                Contains(html, required, "Printable local document");
            Check(!html.Contains("<script", StringComparison.OrdinalIgnoreCase) && !html.Contains("<link", StringComparison.OrdinalIgnoreCase), "No executable or external assets.");
            // Signature blocks and letterhead artwork carry their own height cap so a replacement logo cannot grow the
            // header; the guard below is about patient and result content, which must never be clipped.
            var contentStyles = System.Text.RegularExpressions.Regex.Replace(html, @"\.signature img\s*\{[^}]*\}", "");
            contentStyles = System.Text.RegularExpressions.Regex.Replace(contentStyles, "<img class=\"logo[^>]*>", "");
            Check(!contentStyles.Contains("overflow: hidden", StringComparison.OrdinalIgnoreCase) && !contentStyles.Contains("max-height", StringComparison.OrdinalIgnoreCase), "Only signature images may have a maximum height; patient and result content must not be clipped.");
        });
        await MonitoringTestsAsync(runner);
        await FileTestsAsync(runner);
        await runner.RunAsync("Report SQLite: migrated prerequisites and isolated fixture cleanup", () => IntegrationAsync(runner));
        await runner.RunAsync("Dashboard SQLite: isolated status and activity fixtures", () => StatusIntegrationAsync(runner));
        Console.WriteLine($"Report results: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
    }

    private const string MonitoringPatientId = "MRHU-MON-0001";

    private static LabEntryRecord MonitoringEntry(DateTime? received, DateTime? released) => new()
    {
        EntryId = 17,
        PatientId = MonitoringPatientId,
        LaboratoryCode = "LABURIA",
        DateTimeReceived = received ?? new DateTime(2024, 4, 15, 9, 15, 0),
        DateTimeReleased = released
    };

    private static async Task MonitoringTestsAsync(TestRunner runner)
    {
        var received = new DateTime(2024, 4, 15, 9, 15, 0);
        await runner.RunAsync("Monitoring: exactly one remark per entry describes its turnaround against one hour", () =>
        {
            Equal(TimeSpan.FromHours(1), LabEntryRecord.MonitoringTarget, "The monitored turnaround target");

            var pending = MonitoringEntry(received, null);
            pending.RefreshMonitoring(received.AddMinutes(59));
            Equal("PENDING", pending.MonitoringStatus, "An unreleased request inside the hour");
            Equal("0:59", pending.ElapsedText, "Elapsed time prints as hours and minutes");
            Equal(false, pending.IsOverdue, "A pending request is not overdue");

            var boundary = MonitoringEntry(received, null);
            boundary.RefreshMonitoring(received.AddMinutes(60));
            Equal("PENDING", boundary.MonitoringStatus, "An unreleased request at exactly one hour");
            Equal("1:00", boundary.ElapsedText, "Elapsed time at the boundary");

            var overdue = MonitoringEntry(received, null);
            overdue.RefreshMonitoring(received.AddMinutes(61));
            Equal("OVERDUE", overdue.MonitoringStatus, "An unreleased request past one hour");
            Equal("1:01", overdue.ElapsedText, "Elapsed time just past the boundary");
            Equal(true, overdue.IsOverdue, "An unreleased request past one hour is overdue");

            var onTime = MonitoringEntry(received, received.AddMinutes(45));
            onTime.RefreshMonitoring(received);
            Equal("ON TIME", onTime.MonitoringStatus, "A request released inside the hour");
            Equal("0:45", onTime.ElapsedText, "Released entries keep the turnaround, not the tick time");

            var releasedBoundary = MonitoringEntry(received, received.AddMinutes(60));
            Equal("ON TIME", releasedBoundary.MonitoringStatus, "A request released at exactly one hour");

            var lateRelease = MonitoringEntry(received, received.AddHours(2).AddMinutes(5));
            lateRelease.RefreshMonitoring(received);
            Equal("RELEASED", lateRelease.MonitoringStatus, "A request released after the hour already ran late");
            Equal("2:05", lateRelease.ElapsedText, "Late turnaround prints in hours and minutes");

            var daysLater = MonitoringEntry(received, received.AddDays(2));
            Equal("RELEASED", daysLater.MonitoringStatus, "A request released days later");
            Equal("48:00", daysLater.ElapsedText, "Elapsed time keeps counting past a day");

            foreach (var entry in new[] { pending, boundary, overdue, onTime, releasedBoundary, lateRelease, daysLater })
                Equal(1, new[] { "PENDING", "OVERDUE", "ON TIME", "RELEASED" }.Count(status => status == entry.MonitoringStatus),
                    "Every row shows exactly one monitoring remark");

            var fixture = Entry("LABCLCH");
            Set(fixture, "DateTimeReleased", null);
            Equal("OVERDUE", Value<string>(fixture, "MonitoringStatus"),
                "An entry that was never released is judged against the machine clock");
            Equal("Not Yet Released", Value<string>(fixture, "ReleasedText"), "The saved fixture still shows its release text");
        });
        await runner.RunAsync("Monitoring: the live tick only moves unreleased rows and announces every change", () =>
        {
            var changed = new List<string>();
            var entry = MonitoringEntry(received, null);
            entry.PropertyChanged += (_, e) => changed.Add(e.PropertyName!);
            entry.RefreshMonitoring(received.AddMinutes(30));
            Equal("PENDING", entry.MonitoringStatus, "The tick at the half hour");
            entry.RefreshMonitoring(received.AddMinutes(75));
            Equal("OVERDUE", entry.MonitoringStatus, "The tick past the hour");
            Equal("1:15", entry.ElapsedText, "The tick advances elapsed time");
            Equal(true, entry.IsOverdue, "The tick raises the overdue flag");
            foreach (var name in new[] { "ElapsedText", "MonitoringStatus", "IsOverdue" })
                Check(changed.Contains(name), $"The row re-renders {name} without another search.");

            var released = MonitoringEntry(received, received.AddHours(3));
            var frozen = released.ElapsedText;
            released.RefreshMonitoring(received.AddDays(30));
            Equal(frozen, released.ElapsedText, "A released request stops accruing elapsed time");
        });
        await runner.RunAsync("Monitoring: a request created before the list opens is already validated", () =>
        {
            Equal("PENDING", MonitoringEntry(DateTime.Now.AddMinutes(-3), null).MonitoringStatus,
                "A request received minutes ago is pending");
            Equal("OVERDUE", MonitoringEntry(DateTime.Now.AddHours(-3), null).MonitoringStatus,
                "A request left unreleased for hours is overdue the moment the list loads");
        });
        await runner.RunAsync("Monitoring: impossible clock skews never show a negative or shifted duration", () =>
        {
            var backwards = MonitoringEntry(received, received.AddMinutes(-30));
            Equal("0:00", backwards.ElapsedText, "A release stamp older than the receipt");
            Equal("ON TIME", backwards.MonitoringStatus, "A release stamp older than the receipt stays inside the hour");

            var utcReceived = new DateTime(2024, 4, 15, 1, 15, 0, DateTimeKind.Utc);
            var utc = MonitoringEntry(utcReceived, utcReceived.AddMinutes(45));
            Equal("0:45", utc.ElapsedText, "Stored UTC timestamps are measured against each other, not a shifted clock");
            Equal("ON TIME", utc.MonitoringStatus, "A stored UTC release inside the hour");

            var utcLate = MonitoringEntry(utcReceived, utcReceived.AddHours(2));
            Equal("2:00", utcLate.ElapsedText, "A stored UTC turnaround past the hour");
            Equal("RELEASED", utcLate.MonitoringStatus, "A stored UTC turnaround past the hour already ran late");
        });
    }

    private static async Task FileTestsAsync(TestRunner runner)
    {
        var root = Path.Combine(Path.GetTempPath(), "MRHUPdf_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string Reserve(DateTime date, string patientId, string? directory = null) =>
            (string)Method("MRHUMedLIS.App.Services.LabReportFiles", "SuggestPdfPath",
                [typeof(string), typeof(DateTime), typeof(string)], typeof(string)).Invoke(null, [directory ?? root, date, patientId])!;
        try
        {
            await runner.RunAsync("PDF files: save date suggests English month and MMddyyyy folders across month/year boundaries", () =>
            {
                var culture = CultureInfo.CurrentCulture;
                try
                {
                    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                    foreach (var (date, relative) in new (DateTime, string)[]
                    {
                        (new(2026, 10, 15, 23, 59, 59), "October 2026/10152026/MRHU-LABCLCH-42-00001.pdf"),
                        (new(2026, 11, 1), "November 2026/11012026/MRHU-LABCLCH-42-00001.pdf"),
                        (new(2027, 1, 1), "January 2027/01012027/MRHU-LABCLCH-42-00001.pdf")
                    })
                    {
                        var path = Reserve(date, "MRHU-LABCLCH-42-00001");
                        Equal(Path.GetFullPath(Path.Combine(root, relative)), path, "Dated filename");
                        Check(Directory.Exists(Path.GetDirectoryName(path)), "The dated folder must exist so the save dialog can open in it.");
                        Check(!File.Exists(path), "Only a suggestion is returned; no placeholder file is created.");
                    }
                }
                finally { CultureInfo.CurrentCulture = culture; }
            });
            await runner.RunAsync("PDF files: suggestions skip an existing PDF and leave it untouched", async () =>
            {
                var date = new DateTime(2026, 10, 15);
                var first = Reserve(date, "MRHU-LABCLCH-99-00001");
                await File.WriteAllTextAsync(first, "%PDF-existing-fixture");
                var second = Reserve(date, "MRHU-LABCLCH-99-00001");
                Equal(Path.Combine(root, "October 2026", "10152026", "MRHU-LABCLCH-99-00001 (2).pdf"), second, "Non-overwriting suffix");
                Equal("%PDF-existing-fixture", await File.ReadAllTextAsync(first), "Original PDF bytes are preserved");
            });
            await runner.RunAsync("PDF files: patient identifiers cannot escape the export directory", async () =>
            {
                foreach (var id in new[] { "../escape", "..\\escape", "a:b", "", ".." })
                    await RejectAsync(() => Task.Run(() => Reserve(new(2026, 10, 15), id)), typeof(ArgumentException));
                Check(!File.Exists(Path.Combine(root, "escape.pdf")), "Rejected identifiers create no outside file.");
            });
            await runner.RunAsync("PDF files: an unwritable folder fails without claiming a destination was saved", async () =>
            {
                var blocked = Path.Combine(root, "not-a-directory");
                await File.WriteAllTextAsync(blocked, "preserve fixture file");
                await RejectAsync(() => Task.Run(() => Reserve(new(2026, 10, 15), "MRHU-42", blocked)), typeof(IOException));
                Equal("preserve fixture file", await File.ReadAllTextAsync(blocked), "Unrelated destination remains unchanged");
            });
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task IntegrationAsync(TestRunner runner)
    {
        // Readiness is checked before any INSERT. Tests never apply schema, seed shared roles, or alter existing users.
        using var connection = new SqliteConnection(AppConfig.LaboratoryEntryConnectionString);
        await connection.OpenAsync();
        using (var prerequisites = new SqliteCommand("""
            SELECT CASE WHEN EXISTS(SELECT 1 FROM pragma_table_info('Users') WHERE name='AccountStatus')
                AND EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='ActivityLog')
                AND EXISTS(SELECT 1 FROM pragma_table_info('laboratoryrequest') WHERE name='PayloadHash')
                AND EXISTS(SELECT 1 FROM pragma_table_info('laboratoryrequest') WHERE name='FirstName')
                AND EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='LaboratoryRequestResult')
                AND EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='LaboratoryRequestSerial')
                AND EXISTS(SELECT 1 FROM pragma_table_info('laboratoryrequest') WHERE name='DateTimeReleased' AND "notnull"=0)
                THEN 1 ELSE 0 END;
            """, connection))
            Check(Convert.ToInt32(await prerequisites.ExecuteScalarAsync()) == 1,
                "Automatic SQLite account/laboratory schema initialization must complete before fixtures.");
        _ = RequiredType(AdminType);
        var users = new List<(int Id, string Username)>();
        var marker = "reporttest_" + Guid.NewGuid().ToString("N")[..20];
        try
        {
            var creator = await FixtureUserAsync(connection, AccountRoles.Mls, users);
            var administrator = await FixtureUserAsync(connection, "Laboratory Administrator", users);
            var superuser = await FixtureUserAsync(connection, "Superuser", users);
            var scientist = await FixtureUserAsync(connection, AccountRoles.Mls, users);
            var entries = new List<object>();
            foreach (var (code, _) in Categories)
                entries.Add(await FixtureEntryAsync(connection, creator, marker, entries.Count + 1, code));
            var first = entries[0];
            var entryId = Value<int>(first, "EntryId");
            var received = Value<DateTime>(first, "DateTimeReceived");

            await runner.RunAsync("Report SQLite: signatories retain account IDs and read PRC licenses from accounts", async () =>
            {
                var signatoryEntryId = Value<int>(await FixtureEntryAsync(connection, creator, Guid.NewGuid().ToString("N"), 1, null), "EntryId");
                using (var license = new SqliteCommand("UPDATE Users SET PrcLicenseNumber = @license WHERE Id = @id;", connection))
                {
                    license.Parameters.Add("@license", SqliteType.Text);
                    license.Parameters.Add("@id", SqliteType.Integer);
                    foreach (var (id, number) in new[] { (creator, "0012345"), (scientist, "0076543") })
                    {
                        license.Parameters["@id"].Value = id;
                        license.Parameters["@license"].Value = number;
                        await license.ExecuteNonQueryAsync();
                    }
                }
                var signatories = new List<LabSignatory>
                {
                    new() { Role = LabSignatory.Pathologist, Name = LabSignatory.PathologistName },
                    new() { Role = LabSignatory.Examiner, Name = "Untrusted name", UserId = creator, PrcLicenseNumber = "Wrong license" },
                    new() { Role = LabSignatory.Verifier, Name = "Untrusted name", UserId = scientist, PrcLicenseNumber = "Wrong license" }
                };
                var loaded = await LabAdminService.GetEntryAsync(administrator, signatoryEntryId);
                var revision = await LabAdminService.UpdateSignatoriesAsync(administrator, signatoryEntryId, signatories, loaded.ResultsRevision);
                var saved = await LabAdminService.GetEntryAsync(administrator, signatoryEntryId);
                Equal(saved.ResultsRevision, revision, "Signatory save returns the committed revision");
                Check(revision != loaded.ResultsRevision, "New signatories invalidate the loaded revision.");
                Equal("0012345", saved.EnteredByPrcLicenseNumber, "Creator license");
                Equal(AccountRoles.Mls, saved.EnteredByRoleName, "Creator role attribution");
                foreach (var (role, id, number) in new[] { (LabSignatory.Examiner, creator, "0012345"), (LabSignatory.Verifier, scientist, "0076543") })
                {
                    var signatory = saved.Signatories.Single(s => s.Role == role);
                    Equal<int?>(id, signatory.UserId, "Linked account ID");
                    Equal("Report Middle Fixture", signatory.Name, "Name comes from the account");
                    Equal(number, signatory.PrcLicenseNumber, "License comes from the account, not submitted text");
                    Equal(AccountRoles.Mls, signatory.UserRoleName, "Role comes from account attribution");
                }
                Contains(LabReportHtml.Build(saved), "Report Middle Fixture, RMT", "Loaded MLS attribution decorates only the report");
                Check(saved.Signatories.Where(signatory => signatory.Role != LabSignatory.Pathologist).All(signatory => signatory.Name == "Report Middle Fixture"), "Rendering does not rewrite saved names.");
                var staff = await LabAdminService.GetMlsStaffAsync(administrator);
                Equal("0076543", staff.Single(u => u.Id == scientist).PrcLicenseNumber, "Validator choice license");
                Equal(AccountRoles.Mls, staff.Single(u => u.Id == scientist).UserRoleName, "Validator choice role attribution");
                Equal("Report Middle Fixture", staff.Single(u => u.Id == scientist).Name, "Account dropdown retains the undecorated complete name");
                var choices = await LabAdminService.GetSignatoryChoicesAsync(administrator);
                Equal(AccountRoles.Mls, choices.Single(choice => choice.Role == LabSignatory.Verifier && choice.UserId == scientist).UserRoleName,
                    "Reusable signature choices carry role attribution");
                signatories[2].UserId = creator;
                await RejectAsync(() => LabAdminService.UpdateSignatoriesAsync(administrator, signatoryEntryId, signatories, saved.ResultsRevision), typeof(ArgumentException));
                signatories[2].UserId = scientist;
                signatories[0].Name = "Another pathologist";
                await RejectAsync(() => LabAdminService.UpdateSignatoriesAsync(administrator, signatoryEntryId, signatories, saved.ResultsRevision), typeof(ArgumentException));
                Equal(3, (await LabAdminService.GetEntryAsync(administrator, signatoryEntryId)).Signatories.Count, "Invalid changes preserve saved signatories");
                using var update = new SqliteCommand("UPDATE Users SET PrcLicenseNumber = '0099999' WHERE Id = @id;", connection);
                update.Parameters.Add("@id", SqliteType.Integer).Value = scientist;
                await update.ExecuteNonQueryAsync();
                var updated = await LabAdminService.GetEntryAsync(administrator, signatoryEntryId);
                Equal("0099999", updated.Signatories.Single(s => s.Role == LabSignatory.Verifier).PrcLicenseNumber, "Reprints use the linked account license");
                Contains(LabReportHtml.Build(updated), "PRC License No. 0099999", "Updated license in report");
            });

            await runner.RunAsync("Report SQLite: administrators and MLS/MT staff load all ten categories, exact saved rows, and the full Entered by name", async () =>
            {
                foreach (var actor in new[] { administrator, superuser, scientist })
                {
                    var listed = await ListAsync(actor, marker);
                    Equal(Categories.Length, listed.Count, "Every staff role lists all entries, not only their own");
                    Check(listed.All(item => Value<string>(item, "EnteredByName") == "Report Middle Fixture"), "List shows the creator's complete name.");
                    Check(listed.All(item => Value<DateTime?>(item, "DateTimeReleased") is null), "New coded entries are listed as not yet released.");
                    foreach (var expected in entries)
                    {
                        var saved = (await CallAsync("GetEntryAsync", actor, Value<int>(expected, "EntryId")))!;
                        foreach (var field in TextFields) Equal(Value<string>(expected, field), Value<string>(saved, field), "Stored " + field);
                        foreach (var field in new[] { "EntryId", "CreatedByUserId" }) Equal(Value<int>(expected, field), Value<int>(saved, field), "Stored " + field);
                        foreach (var field in new[] { "DateOfBirth", "DateTimeReceived" }) Equal(Value<DateTime>(expected, field), Value<DateTime>(saved, field), "Stored " + field);
                        Equal<DateTime?>(null, Value<DateTime?>(saved, "DateTimeReleased"), "Stored release stays empty");
                        Equal("Not Yet Released", Value<string>(saved, "ReleasedText"), "Unreleased display");
                        Equal("Report Middle Fixture", Value<string>(saved, "EnteredByName"), "Entered by complete name");
                        var rows = Value<List<LabTestRow>>(saved, "Results");
                        Equal(2, rows.Count, "Every saved child is loaded");
                        Equal("First saved <test>", rows[0].Test, "RowNumber 1 is first");
                        Equal("Last saved test", rows[1].Test, "RowNumber 9 follows row 1");
                        foreach (var field in ResultFields)
                            Equal(Value<string>(Value<List<LabTestRow>>(expected, "Results")[0], field), Value<string>(rows[0], field), "Stored child " + field);
                        var html = Html(saved);
                        Contains(html, "First saved &lt;test&gt;", "HTML uses persisted rows");
                        Contains(html, "Last saved test", "HTML includes final persisted row");
                        Contains(html, "Not yet released", "HTML shows unreleased state");
                    }
                }
                Equal(0, (await AuditRowsAsync(connection, entryId)).Count, "Reads create no audit events");
            });
            await runner.RunAsync("Report SQLite: literal parameterized search matches ID, names, code, and category", async () =>
            {
                foreach (var search in new[] { marker, Value<string>(first, "PatientId"), "LABCLCH", "CLINICAL CHEMISTRY", marker[..15] })
                {
                    var found = await ListAsync(administrator, search);
                    Check(found.Any(item => Value<int>(item, "EntryId") == entryId), "Search must include the saved fixture.");
                }
                var unique = await ListAsync(administrator, marker);
                Equal(Categories.Length, unique.Count, "Unique fixture search must not leak unrelated requests");
                Equal(0, (await ListAsync(administrator, marker + "' OR 1=1;--")).Count, "SQL syntax remains literal input");
                Equal(0, (await ListAsync(administrator, marker + "%_[")).Count, "LIKE wildcard characters remain literal input");
            });
            await runner.RunAsync("Report SQLite: legacy null metadata is preserved without splitting the saved name", async () =>
            {
                var legacy = await FixtureEntryAsync(connection, creator, marker + "L", 1, null);
                var saved = (await CallAsync("GetEntryAsync", administrator, Value<int>(legacy, "EntryId")))!;
                foreach (var field in new[] { "FirstName", "LastName", "LaboratoryCode" }) Equal("", Value<string>(saved, field), "NULL legacy field " + field);
                Equal(Value<string>(legacy, "PatientName"), Value<string>(saved, "PatientName"), "Legacy name retained");
                Equal("Legacy Laboratory Request", Value<string>(saved, "LaboratoryName"), "Legacy category fallback");
                Equal(Value<DateTime?>(legacy, "DateTimeReleased"), Value<DateTime?>(saved, "DateTimeReleased"), "Legacy release retained");
                Contains(Html(saved), WebUtility.HtmlEncode(Value<string>(legacy, "PatientName")), "Legacy PDF name");
            });
            await runner.RunAsync("Report SQLite: missing, pending, and inactive actors are rejected by every operation", async () =>
            {
                foreach (var actor in new[] { 0, -1 }) await AssertDeniedAsync(actor, entryId, received);
                foreach (var account in new[] { administrator, scientist })
                {
                    foreach (var status in new[] { "Pending", "Inactive" })
                    {
                        await SetFixtureStatusAsync(connection, account, users, status);
                        await AssertDeniedAsync(account, entryId, received);
                    }
                    await SetFixtureStatusAsync(connection, account, users, "Active");
                }
                var nonexistent = await FixtureUserAsync(connection, "Laboratory Administrator", users);
                var identity = users.Single(user => user.Id == nonexistent);
                using (var delete = new SqliteCommand("DELETE FROM Users WHERE Id = @id AND Username = @username;", connection))
                {
                    delete.Parameters.Add("@id", SqliteType.Integer).Value = nonexistent;
                    delete.Parameters.Add("@username", SqliteType.Text).Value = identity.Username;
                    Equal(1, await delete.ExecuteNonQueryAsync(), "Only delete newly created missing-actor fixture");
                }
                users.Remove(identity);
                await AssertDeniedAsync(nonexistent, entryId, received);
                Equal(0, (await AuditRowsAsync(connection, entryId)).Count, "Denied calls never create success audits");
                Equal<DateTime?>(null, Value<DateTime?>((await CallAsync("GetEntryAsync", administrator, entryId))!, "DateTimeReleased"), "Denied calls do not set release");
            });
            await runner.RunAsync("Report SQLite: invalid and stale release edits are atomic, and a saved release changes nothing else", async () =>
            {
                var baseline = (await CallAsync("GetEntryAsync", administrator, entryId))!;
                var oldRevision = Value<string>(baseline, "ResultsRevision");
                var before = await SnapshotAsync(connection, entryId);
                await RejectAsync(() => CallAsync("UpdateReleasedAsync", administrator, entryId, null, received.AddTicks(-1), oldRevision), typeof(ArgumentException));
                await RejectAsync(() => CallAsync("UpdateReleasedAsync", administrator, entryId, null, default(DateTime), oldRevision), typeof(ArgumentException));
                Equal(before, await SnapshotAsync(connection, entryId), "Invalid edits preserve parent, children, series, and audit");
                var changed = received.AddHours(4).AddTicks(1);
                await CallAsync("UpdateReleasedAsync", administrator, entryId, null, changed, oldRevision);
                var after = await SnapshotAsync(connection, entryId);
                Equal(WithoutRelease(before.Parent), WithoutRelease(after.Parent), "Only release changes, including untouched SubmissionId/PayloadHash/CreatedAt");
                Equal(before.Rows, after.Rows, "All child values and RowNumbers unchanged");
                Equal(before.Series, after.Series, "All form counters unchanged");
                var loaded = (await CallAsync("GetEntryAsync", administrator, entryId))!;
                Equal<DateTime?>(changed, Value<DateTime?>(loaded, "DateTimeReleased"), "Exact saved timestamp tick precision is retained");
                Equal(received, Value<DateTime>(loaded, "DateTimeReceived"), "Receipt remains fixed");
                var audit = await AuditRowsAsync(connection, entryId);
                Equal(1, audit.Count, "One committed release audit");
                Equal(administrator, audit[0]!["ActorUserId"]!.GetValue<int>(), "Audit actor");
                Equal("LaboratoryReleasedUpdated", audit[0]!["Action"]!.GetValue<string>(), "Release audit action");
                var details = audit[0]!["Details"]!.GetValue<string>();
                Contains(details, "Not yet released", "Audit before value");
                Contains(details, changed.ToString("O", CultureInfo.InvariantCulture), "Audit after timestamp");
                Check(!details.Contains(marker, StringComparison.Ordinal) && !details.Contains("Saved address", StringComparison.Ordinal), "Audit excludes unrelated patient data");
                await RejectAsync(() => CallAsync("UpdateReleasedAsync", superuser, entryId, null, received.AddHours(1), oldRevision), typeof(InvalidOperationException));
                Equal(after, await SnapshotAsync(connection, entryId), "Stale edit changes nothing and emits no success audit");
                var currentRevision = Value<string>(loaded, "ResultsRevision");
                await CallAsync("UpdateReleasedAsync", administrator, entryId, changed, changed, currentRevision);
                Equal(after, await SnapshotAsync(connection, entryId), "No-op edit emits no mutation audit");
                await CallAsync("UpdateReleasedAsync", scientist, entryId, changed, received, currentRevision);
                var final = (await CallAsync("GetEntryAsync", scientist, entryId))!;
                Equal<DateTime?>(received, Value<DateTime?>(final, "DateTimeReleased"), "Release equal to receipt is valid for MLS/MT");
                Equal(received, Value<DateTime>(final, "DateTimeReceived"), "MLS/MT release edit keeps receipt");
                Equal(1, (await AuditRowsAsync(connection, entryId)).Count(row => row!["ActorUserId"]!.GetValue<int>() == scientist), "MLS/MT release edit is audited with its actor");
            });
            await runner.RunAsync("Report SQLite: concurrent first releases with the same expected empty value and revision permit only one writer", async () =>
            {
                var id = Value<int>(entries[1], "EntryId");
                var baseline = (await CallAsync("GetEntryAsync", administrator, id))!;
                var currentRevision = Value<string>(baseline, "ResultsRevision");
                var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task<bool> AttemptAsync(int actor, DateTime next)
                {
                    await gate.Task;
                    try { await CallAsync("UpdateReleasedAsync", actor, id, null, next, currentRevision); return true; }
                    catch (InvalidOperationException) { return false; }
                }
                var writers = new[]
                {
                    Task.Run(() => AttemptAsync(administrator, received.AddMinutes(1))),
                    Task.Run(() => AttemptAsync(scientist, received.AddMinutes(2)))
                };
                gate.SetResult(true);
                var results = await Task.WhenAll(writers);
                Equal(1, results.Count(success => success), "One optimistic writer succeeds");
                Equal(1, (await AuditRowsAsync(connection, id)).Count, "Exactly one concurrent edit is audited");
            });
            await runner.RunAsync("Report SQLite: PDF audit requires active staff and existing entry and never changes laboratory data", async () =>
            {
                var before = await SnapshotAsync(connection, entryId);
                var count = (await AuditRowsAsync(connection, entryId)).Count;
                await CallAsync("RecordPdfAsync", administrator, entryId);
                await CallAsync("RecordPdfAsync", scientist, entryId);
                var after = await SnapshotAsync(connection, entryId);
                Equal(before.Parent, after.Parent, "PDF parent unchanged");
                Equal(before.Rows, after.Rows, "PDF children unchanged");
                Equal(before.Series, after.Series, "PDF counters unchanged");
                var audit = await AuditRowsAsync(connection, entryId);
                Equal(count + 2, audit.Count, "One PDF audit event per reprint");
                foreach (var actor in new[] { administrator, scientist })
                    Equal(1, audit.Count(row => row!["Action"]!.GetValue<string>() == "LaboratoryPdfReprinted" && row["ActorUserId"]!.GetValue<int>() == actor), "Correct PDF action and actor");
                foreach (var actor in new[] { administrator, superuser, scientist })
                {
                    await RejectAsync(() => CallAsync("GetEntryAsync", actor, -1), typeof(InvalidOperationException));
                    await RejectAsync(() => CallAsync("RecordPdfAsync", actor, -1), typeof(InvalidOperationException));
                    await RejectAsync(() => CallAsync("UpdateReleasedAsync", actor, -1, null, received, string.Empty), typeof(InvalidOperationException));
                }
                Equal(after, await SnapshotAsync(connection, entryId), "Missing-entry operations mutate nothing");
            });
            await runner.RunAsync("Report SQLite: listing is capped to the latest 200 matching entries in deterministic order", async () =>
            {
                var batch = marker + "B";
                var ids = new List<int>();
                for (var index = 1; index <= 205; index++)
                    ids.Add(Value<int>(await FixtureEntryAsync(connection, creator, batch, index, null), "EntryId"));
                var found = await ListAsync(administrator, batch);
                Equal(200, found.Count, "LIMIT 200 matching rows");
                Check(ids.OrderDescending().Take(200).SequenceEqual(found.Select(item => Value<int>(item, "EntryId"))), "Latest entries are ordered by descending immutable EntryId");
                Check((await ListAsync(administrator, "")).Count <= 200, "Empty search is also bounded");
            });
        }
        finally { await CleanupAsync(connection, users); }
    }

    private static async Task StatusIntegrationAsync(TestRunner runner)
    {
        using var connection = new SqliteConnection(AppConfig.LaboratoryEntryConnectionString);
        await connection.OpenAsync();
        var users = new List<(int Id, string Username)>();
        var marker = "status_" + Guid.NewGuid().ToString("N")[..16];
        const int bulkCount = 205;
        const string receivedA = "2026-10-22 09:15:00.1234567";
        const string receivedB = "2026-10-22 09:15:00.1234568";
        const string releasedA = "2026-10-22 13:45:00.7654321";
        const string releasedB = "2026-10-23 13:46:01.7654321";
        var patient = marker + " Ann%_\\' <Patient>";
        var fixtures = new List<(int Id, int Creator, string Code, string Patient, string Received, string? Released, string Specimen)>();
        try
        {
            var creator = await FixtureUserAsync(connection, AccountRoles.Mls, users);
            var namesake = await FixtureUserAsync(connection, AccountRoles.Mls, users);
            var administrator = await FixtureUserAsync(connection, AccountRoles.Administrator, users);
            var superuser = await FixtureUserAsync(connection, AccountRoles.Superuser, users);
            foreach (var grouping in Enum.GetValues<LaboratoryEntryGrouping>())
                Equal(0, (await LabAdminService.GetStatusAsync(administrator, grouping)).Count, "Empty laboratory summary");
            Equal(0, (await AuditService.GetActivitySummaryAsync(administrator)).Count, "Empty activity summary");

            for (var index = 0; index < bulkCount + Categories.Length + 4; index++)
            {
                var code = index < bulkCount ? Categories[0].Code
                    : index < bulkCount + Categories.Length ? Categories[index - bulkCount].Code : null;
                var owner = index < bulkCount ? creator : namesake;
                var name = index < bulkCount ? patient : (index - bulkCount) switch
                {
                    0 => patient + " Jr.",
                    1 => patient.ToUpperInvariant(),
                    2 => patient.Replace("%_", "XY"),
                    3 => patient + " ",
                    _ => marker + " Other patient"
                };
                var received = index < bulkCount || index % 2 == 0 ? receivedA : receivedB;
                var released = index < bulkCount || index % 3 == 0 ? null : index % 3 == 1 ? releasedA : releasedB;
                var specimen = index % 9 == 0 ? "" : index % 2 == 0 ? "Whole blood" : "Serum";
                var entry = await FixtureEntryAsync(connection, owner, marker, index + 1, code);
                var id = Value<int>(entry, "EntryId");
                using var update = new SqliteCommand("""
                    UPDATE laboratoryrequest SET PatientName = @name, DateTimeReceived = @received,
                        DateTimeReleased = @released, Specimen = @specimen WHERE EntryId = @id;
                    """, connection);
                update.Parameters.Add("@name", SqliteType.Text).Value = name;
                update.Parameters.Add("@received", SqliteType.Text).Value = received;
                update.Parameters.Add("@released", SqliteType.Text).Value = (object?)released ?? DBNull.Value;
                update.Parameters.Add("@specimen", SqliteType.Text).Value = specimen;
                update.Parameters.Add("@id", SqliteType.Integer).Value = id;
                Equal(1, await update.ExecuteNonQueryAsync(), "Update isolated status fixture");
                fixtures.Add((id, owner, code ?? "", name, received, released, specimen));
            }
            var printedIds = new HashSet<int> { fixtures[0].Id, fixtures[^1].Id };
            await LabAdminService.RecordPdfAsync(administrator, fixtures[0].Id);
            await LabAdminService.RecordPdfAsync(creator, fixtures[0].Id);
            await LabAdminService.RecordPdfAsync(namesake, fixtures[0].Id);
            await LabAdminService.RecordPdfAsync(administrator, fixtures[^1].Id);
            using (var transaction = connection.BeginTransaction())
            {
                for (var index = 0; index < bulkCount; index++)
                    await AuditService.RecordAsync(connection, transaction, creator, "StatusFixtureActivity", targetUserId: namesake,
                        details: marker + " creator activity %_\\");
                await AuditService.RecordAsync(connection, transaction, namesake, "StatusFixtureTargetOnly", targetUserId: creator,
                    details: marker + " mentions " + users.Single(user => user.Id == creator).Username);
                await AuditService.RecordAsync(connection, transaction, null, "StatusFixtureSystem", targetUserId: creator, details: marker);
                await AuditService.RecordAsync(connection, transaction, null, "StatusFixtureSystemOther", entryId: fixtures[0].Id, details: marker + " %_\\");
                await AuditService.RecordAsync(connection, transaction, creator, "LaboratoryPrintDialogOpened", entryId: fixtures[1].Id);
                await AuditService.RecordAsync(connection, transaction, creator, "laboratorypdfreprinted", entryId: fixtures[2].Id);
                await AuditService.RecordAsync(connection, transaction, creator, "LaboratoryPdfReprinted", targetUserId: creator);
                await AuditService.RecordAsync(connection, transaction, creator, "LaboratoryPdfReprinted", targetUserId: creator, entryId: -1);
                await transaction.CommitAsync();
            }

            var historicUsername = users.Single(user => user.Id == creator).Username;
            var renamedUsername = "renamed_" + Guid.NewGuid().ToString("N");
            using (var rename = new SqliteCommand("UPDATE Users SET Username = @new WHERE Id = @id AND Username = @old;", connection))
            {
                rename.Parameters.Add("@new", SqliteType.Text).Value = renamedUsername;
                rename.Parameters.Add("@old", SqliteType.Text).Value = historicUsername;
                rename.Parameters.Add("@id", SqliteType.Integer).Value = creator;
                Equal(1, await rename.ExecuteNonQueryAsync(), "Rename only isolated actor");
                users[users.FindIndex(user => user.Id == creator)] = (creator, renamedUsername);
            }
            var activity = new List<(long Id, int? Actor)>();
            using (var command = new SqliteCommand("SELECT Id, ActorUserId FROM ActivityLog ORDER BY CreatedAt DESC, Id DESC;", connection))
            using (var reader = await command.ExecuteReaderAsync())
                while (await reader.ReadAsync())
                    activity.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt32(1)));

            foreach (var grouping in Enum.GetValues<LaboratoryEntryGrouping>())
                await runner.RunAsync($"Dashboard SQLite: {grouping} counts every entry and every exact drill-down agrees", async () =>
                {
                    var expected = fixtures
                        .Where(row => grouping != LaboratoryEntryGrouping.ReleasedLaboratoryType || row.Released is not null)
                        .GroupBy(row => grouping switch
                    {
                        LaboratoryEntryGrouping.MedicalTechnologist => row.Creator.ToString(CultureInfo.InvariantCulture),
                        LaboratoryEntryGrouping.LaboratoryRequest or LaboratoryEntryGrouping.ReleasedLaboratoryType => row.Code,
                        LaboratoryEntryGrouping.Received => row.Received,
                        LaboratoryEntryGrouping.Released => row.Released ?? "",
                        LaboratoryEntryGrouping.DonePrint => printedIds.Contains(row.Id) ? "1" : "0",
                        LaboratoryEntryGrouping.All => "1",
                        LaboratoryEntryGrouping.EntryId => row.Id.ToString(CultureInfo.InvariantCulture),
                        _ => row.Patient
                    }).ToDictionary(group => group.Key, group => group.Select(row => row.Id).OrderDescending().ToList());
                    foreach (var actor in new[] { administrator, superuser })
                    {
                        var slices = await LabAdminService.GetStatusAsync(actor, grouping);
                        Equal(expected.Count, slices.Count, "One slice per exact key");
                        Equal((long)expected.Values.Sum(ids => ids.Count), slices.Sum(slice => slice.Count), "Full matching dataset, never latest 200");
                        foreach (var slice in slices)
                        {
                            Check(expected.TryGetValue(slice.Key, out var ids), "No invented slice keys");
                            Equal((long)ids!.Count, slice.Count, "Expected group count");
                            var matches = await LabAdminService.GetEntriesAsync(actor, "", new LaboratoryEntryFilter(grouping, slice.Key));
                            Equal(slice.Count, (long)matches.Count, "Count and link agree without truncation");
                            Check(ids.SequenceEqual(matches.Select(row => row.EntryId)), "Exact members ordered by descending EntryId");
                            if (grouping == LaboratoryEntryGrouping.MedicalTechnologist)
                                Equal($"Report Middle Fixture (USER ID {slice.Key})", slice.Label, "Namesakes distinguished by creator ID");
                            if (grouping is LaboratoryEntryGrouping.LaboratoryRequest or LaboratoryEntryGrouping.ReleasedLaboratoryType)
                            {
                                Equal(Categories.FirstOrDefault(category => category.Code == slice.Key).Name ?? "Legacy Laboratory Request", slice.Label, "Catalogue or legacy label");
                                var expectedSpecimens = ids.Select(id => fixtures.Single(row => row.Id == id).Specimen)
                                    .Select(name => name.Trim().Length == 0 ? "Unspecified" : name.Trim())
                                    .GroupBy(name => name, StringComparer.Ordinal)
                                    .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal)
                                    .Select(group => (Name: group.Key, Records: (long)group.Count())).ToList();
                                Equal(expectedSpecimens.Count, slice.Specimens.Count, "Every specimen type behind the laboratory type is listed");
                                for (var position = 0; position < expectedSpecimens.Count; position++)
                                {
                                    Equal(expectedSpecimens[position].Name, slice.Specimens[position].Label, "Specimen types are named, largest count first");
                                    Equal(expectedSpecimens[position].Records, slice.Specimens[position].Count, "Specimen counts match their records");
                                }
                                Equal(slice.Count, slice.Specimens.Sum(item => item.Count), "Specimen counts total the slice");
                            }
                            else Check(slice.Specimens.Count == 0, "Only laboratory-type slices carry specimen lines");
                            if (grouping == LaboratoryEntryGrouping.PatientName)
                                Equal(slice.Key, slice.Label, "Patient label is exact plain text, not markup or encoded text");
                            if (grouping is LaboratoryEntryGrouping.Received or LaboratoryEntryGrouping.Released)
                            {
                                if (slice.Key == "") Equal("Not yet released", slice.Label, "Null release label");
                                else
                                {
                                    Contains(slice.Label, slice.Key[..10], "Readable date");
                                    Contains(slice.Label, slice.Key.Substring(11, 8), "Readable time, not just date");
                                }
                            }
                            if (grouping == LaboratoryEntryGrouping.DonePrint)
                                Equal(slice.Key == "1" ? "Done Print — PDF generated" : "PDF not generated", slice.Label, "PDF completion label");
                        }
                    }
                });

            await runner.RunAsync("Dashboard SQLite: exact filters preserve literal values and intersect text search before the limit", async () =>
            {
                var filter = new LaboratoryEntryFilter(LaboratoryEntryGrouping.PatientName, patient);
                var matches = await LabAdminService.GetEntriesAsync(administrator, "%_\\' <Patient>", filter);
                Equal(bulkCount, matches.Count, "Literal wildcard search and exact patient filter return all matches");
                Equal(fixtures[0].Id, matches[^1].EntryId, "Earliest matching entry survives beyond latest 200");
                Equal(0, (await LabAdminService.GetEntriesAsync(administrator, "Other patient", filter)).Count, "Search does not override exact filter");
                Equal(0, (await LabAdminService.GetEntriesAsync(administrator, "", filter with { Value = patient + "' OR 1=1 --" })).Count, "Filter SQL syntax remains literal");
                Equal(0, (await LabAdminService.GetEntriesAsync(administrator, "", filter with { Value = "%" })).Count, "Filter is not LIKE");
                foreach (var grouping in Enum.GetValues<LaboratoryEntryGrouping>().Where(value => value != LaboratoryEntryGrouping.DonePrint))
                    Equal(0, (await LabAdminService.GetEntriesAsync(administrator, "", new LaboratoryEntryFilter(grouping, "0"))).Count, "Zero never disables a filter");
                Equal(fixtures.Count - printedIds.Count,
                    (await LabAdminService.GetEntriesAsync(administrator, "", new LaboratoryEntryFilter(LaboratoryEntryGrouping.DonePrint, "0"))).Count,
                    "PDF zero means not generated, including print dialog only");
                Equal(0, (await LabAdminService.GetEntriesAsync(administrator, "", new LaboratoryEntryFilter(LaboratoryEntryGrouping.DonePrint, "2"))).Count, "Invalid PDF value never means all entries");
                var unfiltered = await LabAdminService.GetEntriesAsync(administrator, "");
                Equal(200, unfiltered.Count, "Original API still bounded");
                Check(fixtures.Select(row => row.Id).OrderDescending().Take(200).SequenceEqual(unfiltered.Select(row => row.EntryId)), "Original latest-200 order");
                var explicitNull = await LabAdminService.GetEntriesAsync(administrator, "", null);
                Check(unfiltered.Select(row => row.EntryId).SequenceEqual(explicitNull.Select(row => row.EntryId)), "Null filter retains old semantics");
                await RejectAsync(() => LabAdminService.GetStatusAsync(administrator, (LaboratoryEntryGrouping)999), typeof(ArgumentOutOfRangeException));
                await RejectAsync(() => LabAdminService.GetEntriesAsync(administrator, "", new LaboratoryEntryFilter((LaboratoryEntryGrouping)999, "x")), typeof(ArgumentOutOfRangeException));
            });

            await runner.RunAsync("Dashboard SQLite: activity counts group exact actors, preserve historic usernames and include null actors", async () =>
            {
                foreach (var actor in new[] { administrator, superuser })
                {
                    var slices = await AuditService.GetActivitySummaryAsync(actor);
                    Equal(activity.Select(row => row.Actor).Distinct().Count(), slices.Count, "One slice per actor ID, including null");
                    Equal((long)activity.Count, slices.Sum(slice => slice.Count), "Full audit dataset count");
                    foreach (var slice in slices)
                    {
                        int? userId = slice.Key.Length == 0 ? null : int.Parse(slice.Key, CultureInfo.InvariantCulture);
                        var ids = activity.Where(row => row.Actor == userId).Select(row => row.Id).ToList();
                        Equal((long)ids.Count, slice.Count, "Actor count excludes target and detail mentions");
                        var matches = await AuditService.GetEntriesAsync(actor, "", new ActivityUserFilter(userId));
                        Check(ids.SequenceEqual(matches.Select(row => row.Id)), "Exact actor/null filter matches count and audit order");
                        if (userId is null) Contains(slice.Label, "unattributed", "Null actor label");
                        else Contains(slice.Label, "USER ID " + slice.Key, "Actor identity in label");
                    }
                    var creatorSlice = slices.Single(slice => slice.Key == creator.ToString(CultureInfo.InvariantCulture));
                    Check(creatorSlice.Count > 200, "Actor summary and drill-down exceed 200");
                    Contains(creatorSlice.Label, historicUsername, "Historic log username survives account rename");
                    Check(!creatorSlice.Label.Contains(renamedUsername, StringComparison.Ordinal), "Account rename does not rewrite history label");
                }
            });

            await runner.RunAsync("Dashboard SQLite: activity actor filter is ANDed with every existing text-search branch", async () =>
            {
                foreach (var search in new[] { "", marker, creator.ToString(CultureInfo.InvariantCulture), fixtures[0].Id.ToString(CultureInfo.InvariantCulture), historicUsername, "StatusFixture", "%_\\", "' OR 1=1 --" })
                {
                    var unfiltered = await AuditService.GetEntriesAsync(administrator, search);
                    var explicitNull = await AuditService.GetEntriesAsync(administrator, search, null);
                    Check(unfiltered.Select(row => row.Id).SequenceEqual(explicitNull.Select(row => row.Id)), "Null activity filter retains original search");
                    foreach (var actor in new int?[] { creator, namesake, null, 0, -1 })
                    {
                        var ids = activity.Where(row => row.Actor == actor).Select(row => row.Id).ToHashSet();
                        var expected = unfiltered.Where(row => ids.Contains(row.Id)).Select(row => row.Id);
                        var matches = await AuditService.GetEntriesAsync(administrator, search, new ActivityUserFilter(actor));
                        Check(expected.SequenceEqual(matches.Select(row => row.Id)), "Actor filter intersects username/action/details/target/entry search");
                    }
                }
                var mentioned = await AuditService.GetEntriesAsync(administrator, historicUsername);
                Check(mentioned.Any(row => row.Action == "StatusFixtureTargetOnly"), "Unfiltered search includes another actor's detail mention");
                var exact = await AuditService.GetEntriesAsync(administrator, historicUsername, new ActivityUserFilter(creator));
                Check(exact.All(row => row.Action != "StatusFixtureTargetOnly"), "Exact actor excludes name mentions by another user");
            });

            await runner.RunAsync("Dashboard SQLite: laboratory reads need active staff, audit reads need active administrators, and reads leave no audit traces", async () =>
            {
                async Task DeniedAuditAsync(int actor)
                {
                    await RejectAsync(() => AuditService.GetActivitySummaryAsync(actor), typeof(InvalidOperationException));
                    await RejectAsync(() => AuditService.GetEntriesAsync(actor, ""), typeof(InvalidOperationException));
                    await RejectAsync(() => AuditService.GetEntriesAsync(actor, "", new ActivityUserFilter(null)), typeof(InvalidOperationException));
                }
                async Task DeniedAsync(int actor)
                {
                    foreach (var grouping in Enum.GetValues<LaboratoryEntryGrouping>())
                        await RejectAsync(() => LabAdminService.GetStatusAsync(actor, grouping), typeof(InvalidOperationException));
                    await DeniedAuditAsync(actor);
                }
                // The dashboard counts the records an active technologist may already list, so staff counts are allowed
                // while the audit surfaces, which the dashboard does not show, stay administrator-only for that account.
                foreach (var actor in new[] { creator, namesake })
                {
                    await DeniedAuditAsync(actor);
                    var staffTotal = (await LabAdminService.GetStatusAsync(actor, LaboratoryEntryGrouping.All)).Sum(slice => slice.Count);
                    var adminTotal = (await LabAdminService.GetStatusAsync(administrator, LaboratoryEntryGrouping.All)).Sum(slice => slice.Count);
                    Equal(adminTotal, staffTotal, "Active staff count every record the administrator sees");
                }
                foreach (var actor in new[] { 0, -1 }) await DeniedAsync(actor);
                foreach (var actor in new[] { administrator, superuser, creator })
                {
                    foreach (var status in new[] { "Pending", "Inactive" })
                    {
                        await SetFixtureStatusAsync(connection, actor, users, status);
                        await DeniedAsync(actor);
                        await RejectAsync(() => LabAdminService.GetEntriesAsync(actor, "", new LaboratoryEntryFilter(LaboratoryEntryGrouping.PatientName, patient)), typeof(InvalidOperationException));
                    }
                    await SetFixtureStatusAsync(connection, actor, users, "Active");
                }
                Equal(bulkCount, (await LabAdminService.GetEntriesAsync(creator, "", new LaboratoryEntryFilter(LaboratoryEntryGrouping.PatientName, patient))).Count,
                    "Active MLS retains access to existing Laboratory Entries");
                Equal(activity.Count, (await AuditService.GetEntriesAsync(administrator)).Count, "Dashboard reads do not create activities");
            });

            await runner.RunAsync("Dashboard SQLite: technologist slices name the person and keep the account number only for namesakes", async () =>
            {
                var shared = await LabAdminService.GetStatusAsync(administrator, LaboratoryEntryGrouping.MedicalTechnologist);
                Equal(2, shared.Count, "Two technologists hold the status fixtures");
                Check(shared.All(slice => slice.Label.Contains("USER ID", StringComparison.Ordinal)), "Every namesake slice keeps its number");
                using (var rename = new SqliteCommand("UPDATE Users SET FirstName = 'Unique', MiddleName = 'Sole', LastName = 'Fixture' WHERE Id = @id;", connection))
                {
                    rename.Parameters.Add("@id", SqliteType.Integer).Value = namesake;
                    Equal(1, await rename.ExecuteNonQueryAsync(), "One namesake account was given a sole name");
                }
                var renamed = await LabAdminService.GetStatusAsync(administrator, LaboratoryEntryGrouping.MedicalTechnologist);
                Equal("Unique Sole Fixture", renamed.Single(slice => slice.Key == namesake.ToString(CultureInfo.InvariantCulture)).Label,
                    "A complete name shared by nobody prints without the account number");
                Equal("Report Middle Fixture", renamed.Single(slice => slice.Key == creator.ToString(CultureInfo.InvariantCulture)).Label,
                    "The account left without a namesake loses its number too");
                Equal(shared.Sum(slice => slice.Count), renamed.Sum(slice => slice.Count), "Only the label moved, never the counts");
            });
        }
        finally { await CleanupAsync(connection, users); }
    }

    private static async Task<object?> CallAsync(string name, params object?[] arguments)
    {
        var method = RequiredType(AdminType).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .SingleOrDefault(candidate => candidate.Name == name && candidate.GetParameters().Length == arguments.Length)
            ?? throw new TestFailure("Feature absent: " + name);
        try
        {
            var task = (Task)method.Invoke(null, arguments)!;
            await task;
            return method.ReturnType.IsGenericType ? task.GetType().GetProperty("Result")!.GetValue(task) : null;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    private static async Task<List<object>> ListAsync(int actorId, string search) =>
        ((IEnumerable)(await CallAsync("GetEntriesAsync", actorId, search))!).Cast<object>().ToList();

    private static async Task RejectAsync(Func<Task> action, params Type[] allowed)
    {
        Exception? observed = null;
        try { await action(); }
        catch (Exception exception) { observed = LabRequestTests.Unwrap(exception); }
        Check(observed is not null && allowed.Any(type => type.IsInstanceOfType(observed)), "Expected an explicit authorization, missing-entry, validation, or concurrency rejection, not SQL/build failure.");
    }

    private static async Task AssertDeniedAsync(int actor, int entryId, DateTime received)
    {
        foreach (var operation in new Func<Task>[]
                 {
                     () => CallAsync("GetEntriesAsync", actor, ""), () => CallAsync("GetEntryAsync", actor, entryId),
                     () => CallAsync("UpdateReleasedAsync", actor, entryId, null, received.AddHours(1), string.Empty),
                     () => CallAsync("RecordPdfAsync", actor, entryId)
                 }) await RejectAsync(operation, typeof(UnauthorizedAccessException), typeof(InvalidOperationException));
    }

    private static async Task<int> FixtureUserAsync(SqliteConnection connection, string role, List<(int Id, string Username)> users)
    {
        var username = "reporttest_" + Guid.NewGuid().ToString("N");
        using var command = new SqliteCommand("""
            INSERT INTO Users (Username, FirstName, MiddleName, LastName, EmailAddress, PasswordHash, RoleId, AccountStatus)
            SELECT @username, 'Report', 'Middle', 'Fixture', @email, @hash, RoleId, 'Active'
            FROM Roles WHERE RoleName = @role RETURNING Id;
            """, connection);
        command.Parameters.Add("@username", SqliteType.Text).Value = username;
        command.Parameters.Add("@email", SqliteType.Text).Value = username + "@example.invalid";
        command.Parameters.Add("@hash", SqliteType.Text).Value = "$2a$11$ZwOfOVycE1GpZ6bYsCEce.yJXEipFKcSVRBb36Q0QBQ7tN4wxBLbW";
        command.Parameters.Add("@role", SqliteType.Text).Value = role;
        var value = await command.ExecuteScalarAsync();
        Check(value is long && Convert.ToInt64(value) > 0, "Existing role required for fixture creation; roles are never seeded by fixture helpers.");
        var id = Convert.ToInt32(value);
        users.Add((id, username));
        return id;
    }

    private static async Task<object> FixtureEntryAsync(SqliteConnection connection, int creator, string marker, int sequence, string? code)
    {
        var expected = Entry(code ?? "");
        Set(expected, "PatientId", marker + "-" + sequence.ToString("D3", CultureInfo.InvariantCulture));
        Set(expected, "PatientName", marker + " Saved unsplit full name");
        Set(expected, "LastName", code is null ? "" : marker);
        if (code is null) Set(expected, "FirstName", "");
        Set(expected, "CreatedByUserId", creator);
        Set(expected, "EnteredByName", "Report Middle Fixture");
        if (code is not null) Set(expected, "DateTimeReleased", null);
        var rows = new List<LabTestRow>
        {
            new() { Section = "Saved section", Test = "First saved <test>", Result = "4", Unit = "mg/dL", ReferenceRange = "Saved <reference>\nsecond line", LowerLimit = "1", UpperLimit = "3", Description = "Saved description", AfbField = "Saved AFB" },
            new() { Test = "Last saved test", Result = "Negative", Description = "Final description" }
        };
        Set(expected, "Results", rows);
        using var transaction = connection.BeginTransaction();
        using var command = new SqliteCommand("""
            INSERT INTO laboratoryrequest
                (PatientId, PatientName, FirstName, MiddleName, LastName, Suffix, LaboratoryCode, SerialNumber,
                 PatientAddress, DateOfBirth, Sex, CivilStatus, PhysicianId, DateTimeReceived, DateTimeReleased, Specimen,
                 CreatedByUserId, SubmissionId, PayloadHash)
            VALUES (@PatientId, @PatientName, @FirstName, @MiddleName, @LastName, @Suffix, @LaboratoryCode, @serial,
                @PatientAddress, @DateOfBirth, @Sex, @CivilStatus, @PhysicianId, @DateTimeReceived, @DateTimeReleased,
                @Specimen, @CreatedByUserId, @submission, @hash) RETURNING EntryId;
            """, connection, transaction);
        foreach (var field in TextFields)
            command.Parameters.Add("@" + field, SqliteType.Text).Value =
                code is null && field is "LaboratoryCode" or "FirstName" or "LastName" ? DBNull.Value : Value<string>(expected, field);
        foreach (var field in new[] { "DateOfBirth", "DateTimeReceived", "DateTimeReleased" })
        {
            command.Parameters.Add("@" + field, SqliteType.Text).Value =
                (object?)Value<DateTime?>(expected, field) ?? DBNull.Value;
        }
        command.Parameters.Add("@CreatedByUserId", SqliteType.Integer).Value = creator;
        command.Parameters.Add("@serial", SqliteType.Integer).Value = code is null ? DBNull.Value : (long)sequence;
        command.Parameters.Add("@submission", SqliteType.Text).Value = Guid.NewGuid();
        command.Parameters.Add("@hash", SqliteType.Text).Value = new string('A', 64);
        var entryId = Convert.ToInt32(await command.ExecuteScalarAsync());
        Set(expected, "EntryId", entryId);
        foreach (var index in new[] { 1, 0 })
        {
            using var insert = new SqliteCommand("""
                INSERT INTO LaboratoryRequestResult
                    (EntryId, RowNumber, Section, Test, Result, Unit, ReferenceRange, LowerLimit, UpperLimit, Description, AfbField)
                VALUES (@id, @row, @Section, @Test, @Result, @Unit, @ReferenceRange, @LowerLimit, @UpperLimit, @Description, @AfbField);
                """, connection, transaction);
            insert.Parameters.Add("@id", SqliteType.Integer).Value = entryId;
            insert.Parameters.Add("@row", SqliteType.Integer).Value = index == 0 ? 1 : 9;
            foreach (var field in ResultFields) insert.Parameters.Add("@" + field, SqliteType.Text).Value = Value<string>(rows[index], field);
            await insert.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
        return expected;
    }

    private static async Task SetFixtureStatusAsync(SqliteConnection connection, int id, List<(int Id, string Username)> users, string status)
    {
        using var command = new SqliteCommand("UPDATE Users SET AccountStatus = @value WHERE Id = @id AND Username = @username;", connection);
        command.Parameters.Add("@id", SqliteType.Integer).Value = id;
        command.Parameters.Add("@username", SqliteType.Text).Value = users.Single(user => user.Id == id).Username;
        command.Parameters.Add("@value", SqliteType.Text).Value = status;
        Equal(1, await command.ExecuteNonQueryAsync(), "Update only isolated account status");
    }

    private sealed record Snapshot(string Parent, string Rows, string Series, string Audit);

    private static async Task<Snapshot> SnapshotAsync(SqliteConnection connection, int entryId)
    {
        // Inspect every stored column, including nulls and database-only token/hash fields.
        var parent = await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM laboratoryrequest WHERE EntryId=@id;", ("@id", entryId));
        var rows = await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM LaboratoryRequestResult WHERE EntryId=@id ORDER BY RowNumber;", ("@id", entryId));
        var series = await LabRequestTests.ReadRowsAsync(connection, """
            SELECT LaboratoryCode, MAX(SerialNumber) AS LastSerial FROM laboratoryrequest
            WHERE LaboratoryCode IS NOT NULL GROUP BY LaboratoryCode ORDER BY LaboratoryCode;
            """);
        var audit = await AuditRowsAsync(connection, entryId);
        return new Snapshot(parent.ToJsonString(), rows.ToJsonString(), series.ToJsonString(), audit.ToJsonString());
    }

    private static string WithoutRelease(string json)
    {
        var parsed = JsonNode.Parse(json)!.AsArray();
        foreach (var item in parsed) item!.AsObject().Remove("DateTimeReleased");
        return parsed.ToJsonString();
    }

    private static Task<JsonArray> AuditRowsAsync(SqliteConnection connection, int entryId) =>
        LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM ActivityLog WHERE EntryId=@id ORDER BY Id;", ("@id", entryId));

    private static async Task CleanupAsync(SqliteConnection connection, List<(int Id, string Username)> users)
    {
        var errors = new List<Exception>();
        foreach (var (id, username) in users)
        {
            try
            {
                using var transaction = connection.BeginTransaction(deferred: false);
                await LabRequestTests.AssertFixtureIdentityAsync(connection, transaction, id, username);
                using var command = new SqliteCommand("""
                    DELETE FROM ActivityLog WHERE ActorUserId = @id OR TargetUserId = @id
                        OR EntryId IN (SELECT EntryId FROM laboratoryrequest WHERE CreatedByUserId = @id);
                    DELETE FROM LaboratoryRequestResult WHERE EntryId IN
                        (SELECT EntryId FROM laboratoryrequest WHERE CreatedByUserId = @id);
                    DELETE FROM laboratoryrequest WHERE CreatedByUserId = @id;
                    DELETE FROM LaboratoryRequestSerial WHERE CreatedByUserId = @id;
                    DELETE FROM Users WHERE Id = @id AND Username = @username;
                    """, connection, transaction);
                command.Parameters.Add("@id", SqliteType.Integer).Value = id;
                command.Parameters.Add("@username", SqliteType.Text).Value = username;
                await command.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            catch (Exception exception) { errors.Add(new TestFailure($"Cleanup failed for isolated report account {id}: {exception.Message}")); }
        }
        if (errors.Count != 0) throw new AggregateException("Report fixture cleanup failed; no pre-existing users or patient entries were targeted.", errors);
    }

    private static Type RequiredType(string name) => typeof(AppConfig).Assembly.GetType(name)
        ?? throw new TestFailure("Feature absent: " + name);

    private static void Property(Type type, string name, Type expected)
    {
        var property = type.GetProperty(name);
        Check(property?.PropertyType == expected && property.GetMethod?.IsPublic == true && property.SetMethod?.IsPublic == true,
            $"{type.Name}.{name} must be publicly editable {expected.Name}.");
    }

    private static MethodInfo Method(string type, string name, Type[] parameters, Type returns)
    {
        var method = RequiredType(type).GetMethod(name, BindingFlags.Public | BindingFlags.Static, parameters);
        Check(method?.ReturnType == returns, $"Feature absent or incorrect contract: {type}.{name}");
        return method!;
    }

    private static object Entry(string code = "LABCLCH")
    {
        var entry = Activator.CreateInstance(RequiredType(EntryType))!;
        foreach (var (field, value) in new (string, object)[]
                 {
                     ("EntryId", 17), ("PatientId", "MRHU-SAVED-0042"), ("PatientName", "Saved full name"),
                     ("FirstName", "Ana"), ("MiddleName", "Beatriz"), ("LastName", "de la Cruz"), ("Suffix", "III"),
                     ("LaboratoryCode", code), ("PatientAddress", "Saved address"), ("Sex", "Female"),
                     ("CivilStatus", "Separated"), ("PhysicianId", "MD-SAVED"), ("Specimen", "Saved specimen"),
                     ("DateOfBirth", new DateTime(1987, 6, 23)), ("CreatedByUserId", 42),
                     ("DateTimeReceived", new DateTime(2024, 4, 15, 9, 15, 0).AddTicks(1234567)),
                     ("DateTimeReleased", new DateTime(2024, 4, 15, 13, 45, 0).AddTicks(7654321)),
                     ("EnteredByName", "Saved Entered Name"),
                     ("Results", new List<LabTestRow> { new() { Test = "Saved test", Result = "Saved result" } })
                 }) Set(entry, field, value);
        return entry;
    }

    private static string Html(object entry) => (string)Method(HtmlType, "Build", [RequiredType(EntryType)], typeof(string)).Invoke(null, [entry])!;
    private static void Set(object item, string field, object? value) => item.GetType().GetProperty(field)!.SetValue(item, value);
    private static T Value<T>(object item, string field) => (T)item.GetType().GetProperty(field)!.GetValue(item)!;
    private static void Contains(string value, string expected, string message) => Check(value.Contains(expected, StringComparison.Ordinal), message + " is missing.");
    private static void Check(bool condition, string message) { if (!condition) throw new TestFailure(message); }
    private static void Equal<T>(T expected, T actual, string message) => Check(EqualityComparer<T>.Default.Equals(expected, actual), message + " does not match.");
}
