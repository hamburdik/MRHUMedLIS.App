using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

if (args.Length == 1 && args[0] == "--sqlite")
    return await SqliteMigrationTests.RunAsync();
if (args.Length == 1 && args[0] == "--instance")
    return await SingleInstanceTests.RunAsync();
if (args.Length == 2 && args[0] == "--instance" && args[1] == "child")
    return SingleInstanceTests.RunChild();

if (args.Length == 1 && args[0] == "--read-configuration")
{
    var accounts = new SqliteConnectionStringBuilder(MRHUMedLIS.App.Services.AppConfig.ConnectionString) { Password = "" };
    var laboratory = new SqliteConnectionStringBuilder(MRHUMedLIS.App.Services.AppConfig.LaboratoryEntryConnectionString) { Password = "" };
    Console.WriteLine(accounts.ConnectionString + "|" + laboratory.ConnectionString);
    return 0;
}
if (args.Length == 1 && args[0] == "--configuration")
    return await ConfigurationWorkflowTests.RunAsync();
if (args.Length == 1 && args[0] == "--preview-workbooks")
    return await WorkbookPreviewSmoke.RunAsync();
if (args.Length == 1 && args[0] is "--sql" or "--hold-write-lock")
    return SqliteSmokeCommands.Run(args[0]);

try
{
    SqliteTestDatabase.Configure();
    if (args.Length == 1 && args[0] is "--accounts" or "--reports" or "--report-fields" or "--request-fields" or "--app-wording" or "--workbooks" or "--workbook-reports" or "--deletion" or "--backups" or "--settings" or "--license")
    {
        var suite = args[0] switch
        {
            "--accounts" => "AccountWorkflowTests", "--reports" => "ReportWorkflowTests",
            "--report-fields" => "ReportFieldTests",
            "--request-fields" => "RequestFieldsWorkflowTests",
            "--app-wording" => "AppWordingWorkflowTests",
            "--workbooks" => "WorkbookModelTests", "--deletion" => "DeletionWorkflowTests",
            "--backups" => "BackupWorkflowTests", "--settings" => "SettingsWorkflowTests",
            "--license" => "LicenseWorkflowTests", _ => "WorkbookReportTests"
        };
        var method = typeof(LabRequestTests).Assembly.GetType(suite)?.GetMethod("RunAsync");
        if (method is null) { Console.Error.WriteLine($"FAIL missing {suite}"); return 1; }
        return await (Task<int>)method.Invoke(null, null)!;
    }
    return await LabRequestTests.RunAsync(args);
}
finally { SqliteTestDatabase.Cleanup(); }

internal static class LabRequestTests
{
    private static readonly Assembly AppAssembly = typeof(MRHUMedLIS.App.Services.AppConfig).Assembly;
    private const string ModelName = "MRHUMedLIS.App.Models.LabRequest";
    private const string RowName = "MRHUMedLIS.App.Models.LabTestRow";
    private const string CategoryName = "MRHUMedLIS.App.Models.LaboratoryCategory";
    private const string SavedName = "MRHUMedLIS.App.Models.SavedLabRequest";
    private const string ServiceName = "MRHUMedLIS.App.Services.LabRequestService";
    private static readonly string PasswordHash = BCrypt.Net.BCrypt.HashPassword("IntegrationOnly!2026", 12);
    private static readonly (string Code, string Name)[] Categories =
    [
        ("LABCLCH", "CLINICAL CHEMISTRY"),
        ("LABIMSER", "IMMUNOSEROLOGY"),
        ("LABMAHP", "MATERNAL HEALTH PROGRAM"),
        ("LABCODP", "COMMUNICABLE DISEASE PROGRAM"),
        ("LABHEMA", "HEMATOLOGY"),
        ("LABASSS", "ACID-FAST STAINING FOR SKIN SLIT SMEAR"),
        ("LABSTOE", "FECALYSIS"),
        ("LABURIA", "URINALYSIS"),
        ("LABGRAM", "GRAM STAIN"),
        ("LABHGB", "HEMOGLOBIN")
    ];
    private static readonly string[] RowStrings = ["Test", "Result", "ReferenceRange", "LowerLimit", "UpperLimit"];
    private static readonly string[] RequiredStrings =
        ["LaboratoryCode", "FirstName", "LastName", "PatientAddress", "Sex", "CivilStatus", "PhysicianId", "Specimen"];
    private static readonly (string Name, Type Type)[] RequestProperties =
    [
        ("LaboratoryCode", typeof(string)), ("FirstName", typeof(string)),
        ("MiddleName", typeof(string)), ("LastName", typeof(string)), ("Suffix", typeof(string)),
        ("PatientAddress", typeof(string)), ("DateOfBirth", typeof(DateTime)),
        ("Sex", typeof(string)), ("PregnancyStatus", typeof(string)), ("CivilStatus", typeof(string)),
        ("PhysicianId", typeof(string)), ("DateTimeReceived", typeof(DateTime)),
        ("Specimen", typeof(string)),
        ("CreatedByUserId", typeof(int))
    ];

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Any(arg => arg != "--integration"))
        {
            Console.Error.WriteLine("Usage: dotnet run --project MRHUMedLIS.Tests [-- --integration]");
            return 1;
        }
        var runner = new TestRunner();
        await ContractTestsAsync(runner);
        await IdentifierTestsAsync(runner);
        await NameTestsAsync(runner);
        await PatientProperCaseTestsAsync(runner);
        await ValidationTestsAsync(runner);
        await RowTestsAsync(runner);
        await CategoryTestsAsync(runner);

        if (args.Contains("--integration"))
            await runner.RunAsync("Integration: SQLite prerequisites and isolated cleanup", () => IntegrationAsync(runner));
        else
            Console.WriteLine("SKIP SQLite integration (opt in with --integration); only the isolated database was initialized.");

        Console.WriteLine($"Results: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
    }

    private static async Task ContractTestsAsync(TestRunner runner)
    {
        foreach (var (name, expectedType) in RequestProperties)
            await runner.RunAsync($"API: LabRequest.{name} public editable {expectedType.Name}", () =>
                RequireEditableProperty(RequireType(ModelName), name, expectedType));
        await runner.RunAsync("API: LabRequest has a parameterless constructor", () => _ = New(ModelName));
        await runner.RunAsync("API: LabRequest.SubmissionId is public editable Guid", () =>
        {
            RequireEditableProperty(RequireType(ModelName), "SubmissionId", typeof(Guid));
            var request = New(ModelName);
            var token = Guid.NewGuid();
            Set(request, "SubmissionId", token);
            Equal(token, Get<Guid>(request, "SubmissionId"), "SubmissionId setter retains the supplied token");
        });
        await runner.RunAsync("API: LabRequest.SubmissionId defaults to a stable nonempty token per request", () =>
        {
            var request = New(ModelName);
            var token = Get<Guid>(request, "SubmissionId");
            Check(token != Guid.Empty, "A new request must have a nonempty SubmissionId.");
            Equal(token, Get<Guid>(request, "SubmissionId"), "Reading SubmissionId must not regenerate it");
            Check(token != Get<Guid>(New(ModelName), "SubmissionId"), "Separate drafts must have independent submission tokens.");
        });
        await runner.RunAsync("API: LabRequest has no PatientId input property", () =>
            Check(RequireType(ModelName).GetProperty("PatientId", BindingFlags.Public | BindingFlags.Instance) is null,
                "LabRequest.PatientId must be absent; numbering belongs to the service, not manual input."));
        await runner.RunAsync("API: LabRequest has no DateTimeReleased input; release is set later in Laboratory Entries", () =>
            Check(RequireType(ModelName).GetProperty("DateTimeReleased", BindingFlags.Public | BindingFlags.Instance) is null,
                "LabRequest.DateTimeReleased must be absent; new submissions are saved as not yet released."));
        await runner.RunAsync("API: LabRequest.PatientName is computed readonly string", () =>
            RequireReadOnlyProperty(RequireType(ModelName), "PatientName", typeof(string)));
        await runner.RunAsync("API: LabRequest.Results is editable List<LabTestRow>", () =>
        {
            RequireEditableProperty(RequireType(ModelName), "Results", typeof(List<>).MakeGenericType(RequireType(RowName)));
            var request = New(ModelName);
            var rows = NewRows(NewRow("Replacement test"));
            Set(request, "Results", rows);
            Check(ReferenceEquals(rows, Get(request, "Results")), "Results setter must retain the edited list.");
        });
        await runner.RunAsync("API: pregnancy status is optional, empty by default and serialized without altering names", () =>
        {
            Equal("", Get<string>(New(ModelName), "PregnancyStatus"), "Default pregnancy status");
            var request = ValidRequest(); // Existing callers need not set the optional field.
            AssertValid(request);
            var name = Get<string>(request, "PatientName");
            Set(request, "PregnancyStatus", "Pregnant");
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(request, request.GetType()));
            Equal("Pregnant", json.RootElement.GetProperty("PregnancyStatus").GetString(), "Serialized pregnancy status");
            Equal(name, Get<string>(request, "PatientName"), "Pregnancy status does not change the patient name");
        });
        await runner.RunAsync("API: LabEntryRecord exposes pregnancy status with an empty default", () =>
        {
            const string entryType = "MRHUMedLIS.App.Models.LabEntryRecord";
            RequireEditableProperty(RequireType(entryType), "PregnancyStatus", typeof(string));
            Equal("", Get<string>(New(entryType), "PregnancyStatus"), "Default saved-entry pregnancy status");
        });
        await runner.RunAsync("API: Validate is public instance string? Validate()", () => _ = RequireValidate());
        await runner.RunAsync("API: service returns Task<SavedLabRequest> from CreateAsync(LabRequest)", () => _ = RequireCreate());
        await runner.RunAsync("API: service returns Task<IReadOnlyList<SavedLabRequest>> from CreateManyAsync", () => _ = RequireCreateMany());
        await runner.RunAsync("API: service exposes Task<string> GetNextPatientIdAsync(string, int)", () => _ = RequirePreview());
        await runner.RunAsync("API: SavedLabRequest record exposes EntryId, PatientId, SerialNumber", () =>
        {
            var type = RequireType(SavedName);
            foreach (var (name, expectedType) in new[]
                     { ("EntryId", typeof(int)), ("PatientId", typeof(string)), ("SerialNumber", typeof(long)) })
            {
                var property = RequireProperty(type, name);
                Equal(expectedType, property.PropertyType, $"SavedLabRequest.{name} type");
                Check(property.GetMethod?.IsPublic == true, $"SavedLabRequest.{name} must be publicly readable.");
            }
            Check(type.GetMethod("<Clone>$", BindingFlags.Public | BindingFlags.Instance) is not null ||
                  (type.IsValueType && typeof(IEquatable<>).MakeGenericType(type).IsAssignableFrom(type)),
                "SavedLabRequest must be a record, not a mutable DTO without value semantics.");
        });
        await runner.RunAsync("Config: account and laboratory connections target one encrypted SQLite file", () => _ = LaboratoryConnectionString());
    }

    private static async Task NameTestsAsync(TestRunner runner)
    {
        await runner.RunAsync("Names: all split name parts compose PatientName in order", () =>
            Equal("Maria Isabel Santos Jr.", Get<string>(ValidRequest(), "PatientName"), "Computed full name"));
        foreach (var (label, optional) in new (string, string?)[] { ("null", null), ("empty", ""), ("whitespace", " \t\r\n ") })
            await runner.RunAsync($"Names: {label} middle name and suffix are omitted", () =>
            {
                var request = ValidRequest();
                Set(request, "MiddleName", optional);
                Set(request, "Suffix", optional);
                Equal("Maria Santos", Get<string>(request, "PatientName"), "No extra separators for blank parts");
                AssertValid(request);
            });
        await runner.RunAsync("Names: whitespace is trimmed without losing spaces inside a name", () =>
        {
            var request = ValidRequest();
            Set(request, "FirstName", "  Maria Luisa  ");
            Set(request, "MiddleName", " \t ");
            Set(request, "LastName", "  de la Cruz ");
            Set(request, "Suffix", " III ");
            Equal("Maria Luisa De La Cruz III", Get<string>(request, "PatientName"), "Trimmed nonblank parts");
            AssertValid(request);
        });
        await runner.RunAsync("Names: PatientName recomputes after every name edit", () =>
        {
            var request = ValidRequest();
            foreach (var (field, value, expected) in new[]
                     {
                         ("FirstName", "Ana", "Ana Isabel Santos Jr."),
                         ("MiddleName", "Beatriz", "Ana Beatriz Santos Jr."),
                         ("LastName", "Reyes", "Ana Beatriz Reyes Jr."),
                         ("Suffix", "", "Ana Beatriz Reyes")
                     })
            {
                Set(request, field, value);
                Equal(expected, Get<string>(request, "PatientName"), $"Name after editing {field}");
            }
        });
        await runner.RunAsync("Names: an empty draft has an empty computed name", () =>
            Equal("", Get<string>(New(ModelName), "PatientName"), "Default PatientName"));
    }

    private static async Task PatientProperCaseTestsAsync(TestRunner runner)
    {
        foreach (var (input, expected) in new[]
                 {
                     ("juan dela cruz", "Juan Dela Cruz"),
                     ("MARIA SANTOS", "Maria Santos"),
                     ("juan CARLOS dela CRUZ", "Juan Carlos Dela Cruz"),
                     ("PUROK 2, BARANGAY SAN ISIDRO", "Purok 2, Barangay San Isidro"),
                     ("GENERAL SANTOS CITY, SOUTH COTABATO", "General Santos City, South Cotabato"),
                     ("123 PUROK 1, BRGY. SAN JOSE", "123 Purok 1, Brgy. San Jose"),
                     ("  maria   santos  ", "Maria Santos"),
                     ("juan\tdela\r\ncruz", "Juan Dela Cruz"),
                     ("MARIA ,  SANTOS", "Maria, Santos"),
                     ("iligan-city, lanuza", "Iligan-City, Lanuza"),
                     ("o'connell street, davao", "O'Connell Street, Davao"),
                     ("P.O. BOX 14, general magsaysay", "P.O. Box 14, General Magsaysay"),
                     ("purok 2nd, sitio 3b", "Purok 2nd, Sitio 3b"),
                     ("malungon, south cotabato 9400", "Malungon, South Cotabato 9400"),
                     ("", ""),
                     ("   ", ""),
                     ("123 456", "123 456")
                 })
            await runner.RunAsync($"Proper case: '{input}'", () =>
            {
                var formatted = MRHUMedLIS.App.Models.PatientTextField.ProperCase(input);
                Equal(expected, formatted, "Formatted patient text");
                Equal(formatted, MRHUMedLIS.App.Models.PatientTextField.ProperCase(formatted), "Formatting is idempotent");
            });
        await runner.RunAsync("Proper case: a null patient text becomes empty", () =>
            Equal(string.Empty, MRHUMedLIS.App.Models.PatientTextField.ProperCase(null), "Null input"));
        foreach (var (input, expected) in new[]
                 {
                     ("juan ", "Juan "),
                     ("juan  ", "Juan  "),
                     ("MARIA santos ", "Maria Santos "),
                     ("  maria   santos \t", "Maria Santos \t"),
                     ("   ", "   "),
                     ("juan", "Juan")
                 })
            await runner.RunAsync($"Proper case while typing: '{input}'", () =>
                Equal(expected, MRHUMedLIS.App.Models.PatientTextField.ProperCaseForTyping(input), "Typed text keeps the trailing space"));
        await runner.RunAsync("Proper case while typing: a second word can still be composed", () =>
        {
            var typed = string.Empty;
            foreach (var character in "juan dela cruz")
                typed = MRHUMedLIS.App.Models.PatientTextField.ProperCaseForTyping(typed + character);
            Equal("Juan Dela Cruz", MRHUMedLIS.App.Models.PatientTextField.ProperCase(typed), "Focus loss finishes the collapse");
        });
        await runner.RunAsync("Proper case while typing: suffix III stays uppercase without applying the exception to names", () =>
        {
            var typed = string.Empty;
            foreach (var character in "iii")
                typed = MRHUMedLIS.App.Models.PatientTextField.ProperCaseForTyping(typed + character, isSuffix: true);
            Equal("III", typed, "Typed suffix");
            Equal("III ", MRHUMedLIS.App.Models.PatientTextField.ProperCaseForTyping(typed + " ", isSuffix: true), "Trailing space is kept during typing");
            Equal("Jr.", MRHUMedLIS.App.Models.PatientTextField.ProperCaseForTyping("JR.", isSuffix: true), "Ordinary suffix while typing");
            Equal("Iii", MRHUMedLIS.App.Models.PatientTextField.ProperCase("III"), "Names still follow the ordinary rule");
        });
        await runner.RunAsync("Proper case: the six entered patient fields save formatted", () =>
        {
            var request = ValidRequest();
            Set(request, "FirstName", "juan CARLOS");
            Set(request, "MiddleName", "dela  cruz");
            Set(request, "LastName", "MARIA SANTOS");
            Set(request, "PatientAddress", "PUROK 1, BRGY. SAN JOSE, malungon, south cotabato");
            Equal("Juan Carlos", Get<string>(request, "FirstName"), "First name");
            Equal("Dela Cruz", Get<string>(request, "MiddleName"), "Middle name");
            Equal("Maria Santos", Get<string>(request, "LastName"), "Last name");
            Equal("Purok 1, Brgy. San Jose, Malungon, South Cotabato", Get<string>(request, "PatientAddress"), "Composed address");
            Equal("Juan Carlos Dela Cruz Maria Santos Jr.", Get<string>(request, "PatientName"), "Computed name uses the formatted parts");
            AssertValid(request);
        });
        foreach (var (input, expected) in new (string? Input, string Expected)[]
                 {
                     ("jr.", "Jr."), ("JR.", "Jr."), ("sR.", "Sr."),
                     ("iii", "III"), ("Iii", "III"), ("iIi", "III"), ("III", "III"),
                     ("  iii  ", "III"), ("  JUNIOR   SMITH  ", "Junior Smith"),
                     ("3RD", "3rd"), ("", ""), ("   ", ""), (null, "")
                 })
            await runner.RunAsync($"Proper case: suffix '{input}' is normalized with uppercase III", () =>
            {
                var request = ValidRequest();
                Set(request, "Suffix", input);
                Equal(expected, Get<string>(request, "Suffix"), "Formatted suffix");
                Equal(expected.Length == 0 ? "Maria Isabel Santos" : "Maria Isabel Santos " + expected,
                    Get<string>(request, "PatientName"), "Full name includes the formatted suffix");
                AssertValid(request);
            });
        await runner.RunAsync("Proper case: unrelated fields keep the entered text", () =>
        {
            var request = ValidRequest();
            Set(request, "PhysicianId", "dr. juan dela cruz");
            Set(request, "Specimen", "WHOLE BLOOD");
            Equal("dr. juan dela cruz", Get<string>(request, "PhysicianId"), "Requesting physician keeps its text");
            Equal("WHOLE BLOOD", Get<string>(request, "Specimen"), "Specimen keeps its text");
            AssertValid(request);
        });
        await runner.RunAsync("Proper case: an empty middle name stays optional", () =>
        {
            var request = ValidRequest();
            Set(request, "MiddleName", "   ");
            Equal(string.Empty, Get<string>(request, "MiddleName"), "Blank middle name collapses to empty");
            AssertValid(request);
        });
    }

    private static async Task ValidationTestsAsync(TestRunner runner)
    {
        await runner.RunAsync("Validation: complete valid request with one result row returns null", () => AssertValid(ValidRequest()));
        await runner.RunAsync("Validation: Guid.Empty SubmissionId is rejected", () =>
        {
            var request = ValidRequest();
            Set(request, "SubmissionId", Guid.Empty);
            AssertInvalid(request, "SubmissionId must identify a nonempty submission token");
        });
        foreach (var field in RequiredStrings)
            foreach (var (label, value) in new (string, string?)[] { ("null", null), ("empty", ""), ("whitespace", " \t\r\n ") })
                await runner.RunAsync($"Validation: required {field} rejects {label}", () =>
                {
                    var request = ValidRequest();
                    Set(request, field, value);
                    AssertInvalid(request, $"Missing {field} ({label})");
                });
        foreach (var (code, _) in Categories)
            await runner.RunAsync($"Validation: supported laboratory code {code} is accepted", () =>
            {
                var request = ValidRequest();
                Set(request, "LaboratoryCode", code);
                AssertValid(request);
            });
        foreach (var code in new[] { "UNKNOWN", "LABCLCHX", "CLINICAL CHEMISTRY" })
            await runner.RunAsync($"Validation: unsupported laboratory code '{code}' is rejected", () =>
            {
                var request = ValidRequest();
                Set(request, "LaboratoryCode", code);
                AssertInvalid(request, "Unsupported laboratory code");
            });
        foreach (var userId in new[] { 0, -1, int.MinValue })
            await runner.RunAsync($"Validation: creator {userId} is rejected", () =>
            {
                var request = ValidRequest();
                Set(request, "CreatedByUserId", userId);
                AssertInvalid(request, "Creator ID must be positive");
            });
        await runner.RunAsync("Validation: a positive creator is locally valid without a database lookup", () =>
        {
            var request = ValidRequest();
            Set(request, "CreatedByUserId", int.MaxValue);
            AssertValid(request);
        });
        foreach (var sex in new[] { "Male", "Female" })
            await runner.RunAsync($"Validation: supported sex {sex} is accepted", () =>
            {
                var request = ValidRequest();
                Set(request, "Sex", sex);
                AssertValid(request);
            });
        foreach (var status in new[] { "", "Pregnant", "Not pregnant", "Unknown" })
            await runner.RunAsync($"Validation: Female accepts exact pregnancy status '{status}' without mutation", () =>
            {
                var request = ValidRequest();
                Set(request, "PregnancyStatus", status);
                AssertValid(request);
                Equal(status, Get<string>(request, "PregnancyStatus"), "Validation preserves the selected status");
            });
        foreach (var status in new string?[] { null, " ", "\t\r\n", "pregnant", "Not Pregnant", "unknown", "Pregnant ", " Pregnant", "Unsupported" })
            await runner.RunAsync($"Validation: pregnancy status {Display(status)} is rejected without throwing or normalization", () =>
            {
                var request = ValidRequest();
                Set(request, "PregnancyStatus", status);
                AssertInvalid(request, "Invalid pregnancy status");
                Equal<object?>(status, Get(request, "PregnancyStatus"), "Rejected status remains unchanged");
            });
        foreach (var status in new[] { "Pregnant", "Not pregnant", "Unknown" })
            await runner.RunAsync($"Validation: Male cannot have nonempty pregnancy status '{status}'", () =>
            {
                var request = ValidRequest();
                Set(request, "Sex", "Male");
                Set(request, "PregnancyStatus", status);
                AssertInvalid(request, "Nonempty pregnancy status requires Female");
                Equal("Male", Get<string>(request, "Sex"), "Validation never changes sex");
                Equal(status, Get<string>(request, "PregnancyStatus"), "Validation never silently clears pregnancy status");
                Set(request, "PregnancyStatus", "");
                AssertValid(request);
            });
        foreach (var status in new[] { "Single", "Married", "Widowed", "Separated", "Divorced" })
            await runner.RunAsync($"Validation: supported civil status {status} is accepted", () =>
            {
                var request = ValidRequest();
                Set(request, "CivilStatus", status);
                AssertValid(request);
            });
        foreach (var field in new[] { "Sex", "CivilStatus" })
            await runner.RunAsync($"Validation: unsupported {field} is rejected", () =>
            {
                var request = ValidRequest();
                Set(request, field, "Unsupported");
                AssertInvalid(request, $"Unsupported {field}");
            });
        foreach (var field in new[] { "DateOfBirth", "DateTimeReceived" })
            await runner.RunAsync($"Validation: unselected {field} is rejected", () =>
            {
                var request = ValidRequest();
                Set(request, field, default(DateTime));
                AssertInvalid(request, $"Default {field}");
            });
        await runner.RunAsync("Validation: future DateOfBirth is rejected", () =>
        {
            var request = ValidRequest();
            Set(request, "DateOfBirth", DateTime.Today.AddDays(1));
            AssertInvalid(request, "Future DateOfBirth");
        });
        await runner.RunAsync("Validation: today's DateOfBirth is accepted", () =>
        {
            var request = ValidRequest();
            Set(request, "DateOfBirth", DateTime.Today);
            AssertValid(request);
        });
        foreach (var received in new[] { new DateTime(2021, 7, 8, 6, 12, 34), new DateTime(2023, 11, 12, 14, 5, 6) })
            await runner.RunAsync($"Validation: edited historical receipt {received:yyyy-MM-dd HH:mm:ss} is accepted", () =>
            {
                var request = ValidRequest();
                Set(request, "DateTimeReceived", received);
                AssertValid(request);
            });
        foreach (var (field, limit) in new[] { ("PatientAddress", 500), ("PhysicianId", 50) })
            foreach (var excess in new[] { 0, 1 })
                await runner.RunAsync($"Validation: {field} length {limit + excess} is {(excess == 0 ? "accepted" : "rejected")}", () =>
                {
                    var request = ValidRequest();
                    Set(request, field, new string('X', limit + excess));
                    if (excess == 0) AssertValid(request);
                    else AssertInvalid(request, $"{field} exceeds {limit}");
                });
        foreach (var (field, limit) in new[] { ("FirstName", 50), ("MiddleName", 50), ("LastName", 50), ("Suffix", 20) })
            foreach (var excess in new[] { 0, 1 })
                await runner.RunAsync($"Validation: name part {field} length {limit + excess}", () =>
                {
                    var request = ValidRequest();
                    Set(request, field, new string('A', limit + excess));
                    if (excess == 0) AssertValid(request);
                    else AssertInvalid(request, $"{field} exceeds its storage limit");
                });
        await runner.RunAsync("Validation: null Results is rejected without throwing", () =>
        {
            var request = ValidRequest();
            Set(request, "Results", null);
            AssertInvalid(request, "Missing Results list");
        });
        foreach (var count in new[] { 0, 1, 100, 101 })
            await runner.RunAsync($"Validation: {count} rows respects the inclusive 1..100 bound", () =>
            {
                var request = ValidRequest();
                Set(request, "Results", NewRows(Enumerable.Range(1, count).Select(i => NewRow("Test " + i)).ToArray()));
                if (count is >= 1 and <= 100) AssertValid(request);
                else AssertInvalid(request, $"Invalid row count {count}");
            });
        await runner.RunAsync("Validation: a null child row is rejected without throwing", () =>
        {
            var request = ValidRequest();
            Rows(request).Add(null);
            AssertInvalid(request, "Null child row");
        });
        foreach (var (label, value) in new (string, string?)[] { ("null", null), ("empty", ""), ("whitespace", " \t ") })
            await runner.RunAsync($"Validation: row Test rejects {label}", () =>
            {
                var request = ValidRequest();
                Set(Rows(request)[0]!, "Test", value);
                AssertInvalid(request, "A test name is required on each row");
            });
        await runner.RunAsync("Validation: every row is validated, not only the first", () =>
        {
            var request = ValidRequest();
            Rows(request).Add(NewRow(""));
            AssertInvalid(request, "Invalid second row");
        });
        foreach (var (field, limit) in new[]
                 { ("Test", 200), ("Result", 200), ("ReferenceRange", 1000), ("LowerLimit", 64), ("UpperLimit", 64) })
            foreach (var excess in new[] { 0, 1 })
                await runner.RunAsync($"Validation: row {field} length {limit + excess} is {(excess == 0 ? "accepted" : "rejected")}", () =>
                {
                    var request = ValidRequest();
                    // Leading zeroes make the limit a valid decimal at the string-length boundary.
                    var value = field is "LowerLimit" or "UpperLimit"
                        ? new string('0', limit + excess - 1) + "1"
                        : new string('X', limit + excess);
                    Set(Rows(request)[0]!, field, value);
                    if (excess == 0) AssertValid(request);
                    else AssertInvalid(request, $"{field} exceeds {limit} characters");
                });
        foreach (var result in new[] { "", " \t ", "Negative", "Trace", "5.25" })
            await runner.RunAsync($"Validation: result '{result}' is allowed, including qualitative/pending", () =>
            {
                var request = ValidRequest();
                var row = Rows(request)[0]!;
                Set(row, "Result", result);
                Set(row, "LowerLimit", "1.25");
                Set(row, "UpperLimit", "5.25");
                AssertValid(request);
            });
        foreach (var (label, lower, upper) in new[]
                 {
                     ("no limits", "", ""), ("blank limits", " \t ", " \t "),
                     ("lower only", "-2.5", ""), ("upper only", "", "3.75"),
                     ("equal", "1.25", "1.25"), ("ordered", "-2.5", "3.75")
                 })
            await runner.RunAsync($"Validation: numeric limits {label} are accepted", () =>
            {
                var request = ValidRequest();
                Set(Rows(request)[0]!, "LowerLimit", lower);
                Set(Rows(request)[0]!, "UpperLimit", upper);
                AssertValid(request);
            });
        foreach (var (label, lower, upper) in new[]
                 {
                     ("invalid lower", "abc", "5"), ("invalid upper", "1", "abc"),
                     ("NaN", "NaN", ""), ("infinity", "", "Infinity"),
                     ("decimal overflow", "79228162514264337593543950336", ""),
                     ("reversed", "5.01", "5")
                 })
            await runner.RunAsync($"Validation: numeric limits {label} are rejected", () =>
            {
                var request = ValidRequest();
                Set(Rows(request)[0]!, "LowerLimit", lower);
                Set(Rows(request)[0]!, "UpperLimit", upper);
                AssertInvalid(request, label);
            });
        await runner.RunAsync("Validation: invariant decimal limits work under fr-FR culture", () => WithCulture("fr-FR", () =>
        {
            var request = ValidRequest();
            Set(Rows(request)[0]!, "LowerLimit", "-1.25");
            Set(Rows(request)[0]!, "UpperLimit", "2.75");
            AssertValid(request);
        }));
        await runner.RunAsync("Validation: does not mutate edited row strings or their order", () =>
        {
            var request = ValidRequest();
            var first = NewRow("  Glucose  ", " 4.50 ", " edited reference ", " 1.25 ", " 9.75 ");
            var second = NewRow("Qualitative", "Trace");
            var rows = NewRows(first, second);
            Set(request, "Results", rows);
            AssertValid(request);
            Check(ReferenceEquals(first, Rows(request)[0]) && ReferenceEquals(second, Rows(request)[1]), "Validate must not reorder or replace rows.");
            AssertRow(first, ["  Glucose  ", " 4.50 ", " edited reference ", " 1.25 ", " 9.75 "], "Validation preserves input");
        });
    }

    private static async Task RowTestsAsync(TestRunner runner)
    {
        foreach (var field in RowStrings)
            await runner.RunAsync($"API: LabTestRow.{field} is editable string with empty default", () =>
            {
                RequireEditableProperty(RequireType(RowName), field, typeof(string));
                Equal("", Get<string>(New(RowName), field), $"LabTestRow.{field} default");
            });
        await runner.RunAsync("API: LabTestRow.Comparison is readonly string", () =>
            RequireReadOnlyProperty(RequireType(RowName), "Comparison", typeof(string)));
        await runner.RunAsync("API: LabTestRow implements INotifyPropertyChanged", () =>
            Check(typeof(INotifyPropertyChanged).IsAssignableFrom(RequireType(RowName)), "LabTestRow must implement INotifyPropertyChanged."));
        foreach (var (label, lower, upper, result, expected) in new[]
                 {
                     ("blank draft", "", "", "", "Not compared"),
                     ("numeric without limits", "", "", "2.5", "Not compared"),
                     ("qualitative without limits", "", "", "Negative", "Not compared"),
                     ("whitespace limits", " \t ", " \t ", "2.5", "Not compared"),
                     ("lower bound pending", "1", "", "", "Awaiting result"),
                     ("upper bound pending", "", "3", " \t ", "Awaiting result"),
                     ("two bounds pending", "1", "3", "", "Awaiting result"),
                     ("qualitative", "1", "3", "Negative", "Non-numeric result"),
                     ("units are qualitative", "1", "3", "2 mg/dL", "Non-numeric result"),
                     ("NaN result", "1", "3", "NaN", "Non-numeric result"),
                     ("invalid lower", "bad", "3", "2", "Check numeric limits"),
                     ("invalid upper", "1", "bad", "2", "Check numeric limits"),
                     ("overflow lower", "79228162514264337593543950336", "", "2", "Check numeric limits"),
                     ("reversed bounds", "3", "1", "2", "Check numeric limits"),
                     ("below", "1", "3", "0.99", "Below reference range"),
                     ("above", "1", "3", "3.01", "Above reference range"),
                     ("inside", "1", "3", "2", "Within reference range"),
                     ("inclusive lower", "1", "3", "1", "Within reference range"),
                     ("inclusive upper", "1", "3", "3", "Within reference range"),
                     ("equal bounds", "2", "2", "2", "Within reference range"),
                     ("equal bounds below", "2", "2", "1.99", "Below reference range"),
                     ("equal bounds above", "2", "2", "2.01", "Above reference range"),
                     ("lower only below", "1", "", "0", "Below reference range"),
                     ("lower only inclusive", "1", "", "1", "Within reference range"),
                     ("lower only unbounded above", "1", "", "999", "Within reference range"),
                     ("upper only above", "", "3", "4", "Above reference range"),
                     ("upper only inclusive", "", "3", "3", "Within reference range"),
                     ("upper only unbounded below", "", "3", "-999", "Within reference range"),
                     ("negative decimals", "-2.5", "-1.25", "-1.75", "Within reference range"),
                     ("trimmed numeric strings", " -2.5 ", " 3.75 ", " 2.25 ", "Within reference range")
                 })
            await runner.RunAsync($"Comparison: {label} => {expected}", () =>
                Equal(expected, Get<string>(NewRow("Test", result, "", lower, upper), "Comparison"), label));
        await runner.RunAsync("Comparison: null optional strings behave as blank", () =>
        {
            var row = NewRow("Test");
            Set(row, "LowerLimit", null);
            Set(row, "UpperLimit", null);
            Set(row, "Result", null);
            Equal("Not compared", Get<string>(row, "Comparison"), "No limits");
            Set(row, "LowerLimit", "1");
            Equal("Awaiting result", Get<string>(row, "Comparison"), "Null result with valid limit");
        });
        await runner.RunAsync("Comparison: invariant decimals are independent of fr-FR culture", () => WithCulture("fr-FR", () =>
            Equal("Within reference range", Get<string>(NewRow("Test", "1.50", "", "1.25", "1.75"), "Comparison"), "Invariant comparison")));
        foreach (var field in RowStrings)
            await runner.RunAsync($"INPC: changing {field} notifies itself and Comparison", () =>
            {
                var row = NewRow("Test");
                Check(row is INotifyPropertyChanged, "LabTestRow must implement INotifyPropertyChanged.");
                var notifications = new List<string?>();
                ((INotifyPropertyChanged)row).PropertyChanged += (_, e) => notifications.Add(e.PropertyName);
                Set(row, field, field is "LowerLimit" or "UpperLimit" ? "1.25" : "Edited");
                Check(notifications.Contains(field), $"Editing {field} did not notify its binding.");
                Check(notifications.Contains("Comparison"), $"Editing {field} did not notify Comparison.");
            });
        await runner.RunAsync("INPC: result/limit edits drive live Comparison transitions", () =>
        {
            var row = NewRow("Test");
            Check(row is INotifyPropertyChanged, "LabTestRow must implement INotifyPropertyChanged.");
            var observed = new List<string>();
            ((INotifyPropertyChanged)row).PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == "Comparison") observed.Add(Get<string>(row, "Comparison"));
            };
            foreach (var (field, value, expected) in new[]
                     {
                         ("LowerLimit", "1", "Awaiting result"),
                         ("Result", "0.5", "Below reference range"),
                         ("Result", "1", "Within reference range"),
                         ("UpperLimit", "3", "Within reference range"),
                         ("Result", "4", "Above reference range"),
                         ("Result", "Trace", "Non-numeric result"),
                         ("Result", "2", "Within reference range"),
                         ("LowerLimit", "4", "Check numeric limits"),
                         ("LowerLimit", "", "Within reference range"),
                         ("UpperLimit", "", "Not compared")
                     })
            {
                observed.Clear();
                Set(row, field, value);
                Equal(expected, Get<string>(row, "Comparison"), $"Comparison after {field}={value}");
                Check(observed.Contains(expected), $"Comparison notification must expose updated '{expected}', not stale state.");
            }
        });
    }

    private static async Task CategoryTestsAsync(TestRunner runner)
    {
        await runner.RunAsync("Categories: All contains all ten workbook and program Code/Name mappings", () =>
        {
            var actual = AllCategories();
            Equal(Categories.Length, actual.Length, "Category count");
            Equal(Categories.Length, actual.Select(c => Get<string>(c, "Code")).Distinct(StringComparer.Ordinal).Count(), "Unique category codes");
            foreach (var (code, name) in Categories)
            {
                var category = actual.SingleOrDefault(c => Get<string>(c, "Code") == code);
                Check(category is not null, $"Missing category {code}.");
                Equal(name, Get<string>(category!, "Name"), $"Display name for {code}");
            }
        });
        foreach (var (code, _) in Categories)
            await runner.RunAsync($"Categories: {code}.CreateRows creates isolated observable drafts", () =>
            {
                var category = AllCategories().Single(c => Get<string>(c, "Code") == code);
                var method = RequireType(CategoryName).GetMethod("CreateRows", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)
                    ?? throw new TestFailure($"Feature absent: {CategoryName}.CreateRows() public instance method.");
                Equal(typeof(ObservableCollection<>).MakeGenericType(RequireType(RowName)), method.ReturnType, "CreateRows return type");
                var first = method.Invoke(category, null) as IList
                    ?? throw new TestFailure("CreateRows must return a non-null observable collection.");
                var second = method.Invoke(category, null) as IList
                    ?? throw new TestFailure("Repeated CreateRows must return a non-null observable collection.");
                Check(!ReferenceEquals(first, second), "Each CreateRows call must return a fresh collection.");
                var firstRows = first.Cast<object>().ToArray();
                var secondRows = second.Cast<object>().ToArray();
                Equal(firstRows.Length, secondRows.Length, "Fresh drafts start with the same template count (zero is allowed)");
                for (var i = 0; i < firstRows.Length; i++)
                {
                    Equal(RequireType(RowName), firstRows[i].GetType(), "Draft row type");
                    foreach (var other in secondRows)
                        Check(!ReferenceEquals(firstRows[i], other), "Draft rows must never be shared between requests.");
                    foreach (var field in RowStrings)
                        Equal(Get<string>(firstRows[i], field), Get<string>(secondRows[i], field), $"Fresh template {field}");
                    Equal("", Get<string>(firstRows[i], "Result"), "Fresh drafts have no patient result");
                    // Test/reference/limits may be populated by future category templates.
                }
                var snapshot = secondRows.Select(r => RowStrings.Select(f => Get<string>(r, f)).ToArray()).ToArray();
                foreach (var row in firstRows) Set(row, "Result", "Edited result");
                first.Clear();
                first.Add(NewRow("User-added test"));
                Equal(secondRows.Length, second.Count, "Deleting/adding rows must not alter another draft");
                for (var i = 0; i < secondRows.Length; i++) AssertRow(secondRows[i], snapshot[i], "Other draft remains pristine");
            });
    }

    private static Type RequireType(string name) => AppAssembly.GetType(name)
        ?? throw new TestFailure($"Feature absent: {name} was not found. Reflection intentionally keeps RED tests buildable before the production API exists.");

    private static PropertyInfo RequireProperty(Type type, string name) =>
        type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)
        ?? throw new TestFailure($"Feature absent: {type.FullName}.{name} public instance property.");

    private static void RequireEditableProperty(Type type, string name, Type expectedType)
    {
        var property = RequireProperty(type, name);
        Equal(expectedType, property.PropertyType, $"{type.Name}.{name} type");
        Check(property.GetMethod?.IsPublic == true && property.SetMethod?.IsPublic == true,
            $"{type.Name}.{name} must have public getter and setter.");
    }

    private static void RequireReadOnlyProperty(Type type, string name, Type expectedType)
    {
        var property = RequireProperty(type, name);
        Equal(expectedType, property.PropertyType, $"{type.Name}.{name} type");
        Check(property.GetMethod?.IsPublic == true && property.SetMethod is null,
            $"{type.Name}.{name} must be computed with a public getter and no setter.");
    }

    private static MethodInfo RequireValidate()
    {
        var method = RequireType(ModelName).GetMethod("Validate", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)
            ?? throw new TestFailure($"Feature absent: {ModelName}.Validate() public instance method.");
        Equal(typeof(string), method.ReturnType, "Validate() returns string? (null for valid, nonempty message for invalid)");
        return method;
    }

    private static MethodInfo RequireCreate()
    {
        var method = RequireType(ServiceName).GetMethod("CreateAsync", BindingFlags.Public | BindingFlags.Static, [RequireType(ModelName)])
            ?? throw new TestFailure($"Feature absent: {ServiceName}.CreateAsync(LabRequest) public static method.");
        Equal(typeof(Task<>).MakeGenericType(RequireType(SavedName)), method.ReturnType, "CreateAsync return type");
        return method;
    }

    private static MethodInfo RequireCreateMany()
    {
        var inputType = typeof(IReadOnlyList<>).MakeGenericType(RequireType(ModelName));
        var method = RequireType(ServiceName).GetMethod("CreateManyAsync", BindingFlags.Public | BindingFlags.Static, [inputType])
            ?? throw new TestFailure($"Feature absent: {ServiceName}.CreateManyAsync(IReadOnlyList<LabRequest>).");
        var savedListType = typeof(IReadOnlyList<>).MakeGenericType(RequireType(SavedName));
        Equal(typeof(Task<>).MakeGenericType(savedListType), method.ReturnType, "CreateManyAsync return type");
        return method;
    }

    private static MethodInfo RequirePreview()
    {
        var method = RequireType(ServiceName).GetMethod("GetNextPatientIdAsync", BindingFlags.Public | BindingFlags.Static, [typeof(string), typeof(int)])
            ?? throw new TestFailure($"Feature absent: {ServiceName}.GetNextPatientIdAsync(string laboratoryCode, int userId).");
        Equal(typeof(Task<string>), method.ReturnType, "GetNextPatientIdAsync return type");
        return method;
    }

    private static object[] AllCategories()
    {
        var type = RequireType(CategoryName);
        var property = type.GetProperty("All", BindingFlags.Public | BindingFlags.Static)
            ?? throw new TestFailure($"Feature absent: {CategoryName}.All public static property.");
        Check(property.GetMethod?.IsPublic == true, "LaboratoryCategory.All must be publicly readable.");
        var value = property.GetValue(null);
        Check(value is IEnumerable, "LaboratoryCategory.All must be a non-null enumerable.");
        var categories = ((IEnumerable)value!).Cast<object>().ToArray();
        foreach (var category in categories)
        {
            Equal(type, category.GetType(), "All item type");
            Equal(typeof(string), RequireProperty(type, "Code").PropertyType, "Category Code type");
            Equal(typeof(string), RequireProperty(type, "Name").PropertyType, "Category Name type");
        }
        return categories;
    }

    private static object New(string typeName) => Activator.CreateInstance(RequireType(typeName))
        ?? throw new TestFailure($"{typeName} could not be constructed.");

    private static object ValidRequest(int userId = 42, string code = "LABCLCH")
    {
        var request = New(ModelName);
        Set(request, "LaboratoryCode", code);
        Set(request, "FirstName", "Maria");
        Set(request, "MiddleName", "Isabel");
        Set(request, "LastName", "Santos");
        Set(request, "Suffix", "Jr.");
        Set(request, "PatientAddress", "42 Mabini Street, Quezon City");
        Set(request, "DateOfBirth", new DateTime(1987, 6, 23));
        Set(request, "Sex", "Female");
        Set(request, "CivilStatus", "Married");
        Set(request, "PhysicianId", "MD-0073");
        Set(request, "DateTimeReceived", new DateTime(2024, 4, 15, 9, 15, 0));
        Set(request, "Specimen", "Whole blood (EDTA), 5 mL");
        Set(request, "CreatedByUserId", userId);
        Set(request, "Results", NewRows(NewRow("Glucose")));
        return request;
    }

    private static object NewRow(string test, string result = "", string reference = "", string lower = "", string upper = "")
    {
        var row = New(RowName);
        var values = new[] { test, result, reference, lower, upper };
        for (var i = 0; i < RowStrings.Length; i++) Set(row, RowStrings[i], values[i]);
        return row;
    }

    private static IList NewRows(params object[] rows)
    {
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(RequireType(RowName)))!;
        foreach (var row in rows) list.Add(row);
        return list;
    }

    private static IList Rows(object request) => Get(request, "Results") as IList
        ?? throw new TestFailure("LabRequest.Results must be a non-null editable List<LabTestRow>.");

    private static object? Get(object target, string name) => RequireProperty(target.GetType(), name).GetValue(target);
    private static T Get<T>(object target, string name)
    {
        var value = Get(target, name);
        Check(value is T, $"{target.GetType().Name}.{name}: expected {typeof(T).Name}, got {Display(value)}.");
        return (T)value!;
    }
    private static void Set(object target, string name, object? value) => RequireProperty(target.GetType(), name).SetValue(target, value);
    private static void AssertValid(object request) =>
        Equal<object?>(null, RequireValidate().Invoke(request, null), "Valid model must return null from Validate()");
    private static void AssertInvalid(object request, string scenario)
    {
        var result = RequireValidate().Invoke(request, null);
        Check(result is string message && !string.IsNullOrWhiteSpace(message),
            $"{scenario}: expected nonempty validation message, got {Display(result)}.");
    }
    private static void AssertRow(object row, string[] values, string scenario)
    {
        for (var i = 0; i < RowStrings.Length; i++) Equal(values[i], Get<string>(row, RowStrings[i]), $"{scenario}: {RowStrings[i]}");
    }
    private static void WithCulture(string name, Action test)
    {
        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(name);
            test();
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    private static string LaboratoryConnectionString()
    {
        var config = typeof(MRHUMedLIS.App.Services.AppConfig);
        var property = config.GetProperty("LaboratoryEntryConnectionString", BindingFlags.Public | BindingFlags.Static)
            ?? throw new TestFailure("Feature absent: AppConfig.LaboratoryEntryConnectionString public static property.");
        Equal(typeof(string), property.PropertyType, "LaboratoryEntryConnectionString type");
        var value = property.GetValue(null) as string;
        Check(!string.IsNullOrWhiteSpace(value), "LaboratoryEntryConnectionString must not be blank.");
        var builder = new SqliteConnectionStringBuilder(value!);
        var accounts = new SqliteConnectionStringBuilder(MRHUMedLIS.App.Services.AppConfig.ConnectionString);
        Check(!string.IsNullOrWhiteSpace(builder.DataSource) && builder.DataSource != ":memory:", "Laboratory requests must use the encrypted SQLite file.");
        Equal(Path.GetFullPath(accounts.DataSource), Path.GetFullPath(builder.DataSource), "Accounts and laboratory requests use one database file");
        Check(!string.IsNullOrWhiteSpace(builder.Password) && builder.Password == accounts.Password, "Both connections require the same SQLCipher key.");
        Check(builder.ForeignKeys == true && accounts.ForeignKeys == true, "All database connections enforce foreign keys.");
        return value!;
    }

    private static async Task<SavedValue> CreateAsync(object request)
    {
        // No compile-time references to planned APIs: missing features fail tests, not the build.
        var value = RequireCreate().Invoke(null, [request]);
        Check(value is Task, "CreateAsync must return a non-null Task<SavedLabRequest>.");
        await (Task)value!;
        var saved = Get(value!, "Result");
        Check(saved is not null && saved.GetType() == RequireType(SavedName), "CreateAsync must return a non-null SavedLabRequest.");
        var result = new SavedValue(Get<int>(saved!, "EntryId"), Get<string>(saved!, "PatientId"), Get<long>(saved!, "SerialNumber"));
        Check(result.EntryId > 0 && result.SerialNumber > 0, "Saved request must have positive EntryId and SerialNumber.");
        Check(!string.IsNullOrWhiteSpace(result.PatientId), "Saved PatientId must not be blank.");
        AssertNumberedId(result.PatientId, result.SerialNumber);
        Equal(ExpectedPatientId(Get<string>(request, "LaboratoryCode"), result.SerialNumber),
            result.PatientId, "Saved PatientId is MRHU-<form>-<serial in Crockford Base32>");
        return result;
    }

    private static async Task<SavedValue[]> CreateManyAsync(params object[] requests)
    {
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(RequireType(ModelName)))!;
        foreach (var request in requests) list.Add(request);
        var value = RequireCreateMany().Invoke(null, [list]);
        Check(value is Task, "CreateManyAsync must return a non-null task.");
        await (Task)value!;
        var result = Get(value!, "Result") as IEnumerable;
        Check(result is not null, "CreateManyAsync must return a saved-request list.");
        var saved = result!.Cast<object>().Select(item =>
            new SavedValue(Get<int>(item, "EntryId"), Get<string>(item, "PatientId"), Get<long>(item, "SerialNumber"))).ToArray();
        Equal(requests.Length, saved.Length, "One saved result per batch request");
        var tails = saved.Select(item => item.PatientId.Split('-')[^1]).ToArray();
        Equal(tails.Length, tails.Distinct(StringComparer.Ordinal).Count(),
            "Forms submitted together must not share a trailing Patient ID segment");
        for (var index = 0; index < saved.Length; index++)
        {
            Check(saved[index].EntryId > 0 && saved[index].SerialNumber > 0, "Batch saved identifiers must be positive.");
            Equal(ExpectedPatientId(Get<string>(requests[index], "LaboratoryCode"), saved[index].SerialNumber),
                saved[index].PatientId, "Batch results follow input order with canonical patient IDs");
        }
        return saved;
    }

    private static async Task PregnancyIntegrationAsync(TestRunner runner, SqliteConnection connection, int technicianRole,
        List<(int Id, string Username)> users)
    {
        foreach (var (sex, status) in new[]
        {
            ("Female", ""), ("Female", "Pregnant"), ("Female", "Not pregnant"), ("Female", "Unknown"), ("Male", "")
        })
            await runner.RunAsync($"Integration: {sex} pregnancy '{status}' persists, retries exactly and participates in payload identity", async () =>
            {
                var userId = await CreateUserAsync(connection, "pregnancy", technicianRole, users);
                var request = ValidRequest(userId);
                Set(request, "Sex", sex);
                if (status.Length > 0) Set(request, "PregnancyStatus", status); // Also exercise callers omitting the optional field.
                var saved = await CreateAsync(request);
                await AssertPregnancyStoredAsync(connection, userId, saved, sex, status);
                var before = await SnapshotAsync(connection, userId);
                var nextEntry = await NextEntryIdAsync(connection);
                var retry = ValidRequest(userId);
                Set(retry, "SubmissionId", Get<Guid>(request, "SubmissionId"));
                Set(retry, "Sex", sex);
                Set(retry, "PregnancyStatus", status);
                Equal(saved, await CreateAsync(retry), "Identical pregnancy payload returns the original saved request");
                Equal(before, await SnapshotAsync(connection, userId), "Pregnancy retry changes no parent, child, serial or audit");
                if (sex == "Female")
                {
                    Set(retry, "PregnancyStatus", status == "Pregnant" ? "Not pregnant" : "Pregnant");
                    AssertValid(retry); // A valid clinical edit must conflict with the saved token, not fail local validation.
                    await ExpectExceptionAsync<InvalidOperationException>(async () => { _ = await CreateAsync(retry); }, "Changed pregnancy with a saved submission token");
                    Equal(before, await SnapshotAsync(connection, userId), "Rejected pregnancy edit leaves persisted data and audit untouched");
                    Equal(saved, await CreateAsync(request), "Original pregnancy payload remains retryable after rejection");
                }
                Equal(nextEntry, await NextEntryIdAsync(connection), "Pregnancy retries and rejected edits allocate no request number");
                await AssertPregnancyStoredAsync(connection, userId, saved, sex, status);
            });

        await runner.RunAsync("Integration: invalid pregnancy values reject single and batch submissions without partial writes", async () =>
        {
            var userId = await CreateUserAsync(connection, "pregnancy_invalid", technicianRole, users);
            var before = await SnapshotAsync(connection, userId);
            var nextEntry = await NextEntryIdAsync(connection);
            var invalid = new string?[] { null, " ", "\t\r\n", "pregnant", "Not Pregnant", "unknown", "Pregnant ", " Pregnant", "Unsupported" }
                .Select(status => (Sex: "Female", Status: status))
                .Concat(new[] { "Pregnant", "Not pregnant", "Unknown" }.Select(status => (Sex: "Male", Status: (string?)status)));
            foreach (var (sex, status) in invalid)
            {
                var request = ValidRequest(userId);
                Set(request, "Sex", sex);
                Set(request, "PregnancyStatus", status);
                await ExpectExceptionAsync<ArgumentException>(async () => { _ = await CreateAsync(request); }, "Invalid pregnancy single submission");
                await ExpectExceptionAsync<ArgumentException>(async () => { _ = await CreateManyAsync(ValidRequest(userId, "LABURIA"), request); }, "Invalid pregnancy batch submission");
                Equal(before, await SnapshotAsync(connection, userId), "Invalid pregnancy never writes a partial batch or audit");
                Equal(nextEntry, await NextEntryIdAsync(connection), "Invalid pregnancy never consumes a request number");
                Equal(sex, Get<string>(request, "Sex"), "Rejected submission never changes sex");
                Equal<object?>(status, Get(request, "PregnancyStatus"), "Rejected submission never normalizes or clears pregnancy status");
            }
        });

        await runner.RunAsync("Integration: pregnancy round-trips across a multi-form batch and a changed token rolls back the batch", async () =>
        {
            var userId = await CreateUserAsync(connection, "pregnancy_batch", technicianRole, users);
            var requests = new[] { "LABURIA", "LABIMSER", "LABHEMA" }.Select(code => ValidRequest(userId, code)).ToArray();
            foreach (var request in requests) Set(request, "PregnancyStatus", "Pregnant");
            var saved = await CreateManyAsync(requests);
            for (var index = 0; index < saved.Length; index++)
                await AssertPregnancyStoredAsync(connection, userId, saved[index], "Female", "Pregnant");
            var before = await SnapshotAsync(connection, userId);
            var nextEntry = await NextEntryIdAsync(connection);
            var retried = await CreateManyAsync(requests);
            Check(saved.SequenceEqual(retried), "Identical pregnancy batch returns the original identifiers in input order.");
            Equal(before, await SnapshotAsync(connection, userId), "Batch retry changes no data or audit");
            Set(requests[0], "PregnancyStatus", "Unknown");
            // Chemistry precedes urinalysis in catalog order, so this tests rollback after a real insert.
            await ExpectExceptionAsync<InvalidOperationException>(async () =>
                { _ = await CreateManyAsync(ValidRequest(userId), requests[0]); }, "Changed pregnancy token after an earlier batch insert");
            Equal(before, await SnapshotAsync(connection, userId), "Pregnancy token conflict rolls back the entire batch");
            Equal(nextEntry, await NextEntryIdAsync(connection), "Rolled-back pregnancy batch consumes no request number");
            Set(requests[0], "PregnancyStatus", "Pregnant");
            retried = await CreateManyAsync(requests);
            Check(saved.SequenceEqual(retried), "Original batch remains retryable after a conflict.");
        });
    }

    private static async Task AssertPregnancyStoredAsync(SqliteConnection connection, int actorId, SavedValue saved, string sex, string status)
    {
        var rows = await ReadRowsAsync(connection, "SELECT Sex, PregnancyStatus FROM laboratoryrequest WHERE EntryId=@id;", ("@id", saved.EntryId));
        Equal(1, rows.Count, "Exactly one stored pregnancy record");
        Equal(sex, rows[0]!["Sex"]!.GetValue<string>(), "Stored sex");
        Equal(status, rows[0]!["PregnancyStatus"]!.GetValue<string>(), "Exact stored pregnancy status, never NULL");
        var detail = await MRHUMedLIS.App.Services.LabAdminService.GetEntryAsync(actorId, saved.EntryId);
        var listed = (await MRHUMedLIS.App.Services.LabAdminService.GetEntriesAsync(actorId)).Single(entry => entry.EntryId == saved.EntryId);
        var queried = (await MRHUMedLIS.App.Services.LabAdminService.GetEntriesAsync(actorId, saved.PatientId)).Single(entry => entry.EntryId == saved.EntryId);
        foreach (var entry in new[] { detail, listed, queried })
        {
            Equal(sex, entry.Sex, "Loaded sex is unchanged");
            Equal(status, Get<string>(entry, "PregnancyStatus"), "Detail, list and searched-entry pregnancy round-trip");
        }
    }

    private static async Task IdentifierTestsAsync(TestRunner runner)
    {
        // Fixed keys keep these expectations stable for every run; the deployed key comes from the database key file.
        static byte[] TestIdKey(byte fill) => Enumerable.Repeat(fill, 32).ToArray();
        var key = TestIdKey(0xA1);
        var otherKey = TestIdKey(0x5C);
        const string Code = "LABCLCH";
        string Scramble(long counter) => MRHUMedLIS.App.Services.PatientIdentifier.Scramble(Code, counter, key);
        long Unscramble(string segment) => MRHUMedLIS.App.Services.PatientIdentifier.Unscramble(Code, segment, key);
        string Format(string code, long serial) => MRHUMedLIS.App.Services.PatientIdentifier.Format(code, serial, key);

        await runner.RunAsync("API: Patient ID segment is scrambled Base36 and repeats only with the same key", () =>
        {
            var first = Scramble(1);
            Equal(6, first.Length, "A normal serial still yields a six-character segment.");
            Check(System.Text.RegularExpressions.Regex.IsMatch(first, "^[0-9A-Z]{6}$"), $"Segment '{first}' must be uppercase Base36.");
            Equal(first, Scramble(1), "The same serial and key always read the same identifier.");
            Check(first != "000001", "The serial is scrambled, not written as a plain counter.");
            var sequential = new HashSet<char>("0123456789");
            Check(Enumerable.Range(1, 20).Select(serial => Scramble(serial)).Any(segment => segment.Any(character => !sequential.Contains(character))),
                "Consecutive serials must not read as six digits.");
        });
        await runner.RunAsync("API: scrambled segments use the whole Base36 alphabet and stay unique per serial", () =>
        {
            var seen = new HashSet<char>();
            var issued = new HashSet<string>(StringComparer.Ordinal);
            for (var counter = 1L; counter <= 50_000; counter++)
            {
                var segment = Scramble(counter);
                foreach (var character in segment) seen.Add(character);
                Check(issued.Add(segment), $"Serial {counter} reissued the segment '{segment}'.");
                Equal(counter, Unscramble(segment), $"Segment '{segment}' must decode back to serial {counter}.");
            }
            Equal(36, seen.Count, "Every Base36 character is reachable.");
            foreach (var ambiguous in new[] { 'I', 'L', 'O', 'U' })
                Check(seen.Contains(ambiguous), $"Base36 must be able to emit '{ambiguous}'.");
        });
        await runner.RunAsync("API: consecutive serials differ in every character position", () =>
        {
            var segments = Enumerable.Range(1, 500).Select(serial => Scramble(serial)).ToArray();
            for (var position = 0; position < 6; position++)
            {
                var distinct = segments.Select(segment => segment[position]).ToHashSet();
                Check(distinct.Count >= 20, $"Character position {position + 1} varies over only {distinct.Count} symbols across 500 consecutive serials.");
            }
            var adjacent = Enumerable.Range(1, 499).Count(index => segments[index][..3] == segments[index - 1][..3]);
            Equal(0, adjacent, "The three leading characters must change between consecutive serials.");
        });
        await runner.RunAsync("API: two forms on the same serial never share a trailing segment", () =>
        {
            var codes = Categories.Select(category => category.Code).ToArray();
            Check(codes.Length >= 10, $"The laboratory code fixture must cover every form, found {codes.Length}.");
            foreach (var serial in new[] { 1L, 2L, 3L, 4L, 5L, 42L, 1_000L })
            {
                var segments = codes.Select(code => MRHUMedLIS.App.Services.PatientIdentifier.Scramble(code, serial, key)).ToArray();
                Equal(segments.Distinct(StringComparer.Ordinal).Count(), segments.Length,
                    $"Serial {serial} reused a segment across forms: {string.Join(", ", segments)}");
                foreach (var code in codes)
                    Equal(serial, MRHUMedLIS.App.Services.PatientIdentifier.Unscramble(code,
                        MRHUMedLIS.App.Services.PatientIdentifier.Scramble(code, serial, key), key),
                        $"Form {code} must decode its own segment for serial {serial}.");
            }
        });
        await runner.RunAsync("API: Patient ID segments depend on the workstation key", () =>
        {
            var shared = Enumerable.Range(1, 200).Count(serial =>
                MRHUMedLIS.App.Services.PatientIdentifier.Scramble(Code, serial, otherKey) == Scramble(serial));
            Equal(0, shared, "A different key must not read the same segments for the first two hundred serials.");
            foreach (var serial in new[] { 1L, 7L, 4_821L })
                Check(!string.Equals(Scramble(serial), SequentialSegment(serial), StringComparison.Ordinal),
                    $"Serial {serial} must not keep its sequential Crockford spelling.");
        });
        await runner.RunAsync("API: Patient ID segment widens past six characters without truncation", () =>
        {
            var capacity = 1L;
            for (var digit = 0; digit < 6; digit++) capacity *= 36;
            Equal(6, Scramble(capacity).Length, "The last six-character serial keeps six characters.");
            Equal(7, Scramble(capacity + 1).Length, "One past six-character capacity widens to seven characters.");
            Equal(7, Scramble(4_000_000_000L).Length, "Four billion serials still need seven characters.");
            foreach (var counter in new[] { capacity, capacity + 1, 4_000_000_000L })
                Equal(counter, Unscramble(Scramble(counter)), $"Wide serial {counter} must decode back exactly.");
            foreach (var counter in new[] { 0L, -1L })
            {
                var rejected = false;
                try { _ = Scramble(counter); }
                catch (ArgumentOutOfRangeException) { rejected = true; }
                Check(rejected, $"Serial {counter} must be rejected because form serials start at one.");
            }
        });
        await runner.RunAsync("API: Patient ID is MRHU-<form code>-<scrambled serial>", () =>
        {
            var identifier = Format("LABSTOE", 1);
            Check(identifier.StartsWith("MRHU-LABSTOE-", StringComparison.Ordinal), $"Stool form identifier '{identifier}' keeps the organization and form segments.");
            Equal(3, identifier.Split('-').Length, "One scrambled segment replaces the old request-number and serial pair.");
            Equal(3, Format("LABGRAM", 1).Split('-').Length, "Gram stain identifier has three dash-separated segments.");
            foreach (var shortKey in new[] { Array.Empty<byte>(), new byte[8] })
            {
                var refused = false;
                try { _ = MRHUMedLIS.App.Services.PatientIdentifier.Format("LABCLCH", 1, shortKey); }
                catch (ArgumentException) { refused = true; }
                Check(refused, $"A {shortKey.Length}-byte key is too short to scramble identifiers.");
            }
        });
        await runner.RunAsync("API: scrambled identifiers cannot collide with previously issued identifiers", () =>
        {
            // Released rows keep MRHU-<form>-<request number>-<serial>; today's test rows keep a sequential Base32 spelling.
            var legacy = new[] { "MRHU-LABCLCH-00001-00001", "MRHU-LABCLCH-100000-100000", "MRHU-LABSTOE-00042-00042" };
            var sequential = new[] { "MRHU-LABCLCH-000001", "MRHU-LABGRAM-1Z2A32", "MRHU-LABSTOE-000042" };
            foreach (var serial in new[] { 1L, 42L, 99_999L, 100_000L, 4_000_000_000L })
            {
                var candidate = Format("LABCLCH", serial);
                Check(!legacy.Contains(candidate) && !sequential.Contains(candidate), $"Serial {serial} must not reproduce an issued identifier.");
            }
            Check(Format("LABCLCH", 1).Split('-').Length < legacy.Min(id => id.Split('-').Length),
                "The dash count keeps the legacy layout apart from both current layouts.");
        });
    }

    private static async Task<IReadOnlyList<string>> PreviewManyAsync(string[] codes, int userId)
    {
        var method = RequireType(ServiceName).GetMethod("GetNextPatientIdsAsync",
            BindingFlags.Public | BindingFlags.Static, [typeof(IReadOnlyList<string>), typeof(int)])
            ?? throw new TestFailure($"Feature absent: {ServiceName}.GetNextPatientIdsAsync(IReadOnlyList<string>, int).");
        var value = method.Invoke(null, [codes, userId]);
        Check(value is Task<IReadOnlyList<string>>, "GetNextPatientIdsAsync must return a non-null task of previews.");
        return await (Task<IReadOnlyList<string>>)value!;
    }

    private static async Task<string> PreviewAsync(string code, int userId)
    {
        // Expected value is computed from the database: highest saved form serial for the code + 1, then scrambled.
        string expected;
        using (var connection = new SqliteConnection(LaboratoryConnectionString()))
        {
            await connection.OpenAsync();
            expected = ExpectedPatientId(code, await MaxSerialAsync(connection, code) + 1);
        }
        var value = RequirePreview().Invoke(null, [code, userId]);
        Check(value is Task<string>, "GetNextPatientIdAsync must return a non-null Task<string>.");
        var preview = await (Task<string>)value!;
        Check(!string.IsNullOrWhiteSpace(preview), "Tentative PatientId preview must not be blank.");
        Equal(expected, preview, "Tentative preview is the next shared form serial scrambled into Base36");
        return preview;
    }

    // Deliberately independent of PatientIdentifier: the sequential Crockford spelling issued before this change,
    // used only to prove a scrambled segment is a different string rather than a restatement of the encoder.
    private static string SequentialSegment(long serial)
    {
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        Check(serial > 0, "Fixture serials must be positive.");
        var digits = new List<char>();
        var remaining = serial;
        while (remaining > 0)
        {
            digits.Add(alphabet[(int)(remaining % 32)]);
            remaining /= 32;
        }
        while (digits.Count < 6) digits.Add('0');
        digits.Reverse();
        return new string(digits.ToArray());
    }

    private static string ExpectedSegment(string code, long serial) =>
        MRHUMedLIS.App.Services.PatientIdentifier.Scramble(code, serial, MRHUMedLIS.App.Services.AppConfig.PatientIdKey);

    private static string ExpectedPatientId(string code, long serial) => $"MRHU-{code}-{ExpectedSegment(code, serial)}";

    // Verified by decoding the stored segment with the workstation key, so the check does not merely restate the encoder.
    private static void AssertNumberedId(string patientId, long serial)
    {
        var segments = patientId.Split('-');
        Equal(3, segments.Length, $"PatientId '{patientId}' must be MRHU-<form>-<segment> with no undocumented prefix.");
        var decoded = MRHUMedLIS.App.Services.PatientIdentifier.Unscramble(segments[1], segments[^1], MRHUMedLIS.App.Services.AppConfig.PatientIdKey);
        Equal(serial, decoded, $"PatientId '{patientId}' must carry serial {serial} in its scrambled Base36 segment.");
    }

    private static async Task IntegrationAsync(TestRunner runner)
    {
        _ = RequireCreate();
        _ = RequirePreview();
        using var connection = new SqliteConnection(LaboratoryConnectionString());
        await connection.OpenAsync();
        var users = new List<(int Id, string Username)>();
        try
        {
            using (var prerequisites = new SqliteCommand("""
                SELECT CASE WHEN
                    (SELECT COUNT(*) FROM sqlite_master WHERE type='table'
                        AND name IN ('laboratoryrequest','LaboratoryRequestSerial','LaboratoryRequestResult','Users','Roles'))=5
                    AND (SELECT COUNT(*) FROM pragma_table_info('laboratoryrequest')
                        WHERE name IN ('LaboratoryCode','FirstName','MiddleName','LastName','Suffix','SerialNumber'))=6
                    THEN 1 ELSE 0 END;
                """, connection))
                Equal(1, Convert.ToInt32(await prerequisites.ExecuteScalarAsync()),
                    "Integration requires automatic SQLite schema/seed initialization before fixture creation.");
            var technicianRole = await RoleIdAsync(connection, "Medical Laboratory Scientist(MLS)/Medical Technologist(MT)");
            var adminRole = await RoleIdAsync(connection, "Laboratory Administrator");

            await runner.RunAsync("Integration: login role lookup includes Superuser", async () =>
            {
                var roles = await MRHUMedLIS.App.Services.DatabaseService.GetRolesAsync();
                Check(roles.Any(role => role.Name == "Superuser"), "Login must resolve the dedicated Superuser role.");
            });
            await runner.RunAsync("Integration: public registration exposes only roles requiring approval", async () =>
            {
                var method = typeof(MRHUMedLIS.App.Services.DatabaseService).GetMethod("GetRegistrationRolesAsync", Type.EmptyTypes);
                Check(method is not null, "Registration needs a role lookup excluding privileged roles.");
                var task = method!.Invoke(null, null) as Task<List<MRHUMedLIS.App.Models.Role>>;
                Check(task is not null, "Registration role lookup must return Task<List<Role>>.");
                var roles = await task!;
                var names = roles.Select(role => role.Name).OrderBy(name => name).ToArray();
                Check(new[] { "Laboratory Administrator", "Medical Laboratory Scientist(MLS)/Medical Technologist(MT)" }.SequenceEqual(names),
                    "Only regular roles are offered for registration.");
            });
            foreach (var roleName in new[] { "Medical Laboratory Scientist(MLS)/Medical Technologist(MT)", "Laboratory Administrator", "Superuser" })
                await runner.RunAsync($"Integration: public account creation {(roleName == "Superuser" ? "rejects" : "accepts")} {roleName}", async () =>
                {
                    var roleId = await RoleIdAsync(connection, roleName);
                    var username = "labtest_signup_" + Guid.NewGuid().ToString("N")[..20];
                    var user = new MRHUMedLIS.App.Models.User
                    {
                        Username = username, FirstName = "Registration", LastName = "Test",
                        EmailAddress = username + "@example.invalid", PasswordHash = PasswordHash, RoleId = roleId
                    };
                    async Task RegisterAsync()
                    {
                        var id = await MRHUMedLIS.App.Services.DatabaseService.CreateUserAsync(user);
                        Check(id > 0, "Registration must return the inserted account ID.");
                        users.Add((id, username));
                        var saved = await MRHUMedLIS.App.Services.DatabaseService.GetUserByUsernameAsync(username);
                        Check(saved is not null, "Registered account must be retrievable.");
                        Equal(id, saved!.Id, "Registered account ID");
                        Equal(roleId, saved.RoleId, "Registered account role");
                        Equal(PasswordHash, saved.PasswordHash, "Registration stores the supplied password hash unchanged");
                    }
                    if (roleName == "Superuser")
                    {
                        await ExpectExceptionAsync<InvalidOperationException>(RegisterAsync, "Privileged role cannot be self-registered");
                        Check(await MRHUMedLIS.App.Services.DatabaseService.GetUserByUsernameAsync(username) is null,
                            "Rejected privileged registration must create no user.");
                    }
                    else await RegisterAsync();
                });
            foreach (var (code, laboratoryName) in Categories)
                await runner.RunAsync($"Integration: Superuser can preview, create and retry {code} with the Laboratory Request Number in the ID", async () =>
                {
                    var roleId = await RoleIdAsync(connection, "Superuser");
                    var userId = await CreateUserAsync(connection, "super_" + code, roleId, users);
                    var baseSerial = await MaxSerialAsync(connection, code);
                    var preview = await PreviewAsync(code, userId);
                    AssertNumberedId(preview, baseSerial + 1);
                    Equal(baseSerial, await MaxSerialAsync(connection, code), "Superuser preview does not consume a serial");
                    var request = ValidRequest(userId, code);
                    var saved = await CreateAsync(request);
                    Equal(baseSerial + 1, saved.SerialNumber, "Superuser continues the shared form serial");
                    Equal(preview, saved.PatientId, "Uncontended preview agrees with the saved ID");
                    var expectedDetails = $"{Get<string>(request, "PatientName")} • {laboratoryName} • {Get<string>(request, "Specimen")}";
                    var audits = await ReadRowsAsync(connection,
                        "SELECT Action, EntryId, Details FROM ActivityLog WHERE EntryId=@id AND Action='Laboratory entry created';",
                        ("@id", saved.EntryId));
                    Equal(1, audits.Count, "Laboratory creation is audited exactly once");
                    Equal(saved.EntryId, audits[0]!["EntryId"]!.GetValue<int>(), "Creation audit retains its entry linkage");
                    Equal(expectedDetails, audits[0]!["Details"]!.GetValue<string>(), "Creation audit identifies patient, request and specimen");
                    var activity = new MRHUMedLIS.App.Models.ActivityLogEntry
                    {
                        Action = "Laboratory entry created", EntryId = saved.EntryId, Details = expectedDetails
                    };
                    Equal($"Laboratory entry created  •  {expectedDetails}", activity.ActionText, "Creation text replaces the entry number");
                    Equal(string.Empty, activity.DetailsText, "Creation details are not repeated in the next column");
                    var listed = (await MRHUMedLIS.App.Services.AuditService.GetEntriesAsync(userId))
                        .Single(entry => entry.EntryId == saved.EntryId && entry.Action == "Laboratory entry created");
                    Equal(expectedDetails, listed.Details, "Activity query returns the stored creation description");
                    using (var legacy = new SqliteCommand(
                        "UPDATE ActivityLog SET Details='' WHERE EntryId=@id AND Action='Laboratory entry created';", connection))
                    {
                        legacy.Parameters.AddWithValue("@id", saved.EntryId);
                        await legacy.ExecuteNonQueryAsync();
                    }
                    var historical = (await MRHUMedLIS.App.Services.AuditService.GetEntriesAsync(userId))
                        .Single(entry => entry.EntryId == saved.EntryId && entry.Action == "Laboratory entry created");
                    Equal(expectedDetails, historical.Details, "Historical creation rows derive their description from the linked request");
                    Equal($"Laboratory entry created  •  {expectedDetails}", historical.ActionText, "Historical rows no longer need the entry-number label");
                    using (var restore = new SqliteCommand(
                        "UPDATE ActivityLog SET Details=@details WHERE EntryId=@id AND Action='Laboratory entry created';", connection))
                    {
                        restore.Parameters.AddWithValue("@id", saved.EntryId);
                        restore.Parameters.AddWithValue("@details", expectedDetails);
                        await restore.ExecuteNonQueryAsync();
                    }
                    Equal(saved, await CreateAsync(request), "Superuser retries remain idempotent");
                    Equal(1, await RequestCountAsync(connection, userId), "Superuser retry creates no duplicate");
                    AssertNumberedId(await PreviewAsync(code, userId), baseSerial + 2);
                });
            await runner.RunAsync("Integration: Superuser still cannot save invalid result data", async () =>
            {
                var roleId = await RoleIdAsync(connection, "Superuser");
                var userId = await CreateUserAsync(connection, "super_invalid", roleId, users);
                var baseSerial = await MaxSerialAsync(connection, "LABCLCH");
                var request = ValidRequest(userId);
                Rows(request).Add(NewRow("Invalid limits", "", "", "10", "1"));
                await ExpectExceptionAsync<ArgumentException>(async () => { _ = await CreateAsync(request); }, "Superuser invalid result");
                Equal(0, await RequestCountAsync(connection, userId), "Invalid superuser data creates no request");
                Equal(baseSerial, await MaxSerialAsync(connection, "LABCLCH"), "Invalid superuser data consumes no serial");
            });
            await runner.RunAsync("Integration: approved MLS role can create laboratory requests", async () =>
            {
                var userId = await CreateUserAsync(connection, "mls_allowed", technicianRole, users);
                var baseSerial = await MaxSerialAsync(connection, "LABCLCH");
                var preview = await PreviewAsync("LABCLCH", userId);
                var saved = await CreateAsync(ValidRequest(userId));
                Equal(baseSerial + 1, saved.SerialNumber, "MLS continues the shared form serial");
                Equal(preview, saved.PatientId, "MLS saved ID matches the uncontended preview");
            });
            foreach (var status in new[] { "Pending", "Inactive" })
                await runner.RunAsync($"Integration: {status} MLS cannot preview or submit", async () =>
                {
                    var userId = await CreateUserAsync(connection, "mls_" + status, technicianRole, users);
                    using var update = new SqliteCommand("UPDATE Users SET AccountStatus=@status WHERE Id=@id;", connection);
                    update.Parameters.Add("@status", SqliteType.Text).Value = status;
                    update.Parameters.Add("@id", SqliteType.Integer).Value = userId;
                    await update.ExecuteNonQueryAsync();
                    var baseSerial = await MaxSerialAsync(connection, "LABCLCH");
                    await ExpectExceptionAsync<InvalidOperationException>(async () => { _ = await CreateAsync(ValidRequest(userId)); }, "Unapproved MLS create");
                    await ExpectExceptionAsync<InvalidOperationException>(async () => { _ = await PreviewAsync("LABCLCH", userId); }, "Unapproved MLS preview");
                    Equal(0, await RequestCountAsync(connection, userId), "Rejected request creates no record");
                    Equal(baseSerial, await MaxSerialAsync(connection, "LABCLCH"), "Rejected request consumes no serial");
                });

            await PregnancyIntegrationAsync(runner, connection, technicianRole, users);
            await runner.RunAsync("Integration: same submission and payload retries return the original saved request without consuming serials", async () =>
            {
                var userId = await CreateUserAsync(connection, "retry", technicianRole, users);
                var baseSerial = await MaxSerialAsync(connection, "LABCLCH");
                var request = ValidRequest(userId);
                var token = Get<Guid>(request, "SubmissionId");
                var saved = await CreateAsync(request);
                Equal(baseSerial + 1, saved.SerialNumber, "First submission serial");
                var before = await SubmissionStateAsync(connection, userId);
                for (var i = 0; i < 5; i++)
                {
                    // Both the original object and reconstructed identical payloads must be idempotent.
                    var retry = i == 0 ? request : ValidRequest(userId);
                    Set(retry, "SubmissionId", token);
                    Equal(saved, await CreateAsync(retry), "Retry returns identical EntryId, PatientId and SerialNumber");
                    Equal(before, await SubmissionStateAsync(connection, userId), "Retry changes no stored parent, child or series values");
                }
                Equal(1, await RequestCountAsync(connection, userId), "Retries persist exactly one parent");
                Equal(1, await ChildCountAsync(connection, userId), "Retries persist exactly one child");
                Equal(baseSerial + 1, await MaxSerialAsync(connection, "LABCLCH"), "Retries never advance the series");
                await AssertStoredSubmissionAsync(connection, token, userId, saved);
                AssertNumberedId(await PreviewAsync("LABCLCH", userId), baseSerial + 2);
                var next = await CreateAsync(ValidRequest(userId));
                Equal(baseSerial + 2, next.SerialNumber, "Distinct submission uses the next serial");
                await AssertStoredSeriesAsync(connection, userId, "LABCLCH", [saved, next]);
            });
            await runner.RunAsync("Integration: five concurrent first-use submissions with one token return one identical saved request", async () =>
            {
                const int count = 5;
                var userId = await CreateUserAsync(connection, "concurrent_token", technicianRole, users);
                var baseSerial = await MaxSerialAsync(connection, "LABCLCH");
                var token = Guid.NewGuid();
                var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var tasks = Enumerable.Range(0, count).Select(async _ =>
                {
                    var request = ValidRequest(userId);
                    Set(request, "SubmissionId", token);
                    AssertValid(request);
                    await gate.Task;
                    return await CreateAsync(request);
                }).ToArray();
                gate.SetResult(true);
                var saved = await Task.WhenAll(tasks); // Drain every write before the existing finally cleans up.
                var first = saved[0];
                Equal(baseSerial + 1, first.SerialNumber, "Concurrent token allocates only the next serial");
                foreach (var result in saved)
                    Equal(first, result, "All five callers get identical EntryId, PatientId and SerialNumber");
                Equal(1, await RequestCountAsync(connection, userId), "Concurrent token inserts one parent");
                Equal(1, await ChildCountAsync(connection, userId), "Concurrent token inserts one child");
                Equal(baseSerial + 1, await MaxSerialAsync(connection, "LABCLCH"), "Concurrent retries advance the series only once");
                await AssertStoredSubmissionAsync(connection, token, userId, first);
                var before = await SubmissionStateAsync(connection, userId);
                var retry = ValidRequest(userId);
                Set(retry, "SubmissionId", token);
                Equal(first, await CreateAsync(retry), "Retry after concurrent first use returns the same saved request");
                Equal(before, await SubmissionStateAsync(connection, userId), "Post-concurrency retry changes no rows or serial");
                var next = await CreateAsync(ValidRequest(userId));
                Equal(baseSerial + 2, next.SerialNumber, "Concurrent retries consume no extra serials");
                await AssertStoredSeriesAsync(connection, userId, "LABCLCH", [first, next]);
            });
            foreach (var field in new[] { "Test", "FirstName", "MiddleName", "LastName", "Suffix" })
                await runner.RunAsync($"Integration: reused submission token with edited {field} is rejected without changing rows or serial", async () =>
                {
                    var userId = await CreateUserAsync(connection, "payload_" + field, technicianRole, users);
                    var original = ValidRequest(userId);
                    var token = Get<Guid>(original, "SubmissionId");
                    var saved = await CreateAsync(original);
                    var before = await SubmissionStateAsync(connection, userId);
                    var edited = ValidRequest(userId);
                    Set(edited, "SubmissionId", token);
                    if (field == "Test") Set(Rows(edited)[0]!, field, "Edited glucose");
                    else Set(edited, field, "Edited");
                    AssertValid(edited); // Valid edited payload, not a local validation rejection.
                    await ExpectExceptionAsync<InvalidOperationException>(async () => { _ = await CreateAsync(edited); }, "Submission token reused with edited " + field);
                    Equal(before, await SubmissionStateAsync(connection, userId), "Payload mismatch preserves every stored parent/child/serial value");
                    Equal(saved, await CreateAsync(original), "Rejected edit leaves the original token retryable");
                    Equal(before, await SubmissionStateAsync(connection, userId), "Original retry after rejection changes no rows or serial");
                    await AssertStoredSubmissionAsync(connection, token, userId, saved);
                    var next = await CreateAsync(ValidRequest(userId));
                    Equal(saved.SerialNumber + 1, next.SerialNumber, "Rejected payload mismatch consumes no number");
                    await AssertStoredSeriesAsync(connection, userId, "LABCLCH", [saved, next]);
                });
            await runner.RunAsync("Integration: another recorded technician cannot reuse a submission token or change either user's rows or serial", async () =>
            {
                var ownerId = await CreateUserAsync(connection, "token_owner", technicianRole, users);
                var otherId = await CreateUserAsync(connection, "token_other", technicianRole, users);
                var original = ValidRequest(ownerId);
                var token = Get<Guid>(original, "SubmissionId");
                var saved = await CreateAsync(original);
                var ownerBefore = await SubmissionStateAsync(connection, ownerId);
                var otherBefore = await SubmissionStateAsync(connection, otherId);
                var otherRequest = ValidRequest(otherId);
                Set(otherRequest, "SubmissionId", token);
                AssertValid(otherRequest); // Both creators are real technicians; only the token ownership differs.
                await ExpectExceptionAsync<InvalidOperationException>(async () => { _ = await CreateAsync(otherRequest); }, "Another technician reuses the submission token");
                Equal(ownerBefore, await SubmissionStateAsync(connection, ownerId), "Creator mismatch preserves the owner's rows and serial");
                Equal(otherBefore, await SubmissionStateAsync(connection, otherId), "Creator mismatch allocates nothing for the other technician");
                Equal(saved, await CreateAsync(original), "The owner can still retry the original submission");
                Equal(ownerBefore, await SubmissionStateAsync(connection, ownerId), "Owner retry changes no rows or serial");
                await AssertStoredSubmissionAsync(connection, token, ownerId, saved);
                var otherSaved = await CreateAsync(ValidRequest(otherId));
                Equal(saved.SerialNumber + 1, otherSaved.SerialNumber, "Rejected foreign token consumes no number from the shared form series");
                var ownerNext = await CreateAsync(ValidRequest(ownerId));
                Equal(saved.SerialNumber + 2, ownerNext.SerialNumber, "Both technicians continue one shared form series");
                await AssertStoredSeriesAsync(connection, ownerId, "LABCLCH", [saved, ownerNext]);
                await AssertStoredSeriesAsync(connection, otherId, "LABCLCH", [otherSaved]);
            });
            await runner.RunAsync("Integration: a legacy unnumbered PatientId collision skips that serial and preserves global PatientId uniqueness", async () =>
            {
                var userId = await CreateUserAsync(connection, "legacy_collision", technicianRole, users);
                var baseSerial = await MaxSerialAsync(connection, "LABCLCH");
                string legacyId;
                int legacyEntryId;
                // Supply only the original required fields; migrated numbering/name/token columns are omitted.
                using (var insert = new SqliteCommand("""
                    INSERT INTO laboratoryrequest
                        (PatientId, PatientName, PatientAddress, DateOfBirth, Sex, CivilStatus,
                         PhysicianId, DateTimeReceived, DateTimeReleased, Specimen, CreatedByUserId)
                    VALUES (@patientId, 'Legacy Collision Patient', 'Legacy test address', '1987-06-23',
                            'Female', 'Married', 'MD-LEGACY', '2024-04-15T09:15:00',
                            '2024-04-15T13:45:00', 'Legacy specimen', @userId) RETURNING EntryId;
                    """, connection))
                {
                    insert.Parameters.Add("@patientId", SqliteType.Text).Value = "LABTEST-LEGACY-" + Guid.NewGuid().ToString("N");
                    insert.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
                    var value = await insert.ExecuteScalarAsync();
                    Check(value is long && Convert.ToInt64(value) > 0, "Isolated legacy request must be inserted successfully.");
                    legacyEntryId = Convert.ToInt32(value);
                }
                // The legacy row manually holds exactly the ID the next request would otherwise receive.
                legacyId = ExpectedPatientId("LABCLCH", baseSerial + 1);
                using (var occupy = new SqliteCommand("UPDATE laboratoryrequest SET PatientId = @patientId WHERE EntryId = @entryId AND CreatedByUserId = @userId;", connection))
                {
                    occupy.Parameters.Add("@patientId", SqliteType.Text).Value = legacyId;
                    occupy.Parameters.Add("@entryId", SqliteType.Integer).Value = legacyEntryId;
                    occupy.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
                    Equal(1, await occupy.ExecuteNonQueryAsync(), "Only the isolated legacy row is updated");
                }
                Equal(baseSerial, await MaxSerialAsync(connection, "LABCLCH"), "Legacy insert does not seed the numbered series");
                var saved = await CreateAsync(ValidRequest(userId));
                Equal(legacyEntryId + 1, saved.EntryId, "Collision precondition: new request receives the next Laboratory Request Number");
                Equal(baseSerial + 2, saved.SerialNumber, "New request skips the globally occupied legacy serial");
                Equal(ExpectedPatientId("LABCLCH", baseSerial + 2), saved.PatientId, "Exact collision-skipping PatientId");
                Equal(baseSerial + 2, await MaxSerialAsync(connection, "LABCLCH"), "Series records the collision-skipping serial");
                Equal(2, await RequestCountAsync(connection, userId), "Legacy and new request both remain");
                Equal(1, await ChildCountAsync(connection, userId), "Only the new request has a result row");
                await AssertStoredSeriesAsync(connection, userId, "LABCLCH", [saved]);
                using (var legacy = new SqliteCommand("""
                    SELECT PatientId, PatientName, LaboratoryCode, SerialNumber
                    FROM laboratoryrequest WHERE EntryId = @entryId AND CreatedByUserId = @userId;
                    """, connection))
                {
                    legacy.Parameters.Add("@entryId", SqliteType.Integer).Value = legacyEntryId;
                    legacy.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
                    using var reader = await legacy.ExecuteReaderAsync();
                    Check(await reader.ReadAsync(), "Legacy collision row must not be deleted or overwritten.");
                    Equal(legacyId, reader.GetString(0), "Legacy manually assigned PatientId remains intact");
                    Equal("Legacy Collision Patient", reader.GetString(1), "Legacy patient remains intact");
                    Check(reader.IsDBNull(2) && reader.IsDBNull(3), "Legacy LaboratoryCode and SerialNumber must remain NULL.");
                    Check(!await reader.ReadAsync(), "Legacy EntryId identifies one row.");
                }
                using var duplicates = new SqliteCommand("""
                    SELECT COUNT(*) FROM (
                        SELECT PatientId FROM laboratoryrequest
                        GROUP BY PatientId HAVING COUNT(*) > 1
                    ) AS duplicates;
                    """, connection);
                Equal(0, Convert.ToInt32(await duplicates.ExecuteScalarAsync()), "PatientId is unique globally, including unnumbered legacy rows");
            });

            await runner.RunAsync("Integration: result child FK has ON DELETE CASCADE", async () =>
            {
                using var command = new SqliteCommand("""
                    SELECT COUNT(*) FROM pragma_foreign_key_list('LaboratoryRequestResult')
                    WHERE "table"='laboratoryrequest' AND "from"='EntryId' AND "to"='EntryId' AND on_delete='CASCADE';
                    """, connection);
                Check(Convert.ToInt32(await command.ExecuteScalarAsync()) > 0, "Result child FK must declare ON DELETE CASCADE.");
                using var enabled = new SqliteCommand("PRAGMA foreign_keys;", connection);
                Equal(1, Convert.ToInt32(await enabled.ExecuteScalarAsync()), "Result child FK enforcement is enabled");
            });
            await runner.RunAsync("Integration: repeated tentative previews never consume serials", async () =>
            {
                var userId = await CreateUserAsync(connection, "preview", technicianRole, users);
                var baseSerial = await MaxSerialAsync(connection, "LABCLCH");
                var first = await PreviewAsync("LABCLCH", userId);
                AssertNumberedId(first, baseSerial + 1);
                Equal(first, await PreviewAsync("LABCLCH", userId), "Unreserved repeat preview");
                Equal(first, await PreviewAsync("LABCLCH", userId), "Third unreserved preview");
                Equal(baseSerial, await MaxSerialAsync(connection, "LABCLCH"), "Previews do not allocate a serial");
                Equal(0, await RequestCountAsync(connection, userId), "Previews do not insert requests");
                var saved = await CreateAsync(ValidRequest(userId));
                Equal(baseSerial + 1, saved.SerialNumber, "First actual serial after previews");
                Equal(first, saved.PatientId, "Uncontended preview agrees with first actual ID");
                var second = await PreviewAsync("LABCLCH", userId);
                AssertNumberedId(second, baseSerial + 2);
                Equal(second, await PreviewAsync("LABCLCH", userId), "Second serial remains tentative");
                Equal(baseSerial + 1, await MaxSerialAsync(connection, "LABCLCH"), "Preview after saving does not advance sequence");
                Equal(1, await RequestCountAsync(connection, userId), "Preview after saving adds no request");
                await AssertStoredSeriesAsync(connection, userId, "LABCLCH", [saved]);
            });
            await runner.RunAsync("Integration: split names, all metadata and edited/deleted/reordered rows persist", async () =>
            {
                var userId = await CreateUserAsync(connection, "metadata", technicianRole, users);
                var baseSerial = await MaxSerialAsync(connection, "LABHEMA");
                var request = ValidRequest(userId, "LABHEMA");
                Set(request, "FirstName", "Ana Luisa");
                Set(request, "MiddleName", "Beatriz");
                Set(request, "LastName", "de la Cruz");
                Set(request, "Suffix", "iii");
                Set(request, "PatientAddress", "17 O'Connell Road, Quezon City");
                Set(request, "DateOfBirth", new DateTime(1991, 2, 3));
                Set(request, "Sex", "Male");
                Set(request, "CivilStatus", "Separated");
                Set(request, "PhysicianId", "MD-EDIT-09");
                Set(request, "DateTimeReceived", new DateTime(2022, 8, 9, 7, 12, 34));
                Set(request, "Specimen", "Edited whole blood (EDTA); patient's specimen");
                var edited = NewRow("Original test");
                var deleted = NewRow("DELETE-ME", "Must not persist");
                var pending = NewRow("Pending test");
                var qualitative = NewRow("Qualitative test", "Trace", "Negative", "1", "3");
                var rows = NewRows(edited, deleted, pending);
                rows.Remove(deleted);
                rows.Remove(pending);
                rows.Insert(0, pending);
                rows.Add(qualitative);
                Set(edited, "Test", "Edited glucose");
                Set(edited, "Result", " 4.50 ");
                Set(edited, "ReferenceRange", "User-entered reference: 1.25 to 9.75");
                Set(edited, "LowerLimit", "1.25");
                Set(edited, "UpperLimit", "9.75");
                Set(request, "Results", rows);
                AssertValid(request);
                var saved = await CreateAsync(request);
                Equal(baseSerial + 1, saved.SerialNumber, "Metadata request continues the shared form serial");
                using (var command = new SqliteCommand("""
                    SELECT EntryId, PatientId, PatientName, FirstName, MiddleName, LastName, Suffix,
                           LaboratoryCode, SerialNumber, PatientAddress, DateOfBirth, Sex, CivilStatus,
                           PhysicianId, DateTimeReceived, DateTimeReleased, Specimen, CreatedByUserId
                    FROM laboratoryrequest WHERE EntryId = @entryId;
                    """, connection))
                {
                    command.Parameters.Add("@entryId", SqliteType.Integer).Value = saved.EntryId;
                    using var reader = await command.ExecuteReaderAsync();
                    Check(await reader.ReadAsync(), "Saved metadata request was not found.");
                    // Independent expected literals: never use the model as the persistence oracle. New requests are not yet released.
                    object[] expected =
                    [
                        saved.EntryId, saved.PatientId, "Ana Luisa Beatriz De La Cruz III", "Ana Luisa", "Beatriz", "De La Cruz", "III",
                        "LABHEMA", baseSerial + 1, "17 O'Connell Road, Quezon City", new DateTime(1991, 2, 3), "Male", "Separated",
                        "MD-EDIT-09", new DateTime(2022, 8, 9, 7, 12, 34), DBNull.Value,
                        "Edited whole blood (EDTA); patient's specimen", userId
                    ];
                    for (var i = 0; i < expected.Length; i++)
                    {
                        object stored = expected[i] switch
                        {
                            int _ => reader.GetInt32(i),
                            long _ => reader.GetInt64(i),
                            DateTime _ => reader.GetDateTime(i),
                            _ => reader.GetValue(i)
                        };
                        Equal(expected[i], stored, "Stored " + reader.GetName(i));
                    }
                    Check(!await reader.ReadAsync(), "EntryId must identify exactly one parent request.");
                }
                using (var command = new SqliteCommand("""
                    SELECT RowNumber, Test, Result, ReferenceRange, LowerLimit, UpperLimit
                    FROM LaboratoryRequestResult WHERE EntryId = @entryId ORDER BY RowNumber;
                    """, connection))
                {
                    command.Parameters.Add("@entryId", SqliteType.Integer).Value = saved.EntryId;
                    using var reader = await command.ExecuteReaderAsync();
                    string[][] expectedRows =
                    [
                        ["Pending test", "", "", "", ""],
                        ["Edited glucose", " 4.50 ", "User-entered reference: 1.25 to 9.75", "1.25", "9.75"],
                        ["Qualitative test", "Trace", "Negative", "1", "3"]
                    ];
                    for (var i = 0; i < expectedRows.Length; i++)
                    {
                        Check(await reader.ReadAsync(), $"Missing child row {i + 1}.");
                        Equal(i + 1, reader.GetInt32(0), "Child RowNumber tracks current edited order");
                        for (var j = 0; j < RowStrings.Length; j++) Equal(expectedRows[i][j], reader.GetString(j + 1), "Stored child " + RowStrings[j]);
                    }
                    Check(!await reader.ReadAsync(), "Deleted draft row must not persist; exactly three rows expected.");
                }
                Equal(1, await RequestCountAsync(connection, userId), "Exactly one metadata parent inserted");
                Equal(3, await ChildCountAsync(connection, userId), "Exactly three current child rows inserted");
                await DeleteRequestAsync(connection, saved.EntryId, userId);
                Equal(0, await ChildCountForEntryAsync(connection, saved.EntryId), "Deleting an owned parent cascades to its child rows");
                Equal(baseSerial + 1, await MaxSerialAsync(connection, "LABHEMA"), "The issued serial survives deleting the newest entry");
                var afterDelete = await PreviewAsync("LABHEMA", userId);
                Check(!string.Equals(afterDelete, saved.PatientId, StringComparison.Ordinal),
                    "A reused serial still yields a new PatientId because the Laboratory Request Number is never reused.");
            });
            await runner.RunAsync("Integration: 12 concurrent creates for one form allocate unique sequential serials", async () =>
            {
                const int count = 12;
                var userId = await CreateUserAsync(connection, "concurrent", technicianRole, users);
                var baseSerial = await MaxSerialAsync(connection, "LABURIA");
                var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var tasks = Enumerable.Range(0, count).Select(async _ =>
                {
                    var request = ValidRequest(userId, "LABURIA");
                    AssertValid(request);
                    await gate.Task;
                    return await CreateAsync(request);
                }).ToArray();
                gate.SetResult(true);
                var saved = await Task.WhenAll(tasks); // Await all writes before scoped cleanup, even if one fails.
                Equal(count, saved.Select(s => s.EntryId).Distinct().Count(), "Unique concurrent EntryIds");
                Equal(count, saved.Select(s => s.PatientId).Distinct(StringComparer.Ordinal).Count(), "Unique concurrent PatientIds");
                Equal(string.Join(",", Enumerable.Range(1, count).Select(i => baseSerial + i)), string.Join(",", saved.Select(s => s.SerialNumber).Order()), "Gap-free concurrent serials");
                Equal(baseSerial + count, await MaxSerialAsync(connection, "LABURIA"), "Committed highest serial");
                Equal(count, await RequestCountAsync(connection, userId), "All concurrent parents persisted");
                Equal(count, await ChildCountAsync(connection, userId), "All concurrent children persisted");
                await AssertStoredSeriesAsync(connection, userId, "LABURIA", saved);
                AssertNumberedId(await PreviewAsync("LABURIA", userId), baseSerial + count + 1);
                Equal(baseSerial + count, await MaxSerialAsync(connection, "LABURIA"), "Concurrent series preview still does not consume");
            });
            await runner.RunAsync("Integration: one form counter is shared by all staff while forms stay independent", async () =>
            {
                var firstUser = await CreateUserAsync(connection, "pair_a", technicianRole, users);
                var secondUser = await CreateUserAsync(connection, "pair_b", technicianRole, users);
                var chemistry = await MaxSerialAsync(connection, "LABCLCH");
                var stool = await MaxSerialAsync(connection, "LABSTOE");
                var a1 = await CreateAsync(ValidRequest(firstUser, "LABCLCH"));
                var a2 = await CreateAsync(ValidRequest(firstUser, "LABCLCH"));
                var b1 = await CreateAsync(ValidRequest(firstUser, "LABSTOE"));
                var c1 = await CreateAsync(ValidRequest(secondUser, "LABCLCH"));
                var d1 = await CreateAsync(ValidRequest(secondUser, "LABSTOE"));
                Equal(string.Join(",", chemistry + 1, chemistry + 2, stool + 1, chemistry + 3, stool + 2),
                    string.Join(",", new[] { a1, a2, b1, c1, d1 }.Select(s => s.SerialNumber)), "Shared per-form serials");
                Equal(5, new[] { a1, a2, b1, c1, d1 }.Select(s => s.PatientId).Distinct(StringComparer.Ordinal).Count(), "Patient IDs are distinct");
                await AssertStoredSeriesAsync(connection, firstUser, "LABCLCH", [a1, a2]);
                await AssertStoredSeriesAsync(connection, firstUser, "LABSTOE", [b1]);
                await AssertStoredSeriesAsync(connection, secondUser, "LABCLCH", [c1]);
                await AssertStoredSeriesAsync(connection, secondUser, "LABSTOE", [d1]);
                foreach (var (id, code, next) in new[]
                         { (firstUser, "LABCLCH", chemistry + 4), (firstUser, "LABSTOE", stool + 3), (secondUser, "LABCLCH", chemistry + 4), (secondUser, "LABSTOE", stool + 3) })
                    AssertNumberedId(await PreviewAsync(code, id), next);
            });
            await runner.RunAsync("Integration: one submission selecting every form previews distinct identifiers", async () =>
            {
                var userId = await CreateUserAsync(connection, "all_forms", technicianRole, users);
                var codes = Categories.Select(category => category.Code).ToArray();
                var previews = await PreviewManyAsync(codes, userId);
                Equal(codes.Length, previews.Count, "One Patient ID per selected laboratory type.");
                Equal(previews.Distinct(StringComparer.Ordinal).Count(), previews.Count, "Selected forms must not preview the same Patient ID.");
                var tails = previews.Select(id => id.Split('-')[^1]).ToArray();
                Equal(tails.Length, tails.Distinct(StringComparer.Ordinal).Count(), "Selected forms must not share a trailing segment.");
                for (var index = 0; index < codes.Length; index++)
                {
                    var segments = previews[index].Split('-');
                    Equal(3, segments.Length, $"Preview '{previews[index]}' must be MRHU-<form>-<segment>.");
                    Equal(codes[index], segments[1], $"Preview '{previews[index]}' names the wrong laboratory form.");
                    var serial = MRHUMedLIS.App.Services.PatientIdentifier.Unscramble(segments[1], segments[^1], MRHUMedLIS.App.Services.AppConfig.PatientIdKey);
                    Equal(await MaxSerialAsync(connection, codes[index]) + 1, serial, $"Preview for {codes[index]} must carry the next form serial.");
                }
                var saved = await CreateManyAsync(codes.Select(code => ValidRequest(userId, code)).ToArray());
                Equal(codes.Length, saved.Select(item => item.PatientId).Distinct(StringComparer.Ordinal).Count(),
                    "Stored identifiers stay unique across the whole batch.");
            });
            await runner.RunAsync("Integration: a six-digit serial keeps one six-character scrambled segment", async () =>
            {
                var userId = await CreateUserAsync(connection, "wide_serial", technicianRole, users);
                // Only a request owned by this new test account is seeded; it is removed by scoped cleanup.
                using var seed = new SqliteCommand("""
                    INSERT INTO laboratoryrequest
                        (PatientId, PatientName, FirstName, LastName, LaboratoryCode, SerialNumber, PatientAddress, DateOfBirth,
                         Sex, CivilStatus, PhysicianId, DateTimeReceived, DateTimeReleased, Specimen, CreatedByUserId)
                    VALUES (@patientId, 'Wide Serial Seed', 'Wide', 'Seed', 'LABIMSER', 99999, 'Seed address', '1987-06-23',
                            'Female', 'Married', 'MD-SEED', '2024-04-15T09:15:00', '2024-04-15T13:45:00', 'Seed specimen', @userId);
                    """, connection);
                seed.Parameters.Add("@patientId", SqliteType.Text).Value = "LABTEST-SEED-" + Guid.NewGuid().ToString("N");
                seed.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
                Equal(1, await seed.ExecuteNonQueryAsync(), "Seed only isolated wide-number request");
                Check(await MaxSerialAsync(connection, "LABIMSER") == 99999, "Wide-serial test requires the seed to be the highest saved LABIMSER serial.");
                var preview = await PreviewAsync("LABIMSER", userId);
                AssertNumberedId(preview, 100000);
                Equal(6, preview.Split('-')[^1].Length, "A six-digit serial needs no extra characters in its scrambled segment.");
                Equal(99999L, await MaxSerialAsync(connection, "LABIMSER"), "Wide preview does not reserve");
                var saved = await CreateAsync(ValidRequest(userId, "LABIMSER"));
                Equal(100000L, saved.SerialNumber, "Six-digit serial");
                Equal(preview, saved.PatientId, "Uncontended wide preview");
            });
            await runner.RunAsync("Integration: nonexistent creator is rejected without request or serial allocation", async () =>
            {
                const int missingUser = int.MaxValue;
                using var missing = new SqliteCommand("SELECT COUNT(*) FROM Users WHERE Id = @id;", connection);
                missing.Parameters.Add("@id", SqliteType.Integer).Value = missingUser;
                Equal(0, Convert.ToInt32(await missing.ExecuteScalarAsync()), "Missing-user test ID must not belong to an existing account");
                var before = await SnapshotAsync(connection, missingUser);
                var request = ValidRequest(missingUser, "LABMAHP");
                AssertValid(request); // Service authorization, not a local validation failure.
                await ExpectExceptionAsync<InvalidOperationException>(async () => { _ = await CreateAsync(request); }, "Nonexistent creator");
                await ExpectExceptionAsync<InvalidOperationException>(async () => { _ = await PreviewAsync("LABMAHP", missingUser); }, "Nonexistent preview creator");
                Equal(before, await SnapshotAsync(connection, missingUser), "Nonexistent account rejection leaves requests/children/series untouched");
            });
            await runner.RunAsync("Integration: administrator cannot create or preview and consumes no sequence", async () =>
            {
                var userId = await CreateUserAsync(connection, "admin", adminRole, users);
                var before = await SnapshotAsync(connection, userId);
                var request = ValidRequest(userId, "LABCODP");
                AssertValid(request);
                await ExpectExceptionAsync<InvalidOperationException>(async () => { _ = await CreateAsync(request); }, "Administrator create");
                await ExpectExceptionAsync<InvalidOperationException>(async () => { _ = await PreviewAsync("LABCODP", userId); }, "Administrator preview");
                Equal(before, await SnapshotAsync(connection, userId), "Admin rejection leaves requests/children/series untouched");
            });
            await runner.RunAsync("Integration: invalid code creates no rows and leaves valid series unconsumed", async () =>
            {
                var userId = await CreateUserAsync(connection, "invalid_code", technicianRole, users);
                var first = await CreateAsync(ValidRequest(userId));
                var before = await SnapshotAsync(connection, userId);
                var invalid = ValidRequest(userId, "INVALID_CODE");
                AssertInvalid(invalid, "Invalid code before service invocation");
                await ExpectExceptionAsync<ArgumentException>(async () => { _ = await CreateAsync(invalid); }, "Invalid create code");
                await ExpectExceptionAsync<ArgumentException>(async () => { _ = await PreviewAsync("INVALID_CODE", userId); }, "Invalid preview code");
                Equal(before, await SnapshotAsync(connection, userId), "Invalid code changes no parent/child/serial rows");
                var next = await CreateAsync(ValidRequest(userId));
                Equal(first.SerialNumber + 1, next.SerialNumber, "No sequence consumed by rejected code");
                await AssertStoredSeriesAsync(connection, userId, "LABCLCH", [first, next]);
            });
            await runner.RunAsync("Integration: invalid result row is rejected without partial inserts or serial allocation", async () =>
            {
                var userId = await CreateUserAsync(connection, "invalid_row", technicianRole, users);
                var baseSerial = await MaxSerialAsync(connection, "LABASSS");
                var before = await SnapshotAsync(connection, userId);
                var request = ValidRequest(userId, "LABASSS");
                Rows(request).Add(NewRow("Second invalid test", "", "", "5", "1"));
                AssertInvalid(request, "Invalid second row limits");
                await ExpectExceptionAsync<ArgumentException>(async () => { _ = await CreateAsync(request); }, "Invalid row service validation");
                Equal(before, await SnapshotAsync(connection, userId), "Invalid row consumes no sequence and creates no partial rows");
                Equal(baseSerial + 1, (await CreateAsync(ValidRequest(userId, "LABASSS"))).SerialNumber, "First actual serial after rejected row");
            });
            await runner.RunAsync("Integration: deliberately failed child insert rolls back parent, children and serial", async () =>
            {
                var userId = await CreateUserAsync(connection, "rollback", technicianRole, users);
                await RollbackWithScopedTriggerAsync(connection, userId);
            });
        }
        finally
        {
            await CleanupAsync(connection, users);
        }
    }

    private static async Task RollbackWithScopedTriggerAsync(SqliteConnection connection, int userId)
    {
        var triggerName = "LabRequestTests_ChildFailure_" + Guid.NewGuid().ToString("N");
        const string marker = "LabRequestTests deliberate isolated child failure";
        var created = false;
        var baseSerial = await MaxSerialAsync(connection, "LABHEMA");
        var nextEntry = await NextEntryIdAsync(connection);
        try
        {
            using (var create = new SqliteCommand($"""
                CREATE TRIGGER "{triggerName}" BEFORE INSERT ON LaboratoryRequestResult
                WHEN EXISTS (SELECT 1 FROM laboratoryrequest
                    WHERE EntryId=NEW.EntryId AND CreatedByUserId={userId.ToString(CultureInfo.InvariantCulture)})
                    AND NEW.RowNumber=2
                BEGIN
                    SELECT RAISE(ABORT, '{marker}');
                END;
                """, connection))
            {
                await create.ExecuteNonQueryAsync();
                created = true;
            }
            const string code = "LABHEMA";
            var before = await SnapshotAsync(connection, userId);
            var request = ValidRequest(userId, code);
            Rows(request).Add(NewRow("Second rollback row", "Negative"));
            AssertValid(request); // Real SQL child failure after successful validation, not a mocked failure.
            Exception? observed = null;
            try { _ = await CreateAsync(request); }
            catch (Exception exception) { observed = Unwrap(exception); }
            Check(observed is SqliteException sql && sql.SqliteErrorCode == 19 && sql.Message.Contains(marker, StringComparison.Ordinal),
                $"Expected the isolated trigger's child-insert SQLITE_CONSTRAINT error, got {Display(observed)}.");
            Equal(before, await SnapshotAsync(connection, userId), "Failed second child insert rolls back every parent/child/serial/audit change");
            Equal(nextEntry, await NextEntryIdAsync(connection), "SQLite rolls back the uncommitted request-number allocation");
            AssertNumberedId(await PreviewAsync(code, userId), baseSerial + 1);
        }
        finally
        {
            if (created)
            {
                // Drop only the randomly named trigger this test successfully created, never a pre-existing object.
                using var drop = new SqliteCommand($"DROP TRIGGER [{triggerName}];", connection);
                await drop.ExecuteNonQueryAsync();
            }
        }
        var first = await CreateAsync(ValidRequest(userId, "LABHEMA"));
        Equal(nextEntry, first.EntryId, "SQLite reuses the rolled-back request number, unlike committed deleted numbers");
        Equal(baseSerial + 1, first.SerialNumber, "Form series reuses the uncommitted failed number");
        await AssertStoredSeriesAsync(connection, userId, "LABHEMA", [first]);
    }

    private static async Task<int> RoleIdAsync(SqliteConnection connection, string roleName)
    {
        using var command = new SqliteCommand("SELECT RoleId FROM Roles WHERE RoleName = @role;", connection);
        command.Parameters.Add("@role", SqliteType.Text).Value = roleName;
        var result = await command.ExecuteScalarAsync();
        Check(result is long && Convert.ToInt64(result) > 0, $"Integration prerequisite: role '{roleName}' must already exist; fixtures never seed roles.");
        return Convert.ToInt32(result);
    }

    private static async Task<int> CreateUserAsync(SqliteConnection connection, string label, int roleId, List<(int Id, string Username)> users)
    {
        var username = "labtest_" + label + "_" + Guid.NewGuid().ToString("N")[..20];
        using var transaction = connection.BeginTransaction();
        using var command = new SqliteCommand("""
            INSERT INTO Users
                (Username, FirstName, MiddleName, LastName, EmailAddress, PasswordHash, RoleId, AccountStatus)
            VALUES (@username, 'Integration', NULL, 'Test', @email, @hash, @roleId, 'Active') RETURNING Id;
            """, connection, transaction);
        command.Parameters.Add("@username", SqliteType.Text).Value = username;
        command.Parameters.Add("@email", SqliteType.Text).Value = username + "@example.invalid";
        command.Parameters.Add("@hash", SqliteType.Text).Value = PasswordHash;
        command.Parameters.Add("@roleId", SqliteType.Integer).Value = roleId;
        var result = await command.ExecuteScalarAsync();
        Check(result is long && Convert.ToInt64(result) > 0, $"Failed to create isolated test account '{username}'.");
        var userId = Convert.ToInt32(result);
        await transaction.CommitAsync();
        users.Add((userId, username)); // Only committed, newly created accounts authorize cleanup.
        Equal(0, await RequestCountAsync(connection, userId), "New test user must own no pre-existing requests");
        return userId;
    }

    private static async Task ExpectExceptionAsync<T>(Func<Task> action, string scenario) where T : Exception
    {
        Exception? observed = null;
        try { await action(); }
        catch (Exception exception) { observed = Unwrap(exception); }
        Check(observed is T, $"{scenario}: expected {typeof(T).Name}, got {(observed is null ? "successful completion" : observed.GetType().Name + ": " + observed.Message)}.");
    }

    private static async Task<int> UserCountAsync(SqliteConnection connection, string sql, int userId)
    {
        using var command = new SqliteCommand(sql, connection);
        command.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }
    private static Task<int> RequestCountAsync(SqliteConnection connection, int userId) => UserCountAsync(connection,
        "SELECT COUNT(*) FROM laboratoryrequest WHERE CreatedByUserId = @userId;", userId);
    private static Task<int> ChildCountAsync(SqliteConnection connection, int userId) => UserCountAsync(connection, """
        SELECT COUNT(*) FROM LaboratoryRequestResult AS c
        INNER JOIN laboratoryrequest AS r ON r.EntryId = c.EntryId WHERE r.CreatedByUserId = @userId;
        """, userId);
    private static async Task<int> ChildCountForEntryAsync(SqliteConnection connection, int entryId)
    {
        using var command = new SqliteCommand("SELECT COUNT(*) FROM LaboratoryRequestResult WHERE EntryId = @entryId;", connection);
        command.Parameters.Add("@entryId", SqliteType.Integer).Value = entryId;
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }
    // The shared per-form counter is the highest serial ever issued for that laboratory code, across staff and deletions.
    private static async Task<long> MaxSerialAsync(SqliteConnection connection, string code)
    {
        using var command = new SqliteCommand("""
            SELECT MAX(COALESCE((SELECT MAX(SerialNumber) FROM laboratoryrequest WHERE LaboratoryCode = @code), 0),
                       COALESCE((SELECT MAX(LastSerial) FROM LaboratoryRequestSerial WHERE LaboratoryCode = @code), 0));
            """, connection);
        command.Parameters.Add("@code", SqliteType.Text).Value = code;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
    private static async Task<int> NextEntryIdAsync(SqliteConnection connection)
    {
        using var command = new SqliteCommand("""
            SELECT COALESCE((SELECT seq FROM sqlite_sequence WHERE name='laboratoryrequest'), 0) + 1;
            """, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }
    private const string GlobalSeriesSql = """
        SELECT LaboratoryCode, MAX(SerialNumber) AS LastSerial FROM laboratoryrequest
        WHERE LaboratoryCode IS NOT NULL GROUP BY LaboratoryCode ORDER BY LaboratoryCode;
        """;
    private static async Task<(string Parents, string Children, string Series)> SubmissionStateAsync(SqliteConnection connection, int userId)
    {
        // Compare actual stored values, including database-only hash/token fields, not just row counts.
        var parents = await ReadRowsAsync(connection, "SELECT * FROM laboratoryrequest WHERE CreatedByUserId=@userId ORDER BY EntryId;", ("@userId", userId));
        var children = await ReadRowsAsync(connection, """
            SELECT c.* FROM LaboratoryRequestResult c JOIN laboratoryrequest r ON r.EntryId=c.EntryId
            WHERE r.CreatedByUserId=@userId ORDER BY c.EntryId,c.RowNumber;
            """, ("@userId", userId));
        var series = await ReadRowsAsync(connection, GlobalSeriesSql);
        return (parents.ToJsonString(), children.ToJsonString(), series.ToJsonString());
    }

    internal static async Task<JsonArray> ReadRowsAsync(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = new SqliteCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        using var reader = await command.ExecuteReaderAsync();
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>();
            for (var column = 0; column < reader.FieldCount; column++)
                row.Add(reader.GetName(column), reader.IsDBNull(column) ? null : reader.GetValue(column));
            rows.Add(row);
        }
        // Parse the serialized JSON to keep numeric assertions independent of SQLite's Int64 storage.
        return JsonNode.Parse(JsonSerializer.Serialize(rows))!.AsArray();
    }

    internal static async Task AssertFixtureIdentityAsync(SqliteConnection connection, SqliteTransaction transaction, int id, string username)
    {
        using var command = new SqliteCommand("SELECT COUNT(*) FROM Users WHERE Id=@id AND Username=@username;", connection, transaction);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@username", username);
        Equal(1, Convert.ToInt32(await command.ExecuteScalarAsync()), "Refusing cleanup unless the recorded fixture identity still matches");
    }

    private static async Task AssertStoredSubmissionAsync(SqliteConnection connection, Guid token, int userId, SavedValue saved)
    {
        using var command = new SqliteCommand("""
            SELECT EntryId, PatientId, SerialNumber, CreatedByUserId
            FROM laboratoryrequest WHERE SubmissionId = @submissionId;
            """, connection);
        command.Parameters.Add("@submissionId", SqliteType.Text).Value = token;
        using var reader = await command.ExecuteReaderAsync();
        Check(await reader.ReadAsync(), "SubmissionId must be stored on the saved request.");
        Equal(saved.EntryId, reader.GetInt32(0), "Token identifies the original EntryId");
        Equal(saved.PatientId, reader.GetString(1), "Token identifies the original PatientId");
        Equal(saved.SerialNumber, reader.GetInt64(2), "Token identifies the original SerialNumber");
        Equal(userId, reader.GetInt32(3), "Token belongs to the original recorded technician");
        Check(!await reader.ReadAsync(), "SubmissionId must identify exactly one request globally.");
    }
    private static async Task<DatabaseSnapshot> SnapshotAsync(SqliteConnection connection, int userId)
    {
        var state = await SubmissionStateAsync(connection, userId);
        var audit = await ReadRowsAsync(connection, """
            SELECT * FROM ActivityLog WHERE ActorUserId=@id OR TargetUserId=@id
                OR EntryId IN (SELECT EntryId FROM laboratoryrequest WHERE CreatedByUserId=@id) ORDER BY Id;
            """, ("@id", userId));
        return new DatabaseSnapshot(state.Parents, state.Children, state.Series, audit.ToJsonString());
    }
    private static async Task AssertStoredSeriesAsync(SqliteConnection connection, int userId, string code, SavedValue[] expected)
    {
        using var command = new SqliteCommand("""
            SELECT EntryId, PatientId, SerialNumber FROM laboratoryrequest
            WHERE CreatedByUserId = @userId AND LaboratoryCode = @code ORDER BY SerialNumber;
            """, connection);
        command.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
        command.Parameters.Add("@code", SqliteType.Text).Value = code;
        using var reader = await command.ExecuteReaderAsync();
        foreach (var saved in expected.OrderBy(s => s.SerialNumber))
        {
            Check(await reader.ReadAsync(), "Missing committed request in category/user series.");
            Equal(saved.EntryId, reader.GetInt32(0), "Stored vs returned EntryId");
            Equal(saved.PatientId, reader.GetString(1), "Stored vs returned PatientId");
            Equal(saved.SerialNumber, reader.GetInt64(2), "Stored vs returned SerialNumber");
        }
        Check(!await reader.ReadAsync(), "Unexpected additional requests in isolated series.");
    }
    private static async Task DeleteRequestAsync(SqliteConnection connection, int entryId, int userId)
    {
        using var command = new SqliteCommand("DELETE FROM laboratoryrequest WHERE EntryId = @entryId AND CreatedByUserId = @userId;", connection);
        command.Parameters.Add("@entryId", SqliteType.Integer).Value = entryId;
        command.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
        Equal(1, await command.ExecuteNonQueryAsync(), "Delete only the saved request owned by this newly created test user");
    }
    private static async Task CleanupAsync(SqliteConnection connection, List<(int Id, string Username)> users)
    {
        var errors = new List<Exception>();
        foreach (var (id, username) in users)
        {
            try
            {
                using var transaction = connection.BeginTransaction(deferred: false);
                await AssertFixtureIdentityAsync(connection, transaction, id, username);
                using var command = new SqliteCommand("""
                    DELETE FROM ActivityLog WHERE ActorUserId = @id OR TargetUserId = @id
                        OR EntryId IN (SELECT EntryId FROM laboratoryrequest WHERE CreatedByUserId = @id);
                    DELETE FROM LaboratoryRequestResult WHERE EntryId IN
                        (SELECT EntryId FROM laboratoryrequest WHERE CreatedByUserId = @id);
                    DELETE FROM laboratoryrequest WHERE CreatedByUserId = @id;
                    DELETE FROM LaboratoryRequestSerial WHERE CreatedByUserId = @id;
                    DELETE FROM PasswordResetRequests WHERE UserId = @id OR ApprovedByUserId = @id;
                    DELETE FROM Users WHERE Id = @id AND Username = @username;
                    """, connection, transaction);
                command.Parameters.Add("@id", SqliteType.Integer).Value = id;
                command.Parameters.Add("@username", SqliteType.Text).Value = username;
                await command.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
                Equal(0, await RequestCountAsync(connection, id), "Test-owned requests cleaned up");
            }
            catch (Exception exception) { errors.Add(new TestFailure($"Cleanup failed for recorded test account {username} ({id}): {Unwrap(exception).Message}")); }
        }
        if (errors.Count != 0)
            throw new AggregateException("Scoped integration cleanup failed; no pre-existing users, roles, requests or series were targeted.", errors);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new TestFailure(message);
    }
    private static void Equal<T>(T expected, T actual, string description) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"{description}: expected {Display(expected)}, got {Display(actual)}.");
    private static string Display(object? value) => value switch
    {
        null => "<null>",
        DateTime date => date.ToString("O", CultureInfo.InvariantCulture),
        _ => "'" + value + "'"
    };
    internal static Exception Unwrap(Exception exception)
    {
        while (exception is TargetInvocationException { InnerException: { } inner }) exception = inner;
        return exception;
    }
    private sealed record SavedValue(int EntryId, string PatientId, long SerialNumber);
    private sealed record DatabaseSnapshot(string Parents, string Children, string Series, string Audit);
}

internal sealed class TestFailure(string message) : Exception(message);
internal sealed class TestSkipped(string message) : Exception(message);

internal sealed class TestRunner
{
    public int Passed { get; private set; }
    public int Failed { get; private set; }
    public int Skipped { get; private set; }
    public Task RunAsync(string name, Action test) => RunAsync(name, () =>
    {
        test();
        return Task.CompletedTask;
    });
    public async Task RunAsync(string name, Func<Task> test)
    {
        try
        {
            await test();
            Passed++;
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception exception)
        {
            var cause = LabRequestTests.Unwrap(exception);
            if (cause is TestSkipped)
            {
                Skipped++;
                Console.WriteLine($"SKIP {name}: {cause.Message}");
            }
            else
            {
                Failed++;
                Console.Error.WriteLine($"FAIL {name}: {cause.GetType().Name}: {cause.Message}");
            }
        }
    }
}
