using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

public static class RequestFieldsWorkflowTests
{
    public static async Task<int> RunAsync()
    {
        var runner = new TestRunner();
        // Program configures this disposable database. Refuse to touch a configured installation.
        var isolatedDirectory = RequireIsolatedDirectory();
        var connectionString = AppConfig.ConnectionString;
        var databasePath = Path.GetFullPath(new SqliteConnectionStringBuilder(connectionString).DataSource);
        Equal(isolatedDirectory, Path.GetDirectoryName(databasePath));
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        DatabaseService.EnsurePermanentAccounts();
        var superAdmin = Convert.ToInt32(await ScalarAsync(connection, """
            SELECT u.Id FROM Users AS u JOIN Roles AS r ON r.RoleId = u.RoleId
            WHERE u.Username COLLATE BINARY = 'super.admin' AND u.AccountStatus = 'Active' AND r.RoleName = @role;
            """, ("@role", AccountRoles.Superuser)));
        Check(superAdmin > 0, "The isolated database must contain the seeded vendor super.admin account.");
        var permanent = Convert.ToInt32(await ScalarAsync(connection, """
            SELECT u.Id FROM Users AS u JOIN Roles AS r ON r.RoleId = u.RoleId
            WHERE u.Username COLLATE BINARY = 'mrhu.superuser' AND u.AccountStatus = 'Active' AND r.RoleName = @role;
            """, ("@role", AccountRoles.Superuser)));
        var admin = await UserAsync(connection, AccountRoles.Administrator);
        var staff = await UserAsync(connection, AccountRoles.Mls);
        var inactiveAdmin = await UserAsync(connection, AccountRoles.Administrator, "Inactive");
        var denied = new[] { permanent, admin, staff, inactiveAdmin, 0, -1, int.MaxValue };

        await runner.RunAsync("Request fields: the catalog names every wording of the request page once", () =>
        {
            Check(RequestFieldCatalog.All.Count >= 30, "The catalog must reach every fixed wording of the page.");
            Equal(RequestFieldCatalog.All.Count, RequestFieldCatalog.All.Select(field => field.Key).Distinct(StringComparer.Ordinal).Count(),
                "Two fields of the page cannot share one key.");
            Equal(RequestFieldCatalog.All.Count, RequestFieldCatalog.Groups.Sum(group => RequestFieldCatalog.InGroup(group.Key).Count()),
                "Every field belongs to a group the manager shows.");
            foreach (var group in RequestFieldCatalog.Groups)
                Check(RequestFieldCatalog.InGroup(group.Key).Any(), "The manager shows a group with no field in it: " + group.Key);
            foreach (var field in RequestFieldCatalog.All)
            {
                Check(field.Key.All(character => !char.IsWhiteSpace(character)), $"{field.Key} must not carry a space.");
                Check(!string.IsNullOrWhiteSpace(field.Designed), $"{field.Key} must ship with a wording.");
                Check(!string.IsNullOrWhiteSpace(field.Row), $"{field.Key} must be named in the manager.");
                Check(field.Designed.Length <= RequestFieldCatalog.MaxWordingLength,
                    $"{field.Key} is designed with a wording longer than the manager allows.");
                Check(!field.Designed.Any(char.IsControl), $"{field.Key} must be designed without a control character.");
                Equal(field.Key, RequestFieldCatalog.Find(field.Key)!.Key);
                Equal(field.Row, RequestFieldCatalog.Row(field.Key));
                Equal(field.Designed, RequestFieldCatalog.Designed(field.Key));
            }
            Equal("Municipality of Malungon", RequestFieldCatalog.Designed("letterhead.municipality"));
            Equal("First Name", RequestFieldCatalog.Designed("field.firstName"));
            Equal("Patient Laboratory Request", RequestFieldCatalog.Designed("page.title"));
            Check(RequestFieldSettingsService.SettingKey("field.firstName").EndsWith("field.firstName", StringComparison.Ordinal),
                "A stored wording is keyed by the field it renames.");
            Check(!RequestFieldSettingsService.SettingKey("field.firstName").StartsWith("field.", StringComparison.Ordinal),
                "A stored wording is namespaced away from the other workstation settings.");
        });

        await runner.RunAsync("Request fields: a wording is trimmed, and only a usable one is accepted", () =>
        {
            Equal("Surname", RequestFieldCatalog.Normalize("  Surname  "));
            Equal(string.Empty, RequestFieldCatalog.Normalize("   "));
            Equal(null, RequestFieldCatalog.Validate("field.firstName", "Surname"));
            Equal(null, RequestFieldCatalog.Validate("field.firstName", "  "), "A blank wording stands for the designed one.");
            Check(RequestFieldCatalog.Validate("field.firstName", new string('A', RequestFieldCatalog.MaxWordingLength + 1)) is not null,
                "An overlong wording must be refused.");
            Check(RequestFieldCatalog.Validate("field.firstName", new string('A', RequestFieldCatalog.MaxWordingLength)) is null,
                "The longest wording the page holds must be allowed.");
            Check(RequestFieldCatalog.Validate("field.firstName", "First\tName") is not null, "A wording must not carry a control character.");
            Check(RequestFieldCatalog.Validate("field.firstName", "First\nName") is not null, "A wording must not break onto a second line.");
            Check(RequestFieldCatalog.Validate("field.nope", "Anything") is not null, "A field the page does not print cannot be renamed.");
        });

        await runner.RunAsync("Request fields: a field prints the stored wording and otherwise its designed one", () =>
        {
            var none = new Dictionary<string, string>(StringComparer.Ordinal);
            Equal("First Name", RequestFieldCatalog.Effective("field.firstName", none));
            Equal("Surname", RequestFieldCatalog.Effective("field.firstName",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["field.firstName"] = "Surname" }));
            Equal("Barangay", RequestFieldCatalog.Effective("field.barangay",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["field.firstName"] = "Surname" }));
        });

        await runner.RunAsync("Request fields: the page reads its wording with nothing renamed yet", async () =>
        {
            await ExecuteAsync(connection, "DELETE FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = 'patient_request_field.';");
            var before = await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;");
            var stored = await RequestFieldSettingsService.ReadAsync(staff);
            Equal(0, stored.Count, "A workstation that renamed nothing carries no wording rows.");
            Equal(before, await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"), "Reading the page wording is not an activity.");
            // Reading is what the page does for whoever may encode a request, so the staff gate is enough.
            foreach (var actor in new[] { superAdmin, admin, staff, permanent })
            {
                var readable = await RequestFieldSettingsService.ReadAsync(actor);
                Equal(0, readable.Count, $"Account {actor} reads a workstation that renamed nothing.");
            }
            foreach (var actor in denied.Where(actor => actor != staff && actor != admin && actor != permanent))
            {
                await RejectAsync<InvalidOperationException>(() => RequestFieldSettingsService.ReadAsync(actor));
            }
        });

        await runner.RunAsync("Request fields: super.admin renames a field and the page reads it back", async () =>
        {
            var staged = new Dictionary<string, string?> { ["field.firstName"] = "Given Name" };
            Equal(1, await RequestFieldSettingsService.SaveAsync(superAdmin, staged));
            var stored = await RequestFieldSettingsService.ReadAsync(staff);
            Equal(1, stored.Count);
            Equal("Given Name", stored["field.firstName"]);
            Equal("Given Name", RequestFieldCatalog.Effective("field.firstName", stored));
            Equal("Last Name", RequestFieldCatalog.Effective("field.lastName", stored), "An untouched field keeps its designed wording.");
            var setting = await ScalarAsync(connection, "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;",
                ("@key", RequestFieldSettingsService.SettingKey("field.firstName")));
            Equal("Given Name", setting);
            var audit = await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'PatientRequestFieldsUpdated';");
            Equal(1L, Convert.ToInt64(audit));
            var details = Convert.ToString(await ScalarAsync(connection, """
                SELECT Details FROM ActivityLog WHERE Action = 'PatientRequestFieldsUpdated' ORDER BY Id DESC LIMIT 1;
                """)) ?? string.Empty;
            Check(details.Contains("Given Name", StringComparison.Ordinal), "The audit line says what the field reads now.");
            Check(details.Contains("First name", StringComparison.Ordinal), "The audit line names the field as the manager does.");
        });

        await runner.RunAsync("Request fields: only the vendor super.admin account may rename the page", async () =>
        {
            var staged = new Dictionary<string, string?> { ["field.lastName"] = "Family Name" };
            foreach (var actor in denied) await RejectAsync<InvalidOperationException>(() => RequestFieldSettingsService.SaveAsync(actor, staged));
            var stored = await RequestFieldSettingsService.ReadAsync(staff);
            Check(!stored.ContainsKey("field.lastName"), "A refused rename is not stored.");
            Equal(1, stored.Count, "A refused rename leaves the stored wordings alone.");
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'PatientRequestFieldsUpdated';")),
                "A refused rename is not audited as one.");
        });

        await runner.RunAsync("Request fields: saving what the page already prints writes and audits nothing", async () =>
        {
            var auditBefore = Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"));
            Equal(0, await RequestFieldSettingsService.SaveAsync(superAdmin,
                new Dictionary<string, string?> { ["field.firstName"] = "  Given Name  " }), "The same wording is not a change.");
            Equal(0, await RequestFieldSettingsService.SaveAsync(superAdmin, new Dictionary<string, string?>()), "Nothing staged is nothing saved.");
            Equal(0, await RequestFieldSettingsService.SaveAsync(superAdmin,
                new Dictionary<string, string?> { ["field.barangay"] = "Barangay" }), "The designed wording is not a rename.");
            Equal(auditBefore, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;")));
            var stored = await RequestFieldSettingsService.ReadAsync(staff);
            Equal(1, stored.Count);
            Check(!stored.ContainsKey("field.barangay"), "A field typed back to its designed wording stores no row.");
        });

        await runner.RunAsync("Request fields: an unusable rename is refused before anything is written", async () =>
        {
            var auditBefore = Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"));
            var error = await RejectAsync<InvalidOperationException>(() => RequestFieldSettingsService.SaveAsync(superAdmin,
                new Dictionary<string, string?> { ["field.middleName"] = new string('M', RequestFieldCatalog.MaxWordingLength + 30) }));
            Check(error.Message.Contains("at most", StringComparison.Ordinal) || error.Message.Contains("characters or shorter", StringComparison.Ordinal),
                "The refusal must say why the wording is too long: " + error.Message);
            await RejectAsync<InvalidOperationException>(() => RequestFieldSettingsService.SaveAsync(superAdmin,
                new Dictionary<string, string?> { ["field.nope"] = "Anything" }));
            var stored = await RequestFieldSettingsService.ReadAsync(staff);
            Equal(1, stored.Count, "A refused rename leaves the page as it was.");
            Equal(auditBefore, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;")));
        });

        await runner.RunAsync("Request fields: several fields are saved together and each keeps its own row", async () =>
        {
            var staged = new Dictionary<string, string?>
            {
                ["field.lastName"] = "Family Name",
                ["band.patientInformation"] = "PATIENT DETAILS",
                ["note.footer"] = "Provisional record only."
            };
            Equal(3, await RequestFieldSettingsService.SaveAsync(superAdmin, staged));
            var stored = await RequestFieldSettingsService.ReadAsync(staff);
            Equal(4, stored.Count);
            Equal("Family Name", RequestFieldCatalog.Effective("field.lastName", stored));
            Equal("PATIENT DETAILS", RequestFieldCatalog.Effective("band.patientInformation", stored));
            Equal("Provisional record only.", RequestFieldCatalog.Effective("note.footer", stored));
            Equal("Given Name", RequestFieldCatalog.Effective("field.firstName", stored), "An earlier rename survives a later save.");
            Equal(4L, Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = 'patient_request_field.';")));
        });

        await runner.RunAsync("Request fields: one reset returns one field and leaves the others renamed", async () =>
        {
            Equal(true, await RequestFieldSettingsService.ResetAsync(superAdmin, "field.lastName"));
            Equal(false, await RequestFieldSettingsService.ResetAsync(superAdmin, "field.lastName"), "A second reset has nothing to remove.");
            var stored = await RequestFieldSettingsService.ReadAsync(staff);
            Equal(3, stored.Count);
            Equal("Last Name", RequestFieldCatalog.Effective("field.lastName", stored));
            Equal("Given Name", RequestFieldCatalog.Effective("field.firstName", stored));
            Equal("PATIENT DETAILS", RequestFieldCatalog.Effective("band.patientInformation", stored));
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'PatientRequestFieldReset';")));
            await RejectAsync<InvalidOperationException>(() => RequestFieldSettingsService.ResetAsync(superAdmin, "field.nope"));
            foreach (var actor in denied) await RejectAsync<InvalidOperationException>(() => RequestFieldSettingsService.ResetAsync(actor, "field.firstName"));
        });

        await runner.RunAsync("Request fields: typing the designed wording over a rename takes the rename out", async () =>
        {
            Equal(1, await RequestFieldSettingsService.SaveAsync(superAdmin,
                new Dictionary<string, string?> { ["band.patientInformation"] = "PATIENT INFORMATION" }));
            var stored = await RequestFieldSettingsService.ReadAsync(staff);
            Check(!stored.ContainsKey("band.patientInformation"), "A field typed back to its designed wording stops being an override.");
            Equal("PATIENT INFORMATION", RequestFieldCatalog.Effective("band.patientInformation", stored));
        });

        await runner.RunAsync("Request fields: the letterhead reset leaves every other rename standing", async () =>
        {
            await ExecuteAsync(connection, """
                INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES ('PdfOutputDirectory', @directory)
                ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
                """, ("@directory", isolatedDirectory));
            // A wording an older build left behind for text the page no longer prints is never applied, and a reset of its
            // group leaves it standing too, because the reset returns the wordings the catalog still names.
            await ExecuteAsync(connection, """
                INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES
                    ('patient_request_field.field.gone', 'Ghost'),
                    ('patient_request_field.letterhead.gone', 'Ghost Line')
                ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
                """);
            var stored = await RequestFieldSettingsService.ReadAsync(staff);
            Check(!stored.ContainsKey("field.gone"), "A wording for a field the page no longer prints is ignored.");
            Equal(1, await RequestFieldSettingsService.SaveAsync(superAdmin,
                new Dictionary<string, string?> { ["letterhead.municipality"] = "Municipality of Smokeville" }));
            var auditBefore = Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"));
            var removed = await RequestFieldSettingsService.ResetLetterheadAsync(superAdmin);
            Equal(1, removed, "The letterhead reset returns the letterhead lines this workstation renamed.");
            stored = await RequestFieldSettingsService.ReadAsync(staff);
            Check(!stored.ContainsKey("letterhead.municipality"), "A reset letterhead line keeps its override.");
            Equal("Municipality of Malungon", RequestFieldCatalog.Effective("letterhead.municipality", stored));
            Equal("Given Name", RequestFieldCatalog.Effective("field.firstName", stored), "A rename outside the letterhead is left alone.");
            Equal("Provisional record only.", RequestFieldCatalog.Effective("note.footer", stored), "A note outside the letterhead is left alone.");
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ApplicationSettings WHERE substr(SettingKey, 1, 33) = 'patient_request_field.letterhead.';")),
                "The letterhead reset does not leave exactly the row of a wording the catalog no longer names.");
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey = 'patient_request_field.field.gone';")),
                "The letterhead reset reached a wording of another group.");
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey = 'PdfOutputDirectory';")));
            Equal(auditBefore + 1, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;")));
            Equal(0, await RequestFieldSettingsService.ResetLetterheadAsync(superAdmin), "Nothing renamed means nothing reset.");
            Equal(auditBefore + 1, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;")),
                "An empty reset is not audited as a change.");
            foreach (var actor in denied) await RejectAsync<InvalidOperationException>(() => RequestFieldSettingsService.ResetLetterheadAsync(actor));
            await ExecuteAsync(connection, "DELETE FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = 'patient_request_field.';");
        });

        await runner.RunAsync("Request fields: the report sheet is handed the letterhead lines of this workstation only", async () =>
        {
            Equal(2, await RequestFieldSettingsService.SaveAsync(superAdmin, new Dictionary<string, string?>
            {
                ["letterhead.clinic"] = "Malungon RHU Laboratory",
                ["page.title"] = "Request Slip"
            }), "Both renames must be stored.");
            var letterhead = await RequestFieldSettingsService.ReadLetterheadAsync();
            Equal("Malungon RHU Laboratory", letterhead.GetValueOrDefault("letterhead.clinic"),
                "The read the sheet uses carries the line the vendor renamed.");
            Check(!letterhead.ContainsKey("page.title"), "A wording the report has no header line for is not handed to the sheet.");
            Equal(1, await RequestFieldSettingsService.ResetLetterheadAsync(superAdmin));
            Check(!(await RequestFieldSettingsService.ReadLetterheadAsync()).ContainsKey("letterhead.clinic"),
                "A reset letterhead line leaves the sheet the text it was built with.");
            await ExecuteAsync(connection, "DELETE FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = 'patient_request_field.';");
        });

        await runner.RunAsync("Request fields: renaming the page writes one settings row and no schema", async () =>
        {
            Equal("patient_request_field.field.age", RequestFieldSettingsService.SettingKey("field.age"));
            var schemaBefore = (await LabRequestTests.ReadRowsAsync(connection, "SELECT type, name, sql FROM sqlite_master ORDER BY type, name;")).ToJsonString();
            var entriesBefore = Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM laboratoryrequest;"));
            Equal(1, await RequestFieldSettingsService.SaveAsync(superAdmin, new Dictionary<string, string?> { ["field.age"] = "Years" }));
            Equal(0L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '%RequestField%';")),
                "A renamed field is a settings row, never a table of its own.");
            Equal(schemaBefore, (await LabRequestTests.ReadRowsAsync(connection, "SELECT type, name, sql FROM sqlite_master ORDER BY type, name;")).ToJsonString());
            Equal(entriesBefore, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM laboratoryrequest;")));
            var stored = await RequestFieldSettingsService.ReadAsync(staff);
            Equal("Years", RequestFieldCatalog.Effective("field.age", stored));
            Equal(true, await RequestFieldSettingsService.ResetAsync(superAdmin, "field.age"));
            Equal(schemaBefore, (await LabRequestTests.ReadRowsAsync(connection, "SELECT type, name, sql FROM sqlite_master ORDER BY type, name;")).ToJsonString());
            Equal(entriesBefore, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM laboratoryrequest;")));
        });

        await runner.RunAsync("Request fields: a long rename list stays inside one audit line", async () =>
        {
            var staged = RequestFieldCatalog.All.ToDictionary(field => field.Key, field => (string?)("Renamed " + new string('x', 60) + " " + field.Row));
            Equal(RequestFieldCatalog.All.Count, await RequestFieldSettingsService.SaveAsync(superAdmin, staged));
            var details = Convert.ToString(await ScalarAsync(connection, """
                SELECT Details FROM ActivityLog WHERE Action = 'PatientRequestFieldsUpdated' ORDER BY Id DESC LIMIT 1;
                """)) ?? string.Empty;
            Check(details.Length <= 1000, "The audit line must fit the activity log column: " + details.Length);
            Check(details.Contains("more", StringComparison.Ordinal), "The rest of a long rename list is counted, not cut off silently.");
            Equal(RequestFieldCatalog.All.Count, (await RequestFieldSettingsService.ReadAsync(staff)).Count);
            var letterheadLines = RequestFieldCatalog.Set.InGroup(RequestFieldCatalog.LetterheadGroup).Count();
            Equal(letterheadLines, await RequestFieldSettingsService.ResetLetterheadAsync(superAdmin),
                "The letterhead reset must remove the row of each renamed line.");
            Equal(RequestFieldCatalog.All.Count - letterheadLines, (await RequestFieldSettingsService.ReadAsync(staff)).Count,
                "A rename outside the letterhead survives the reset of the lines the manager shows.");
            await ExecuteAsync(connection, "DELETE FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = 'patient_request_field.';");
        });

        await runner.RunAsync("Request fields: an audit line of one rename quotes what the field reads now", async () =>
        {
            await RequestFieldSettingsService.SaveAsync(superAdmin, new Dictionary<string, string?> { ["page.title"] = "Laboratory Request Form" });
            var details = Convert.ToString(await ScalarAsync(connection, """
                SELECT Details FROM ActivityLog WHERE Action = 'PatientRequestFieldsUpdated' ORDER BY Id DESC LIMIT 1;
                """)) ?? string.Empty;
            Check(Regex.IsMatch(details, @"\ARequest tab name: ""Laboratory Request Form"" \(was ""Patient Laboratory Request""\)\z"),
                "The audit line must read as one change: " + details);
            await RequestFieldSettingsService.SaveAsync(superAdmin, new Dictionary<string, string?> { ["page.title"] = "" });
            details = Convert.ToString(await ScalarAsync(connection, """
                SELECT Details FROM ActivityLog WHERE Action = 'PatientRequestFieldsUpdated' ORDER BY Id DESC LIMIT 1;
                """)) ?? string.Empty;
            Check(details.Contains("designed wording", StringComparison.Ordinal), "A taken-back rename says the field prints as designed: " + details);
            Equal(0, await RequestFieldSettingsService.ResetLetterheadAsync(superAdmin));
            await ExecuteAsync(connection, "DELETE FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = 'patient_request_field.';");
        });

        await runner.RunAsync("Request fields: a typed Patient ID start is folded and only letters are kept", async () =>
        {
            Equal("MRHU", PatientIdentifier.OrganizationPrefix, "The application ships the head of the clinic that built it.");
            Equal("MSHC", PatientIdentifier.NormalizePrefix("  mshc  "));
            Equal(string.Empty, PatientIdentifier.NormalizePrefix("   "));
            Equal(null, PatientIdentifier.ValidatePrefix("MSHC"));
            Equal(null, PatientIdentifier.ValidatePrefix("RHU"));
            Equal(null, PatientIdentifier.ValidatePrefix(" mshc "), "A head is accepted whatever case and spacing it is typed in.");
            Equal(null, PatientIdentifier.ValidatePrefix(new string('A', PatientIdentifier.MaximumPrefixLength)));
            Check(PatientIdentifier.ValidatePrefix("M") is not null, "One letter cannot name a clinic at the front of an identifier.");
            Check(PatientIdentifier.ValidatePrefix(string.Empty) is not null, "An empty head would leave an identifier starting with a dash.");
            Check(PatientIdentifier.ValidatePrefix(new string('A', PatientIdentifier.MaximumPrefixLength + 1)) is not null,
                "A head longer than the manager allows must be refused.");
            foreach (var typed in new[] { "MSHC1", "MS-HC", "MS HC", "MSHC.", "MSHC_" })
                Check(PatientIdentifier.ValidatePrefix(typed) is not null, $"A head written as {typed} cannot be read aloud to a patient.");
            var reason = PatientIdentifier.ValidatePrefix(new string('A', PatientIdentifier.MaximumPrefixLength + 1));
            Check(reason is not null && reason.Contains("characters", StringComparison.Ordinal),
                "The refusal must say how long a head may be: " + reason);
            var key = AppConfig.PatientIdKey;
            var shipped = PatientIdentifier.Format("LABURIA", 7, key);
            var chosen = PatientIdentifier.Format("MSHC", "LABURIA", 7, key);
            Check(Regex.IsMatch(chosen, @"\AMSHC-LABURIA-[0-9A-Z]{6}\z"),
                "A chosen head leads the identifier and changes nothing behind it: " + chosen);
            Equal(chosen, PatientIdentifier.Format("mshc ", "LABURIA", 7, key), "The head is folded before it is written.");
            Equal(shipped, PatientIdentifier.Format(PatientIdentifier.OrganizationPrefix, "LABURIA", 7, key),
                "A workstation that chose no head issues the shipped one.");
            Equal(chosen["MSHC-".Length..], shipped["MRHU-".Length..], "Choosing another head must not re-issue the identifier behind it.");
            await RejectAsync<ArgumentException>(() =>
            {
                PatientIdentifier.Format("M", "LABURIA", 7, key);
                return Task.CompletedTask;
            });
        });

        await runner.RunAsync("Request fields: the chosen head stands on one row and the shipped one needs none", async () =>
        {
            await ClearPrefixAsync(connection);
            var auditBefore = Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"));
            Equal(PatientIdentifier.OrganizationPrefix, await RequestFieldSettingsService.ReadPatientPrefixAsync(),
                "A workstation that chose no head reads the one the application was built with.");
            Equal(0, await RequestFieldSettingsService.SavePatientPrefixAsync(superAdmin, "   "),
                "An empty box means the shipped head, which is nothing to move.");
            Equal(0L, await PrefixRowsAsync(connection), "The shipped head is the designed one, so it stores no row.");
            Equal(0, await RequestFieldSettingsService.SavePatientPrefixAsync(superAdmin, PatientIdentifier.OrganizationPrefix.ToLowerInvariant()));
            Equal(auditBefore, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;")),
                "Typing the head the identifiers already carry is not an activity.");
            Equal(0, await RequestFieldSettingsService.SavePatientPrefixAsync(superAdmin, "mshc"), "Nothing saved yet means nothing re-headed.");
            Equal("MSHC", await RequestFieldSettingsService.ReadPatientPrefixAsync());
            Equal(1L, await PrefixRowsAsync(connection));
            var details = Convert.ToString(await ScalarAsync(connection, """
                SELECT Details FROM ActivityLog WHERE Action = 'PatientIdPrefixUpdated' ORDER BY Id DESC LIMIT 1;
                """)) ?? string.Empty;
            Check(details.Contains("MSHC", StringComparison.Ordinal), "The audit line says which head stands now: " + details);
            Check(details.Contains("re-headed", StringComparison.Ordinal), "The audit line counts what the change moved: " + details);
            Equal(0, await RequestFieldSettingsService.SavePatientPrefixAsync(superAdmin, "MSHC"), "The head that already stands is not a change.");
            Equal(auditBefore + 1, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;")),
                "Saving a head that already stands audits nothing new.");
            Equal(0, await RequestFieldSettingsService.ResetPatientPrefixAsync(superAdmin), "Nothing was moved when the head was chosen.");
            Equal(0L, await PrefixRowsAsync(connection), "A reset takes the stored head out again.");
            Equal(PatientIdentifier.OrganizationPrefix, await RequestFieldSettingsService.ReadPatientPrefixAsync());
            // A row written by some other hand is not a head the workstation may issue, so it reads as the shipped one.
            await ExecuteAsync(connection, """
                INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES (@key, 'MS HC')
                ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
                """, ("@key", RequestFieldSettingsService.PatientPrefixSettingKey));
            Equal(PatientIdentifier.OrganizationPrefix, await RequestFieldSettingsService.ReadPatientPrefixAsync(),
                "A stored head the application cannot use falls back to the shipped one.");
            var stranded = await HeadedAsync(connection, PatientIdentifier.OrganizationPrefix);
            var replaced = await RequestFieldSettingsService.SavePatientPrefixAsync(superAdmin, "RHU");
            Equal(stranded, (long)replaced, "A fresh head reports the identifiers it moved under the head the page reads.");
            Equal("RHU", await RequestFieldSettingsService.ReadPatientPrefixAsync(), "A fresh head replaces the unusable row.");
            Equal(replaced, await RequestFieldSettingsService.ResetPatientPrefixAsync(superAdmin), "The reset moves them back.");
            await ClearPrefixAsync(connection);
        });

        await runner.RunAsync("Request fields: a new head moves every Patient ID this workstation saved", async () =>
        {
            await ClearPrefixAsync(connection);
            var first = await LabRequestService.CreateAsync(Request(staff));
            var second = await LabRequestService.CreateAsync(Request(staff));
            var shipped = PatientIdentifier.OrganizationPrefix + "-";
            Check(first.PatientId.StartsWith(shipped, StringComparison.Ordinal) && second.PatientId.StartsWith(shipped, StringComparison.Ordinal),
                "A request entered before the change carries the shipped head.");
            // An identifier that came into the database under another clinic's head was issued there, so it is not this
            // workstation's to move.
            await InsertIdentifierAsync(connection, "OTHR-LABURIA-000001");
            Equal(2L, await HeadedAsync(connection, shipped));
            var auditBefore = Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"));
            Equal(2, await RequestFieldSettingsService.SavePatientPrefixAsync(superAdmin, "MSHC"),
                "The save answers with the identifiers it re-headed.");
            Equal(0L, await HeadedAsync(connection, shipped), "No saved identifier keeps the head the workstation left behind.");
            Equal(2L, await HeadedAsync(connection, "MSHC"));
            Equal(1L, await HeadedAsync(connection, "OTHR"), "A re-head reaches the identifiers of this workstation only.");
            Equal(first.PatientId[shipped.Length..], await SegmentAsync(connection, first.EntryId, "MSHC-"),
                "Only the head of a re-headed identifier moves.");
            Equal(second.PatientId[shipped.Length..], await SegmentAsync(connection, second.EntryId, "MSHC-"),
                "Only the head of a re-headed identifier moves.");
            Equal(Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(DISTINCT PatientId) FROM laboratoryrequest;")),
                Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM laboratoryrequest;")),
                "Re-heading one head onto another cannot hand two requests the same identifier.");
            var later = await LabRequestService.CreateAsync(Request(staff));
            Check(later.PatientId.StartsWith("MSHC-", StringComparison.Ordinal),
                "A request entered after the change is issued under the chosen head: " + later.PatientId);
            var preview = await LabRequestService.GetNextPatientIdAsync("LABHEMA", staff);
            Check(preview.StartsWith("MSHC-", StringComparison.Ordinal),
                "The request page previews the head the workstation issues now: " + preview);
            Equal(3, await RequestFieldSettingsService.ResetPatientPrefixAsync(superAdmin), "A reset moves every identifier back.");
            Equal(3L, await HeadedAsync(connection, shipped), "Every identifier this workstation issued stands under the shipped head again.");
            Equal(first.PatientId, await IdentifierAsync(connection, first.EntryId), "A moved identifier returns the segment it was issued with.");
            Equal(second.PatientId, await IdentifierAsync(connection, second.EntryId));
            Equal(0L, await HeadedAsync(connection, "MSHC"));
            Equal(1L, await HeadedAsync(connection, "OTHR"), "A reset leaves an identifier of another clinic where it stands.");
            Equal(auditBefore + 3, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;")),
                "A head is audited once going out and once coming back, beside the entry saved between them.");
            await DeleteEntriesAsync(connection, first.EntryId, second.EntryId, later.EntryId);
            await ExecuteAsync(connection, "DELETE FROM laboratoryrequest WHERE PatientId = @patientId;",
                ("@patientId", "OTHR-LABURIA-000001"));
            await ClearPrefixAsync(connection);
        });

        await runner.RunAsync("Request fields: only the vendor super.admin account may move the Patient ID head", async () =>
        {
            await ClearPrefixAsync(connection);
            var created = await LabRequestService.CreateAsync(Request(staff));
            var auditBefore = Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"));
            var identifiers = await IdentifiersAsync(connection);
            foreach (var actor in denied)
            {
                var error = await RejectAsync<InvalidOperationException>(() => RequestFieldSettingsService.SavePatientPrefixAsync(actor, "MSHC"));
                Check(error.Message.Contains("super.admin", StringComparison.Ordinal),
                    "The refusal names the account that may change the head: " + error.Message);
                await RejectAsync<InvalidOperationException>(() => RequestFieldSettingsService.ResetPatientPrefixAsync(actor));
            }
            Equal(0L, await PrefixRowsAsync(connection), "A refused change stores no head.");
            Equal(PatientIdentifier.OrganizationPrefix, await RequestFieldSettingsService.ReadPatientPrefixAsync());
            Equal(identifiers, await IdentifiersAsync(connection), "A refused change leaves every saved identifier standing.");
            Equal(auditBefore, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;")),
                "A refused head change is not audited as one.");
            await DeleteEntriesAsync(connection, created.EntryId);
        });

        await runner.RunAsync("Request fields: a head another identifier already carries is refused with a reason", async () =>
        {
            await ClearPrefixAsync(connection);
            var created = await LabRequestService.CreateAsync(Request(staff));
            var shipped = PatientIdentifier.OrganizationPrefix + "-";
            await InsertIdentifierAsync(connection, "MSHC-" + created.PatientId[shipped.Length..]);
            var auditBefore = Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"));
            var identifiers = await IdentifiersAsync(connection);
            var error = await RejectAsync<InvalidOperationException>(() => RequestFieldSettingsService.SavePatientPrefixAsync(superAdmin, "MSHC"));
            Check(error.Message.Contains("MSHC", StringComparison.Ordinal), "The refusal names the head that is already taken: " + error.Message);
            Check(error.Message.Contains("Choose another start", StringComparison.Ordinal) || error.Message.Contains("delete that request", StringComparison.Ordinal),
                "The refusal must say what the vendor can do next: " + error.Message);
            Equal(0L, await PrefixRowsAsync(connection), "A refused head change stores nothing.");
            Equal(PatientIdentifier.OrganizationPrefix, await RequestFieldSettingsService.ReadPatientPrefixAsync());
            Equal(identifiers, await IdentifiersAsync(connection), "A refused head change moved no identifier halfway and left it there.");
            Equal(auditBefore, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;")));
            await ExecuteAsync(connection, "DELETE FROM laboratoryrequest WHERE PatientId = @patientId;",
                ("@patientId", "MSHC-" + created.PatientId[shipped.Length..]));
            await DeleteEntriesAsync(connection, created.EntryId);
        });

        await runner.RunAsync("Request fields: the Patient ID head stands apart from the page wordings", async () =>
        {
            await ClearPrefixAsync(connection);
            Check(!RequestFieldSettingsService.PatientPrefixSettingKey.StartsWith("patient_request_field.", StringComparison.Ordinal),
                "The head of an identifier is stored outside the wordings of the request page.");
            var created = await LabRequestService.CreateAsync(Request(staff));
            Equal(1, await RequestFieldSettingsService.SavePatientPrefixAsync(superAdmin, "MSHC"), "The fixture identifier is the one moved.");
            Equal(1, await RequestFieldSettingsService.SaveAsync(superAdmin,
                new Dictionary<string, string?> { ["letterhead.clinic"] = "Malungon RHU Annex" }));
            var stored = await RequestFieldSettingsService.ReadAsync(staff);
            Check(!stored.ContainsKey(RequestFieldSettingsService.PatientPrefixSettingKey),
                "The head of an identifier is not a wording of the request page.");
            Equal(1, await RequestFieldSettingsService.ResetLetterheadAsync(superAdmin));
            Equal("MSHC", await RequestFieldSettingsService.ReadPatientPrefixAsync(),
                "Resetting the letterhead leaves the chosen Patient ID head standing.");
            Equal(1L, await PrefixRowsAsync(connection));
            Equal(1, await RequestFieldSettingsService.ResetPatientPrefixAsync(superAdmin));
            Equal(PatientIdentifier.OrganizationPrefix, await RequestFieldSettingsService.ReadPatientPrefixAsync());
            Equal(created.PatientId, await IdentifierAsync(connection, created.EntryId));
            await ExecuteAsync(connection, "DELETE FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = 'patient_request_field.';");
            await DeleteEntriesAsync(connection, created.EntryId);
            await ClearPrefixAsync(connection);
        });

        await runner.RunAsync("Request fields: barangay and municipality share one Sarangani catalog", () =>
        {
            Equal(7, SaranganiGeography.Municipalities.Length);
            var expected = new[]
            {
                "Alabel, Sarangani Province 9501", "Maasim, Sarangani Province 9502", "Malungon, Sarangani Province 9503",
                "Kiamba, Sarangani Province 9514", "Maitum, Sarangani Province 9515", "Malapatan, Sarangani Province 9516",
                "Glan, Sarangani Province 9517"
            };
            Check(SaranganiGeography.Items.SequenceEqual(expected), "The municipality dropdown must keep the province and its zip code.");
            foreach (var item in expected)
            {
                Check(SaranganiGeography.IsKnownMunicipality(item), "A shipped municipality entry stopped being recognised: " + item);
                Equal(item, SaranganiGeography.Item(SaranganiGeography.NameOf(item)), "Completing a bare town must return its own entry.");
            }
            Equal("Malungon", SaranganiGeography.NameOf("Malungon, Sarangani Province 9503"), "A town must be read from in front of the province.");
            Equal("Smoke Municipality", SaranganiGeography.NameOf("Smoke Municipality"), "A town outside the province keeps the text as typed.");
            Check(!SaranganiGeography.IsKnownMunicipality("Smoke Municipality"), "A town outside the catalog must not be treated as known.");
            Check(!SaranganiGeography.IsKnownMunicipality(string.Empty), "An empty town is not a municipality.");
            Equal("Malungon, Sarangani Province 9503", SaranganiGeography.Item("malungon"), "A town is completed whatever case it is typed in.");
            Equal("Kiamba", SaranganiGeography.NameOf(SaranganiGeography.Item("Kiamba, Sarangani Province 9514")));
        });
        await runner.RunAsync("Request fields: every barangay of the province is listed under its own town", () =>
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["Alabel"] = 13, ["Glan"] = 31, ["Kiamba"] = 19, ["Maasim"] = 16,
                ["Maitum"] = 19, ["Malapatan"] = 12, ["Malungon"] = 31
            };
            foreach (var (name, count) in counts)
            {
                var barangays = SaranganiGeography.BarangaysOf(name);
                Equal(count, barangays.Count, $"{name} does not list the barangays of the reference:");
                Check(barangays.All(barangay => SaranganiGeography.OwnersOf(barangay).Contains(name, StringComparer.Ordinal)),
                    $"{name} offers a barangay that does not belong to it.");
                Check(barangays.Distinct(StringComparer.OrdinalIgnoreCase).Count() == barangays.Count, $"{name} lists a barangay twice.");
            }
            Equal(counts.Values.Sum(), counts.Keys.SelectMany(name => SaranganiGeography.BarangaysOf(name)).Count(),
                "The seven towns together must hold every barangay of the reference.");
            Equal(141, counts.Values.Sum());
            var shared = counts.Keys.SelectMany(name => SaranganiGeography.BarangaysOf(name))
                .GroupBy(barangay => barangay, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1).ToList();
            Check(shared.Count == 1 && shared[0].Key.Equals("Poblacion", StringComparison.OrdinalIgnoreCase),
                "Poblacion is the one barangay name the reference repeats, so it must stay the only shared entry.");
            Equal(6, SaranganiGeography.OwnersOf("Poblacion").Count, "Six towns of the reference own a Poblacion.");
            Equal(136, SaranganiGeography.AllBarangays().Count, "The union must count a shared name once.");
            Check(SaranganiGeography.BarangaysOf("Malungon").Contains("Poblacion", StringComparer.OrdinalIgnoreCase),
                "Malungon's own Poblacion must stay in its list.");
            foreach (var spelling in new[] { "Blaan", "B'Laan", "J.P. Laurel", "J. P. Laurel" })
                Check(SaranganiGeography.OwnersOf(spelling).SequenceEqual(new[] { "Malungon" }),
                    $"A barangay written the older way must still answer to Malungon: {spelling}");
        });
        await runner.RunAsync("Request fields: a barangay names one town and a town names its barangays", () =>
        {
            Equal("Alabel", SaranganiGeography.ResolveMunicipality("Bagacay", "Malungon"),
                "A barangay of one town must move the entry to that town.");
            Equal("Glan", SaranganiGeography.ResolveMunicipality("Poblacion", "Glan, Sarangani Province 9517"),
                "A shared barangay keeps the town that was already chosen.");
            Check(SaranganiGeography.OwnersOf("Poblacion").Count > 1, "Poblacion must stay known as a shared barangay name.");
            Check(SaranganiGeography.ResolveMunicipality("Poblacion", "Maitum, Sarangani Province 9515") is null,
                "A shared barangay must not pick a town the operator never chose.");
            Check(SaranganiGeography.ResolveMunicipality("Smoke Poblacion", "Malungon") is null,
                "A barangay outside the catalog must not move the town.");
            Check(SaranganiGeography.ResolveMunicipality(string.Empty, "Malungon") is null, "An empty barangay names no town.");
            Equal(31, SaranganiGeography.BarangaysOf("Glan, Sarangani Province 9517").Count,
                "Choosing a town must leave only its own barangays to pick from.");
            Equal(SaranganiGeography.AllBarangays().Count, SaranganiGeography.BarangaysOf("Smoke Municipality").Count,
                "A town outside the province must keep every barangay selectable.");
            Equal(SaranganiGeography.AllBarangays().Count, SaranganiGeography.BarangaysOf(string.Empty).Count,
                "An empty town must keep every barangay selectable.");
        });
        await runner.RunAsync("Request fields: only a barangay that provably belongs elsewhere is reported", () =>
        {
            var malungon = SaranganiGeography.Item("Malungon");
            var glan = SaranganiGeography.Item("Glan");
            Check(SaranganiGeography.IsMismatch("Bagacay", malungon), "A barangay of another town must be reported.");
            Check(!SaranganiGeography.IsMismatch("Bagacay", SaranganiGeography.Item("Alabel")), "The owning town must be accepted.");
            Check(!SaranganiGeography.IsMismatch("Poblacion", glan), "A shared barangay belongs to Glan as much as to Malungon.");
            Check(SaranganiGeography.IsMismatch("Poblacion", SaranganiGeography.Item("Maitum")), "Maitum has no Poblacion of its own.");
            Check(!SaranganiGeography.IsMismatch("Smoke Poblacion", malungon), "A name the catalog does not know must never be refused.");
            Check(!SaranganiGeography.IsMismatch(string.Empty, malungon), "An empty barangay is missing, not misplaced.");
            Check(!SaranganiGeography.IsMismatch("Bagacay", "Smoke Municipality"), "A town outside the province cannot be contradicted.");
            Check(!SaranganiGeography.IsMismatch("B'Laan", malungon), "The apostrophe spelling must not be sent away.");
            Check(SaranganiGeography.IsMismatch("Blaan", glan), "The older spelling still belongs to Malungon alone.");
            Check(SaranganiGeography.IsMismatch("Upper Mainit", SaranganiGeography.Item("Kiamba")), "A Malungon barangay must not pass in Kiamba.");
            Check(!SaranganiGeography.IsMismatch("Upper Mainit", malungon), "The same barangay must pass in its own town.");
        });
        Console.WriteLine($"Request fields workflow: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
    }

    private static async Task<int> UserAsync(SqliteConnection connection, string role, string status = "Active")
    {
        var name = "fields_" + Guid.NewGuid().ToString("N");
        using var command = new SqliteCommand("""
            INSERT INTO Users (Username, FirstName, LastName, EmailAddress, PasswordHash, RoleId, AccountStatus)
            SELECT @name, 'Fields', 'Fixture', @email, 'not-a-login-hash', RoleId, @status
            FROM Roles WHERE RoleName = @role RETURNING Id;
            """, connection);
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.AddWithValue("@email", name + "@example.invalid");
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@role", role);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static LabRequest Request(int creator) => new()
    {
        CreatedByUserId = creator, LaboratoryCode = "LABCLCH", FirstName = "Fixture", LastName = "Patient",
        PatientAddress = "Isolated test address", DateOfBirth = new DateTime(2000, 1, 1), Sex = "Female", CivilStatus = "Single",
        PhysicianId = "Fixture physician", Specimen = "Blood", DateTimeReceived = new DateTime(2026, 1, 1, 9, 15, 0),
        Results = [new() { Test = "Fixture test", Result = "4", Unit = "mg/dL", ReferenceRange = "1-3", LowerLimit = "1", UpperLimit = "3" }]
    };

    private static Task ClearPrefixAsync(SqliteConnection connection) =>
        ExecuteAsync(connection, "DELETE FROM ApplicationSettings WHERE SettingKey = @key;",
            ("@key", RequestFieldSettingsService.PatientPrefixSettingKey));

    private static async Task<long> PrefixRowsAsync(SqliteConnection connection) =>
        Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey = @key;",
            ("@key", RequestFieldSettingsService.PatientPrefixSettingKey)));

    private static async Task<long> HeadedAsync(SqliteConnection connection, string head)
    {
        var withDash = head.EndsWith('-') ? head : head + "-";
        return Convert.ToInt64(await ScalarAsync(connection,
            "SELECT COUNT(*) FROM laboratoryrequest WHERE substr(PatientId, 1, @length) = @head;",
            ("@length", withDash.Length), ("@head", withDash)));
    }

    private static async Task<string> IdentifierAsync(SqliteConnection connection, int entryId) =>
        Convert.ToString(await ScalarAsync(connection, "SELECT PatientId FROM laboratoryrequest WHERE EntryId = @entryId;",
            ("@entryId", entryId))) ?? string.Empty;

    /// <summary>The identifier behind a head, which is the part a re-head must never touch.</summary>
    private static async Task<string> SegmentAsync(SqliteConnection connection, int entryId, string head) =>
        Convert.ToString(await ScalarAsync(connection, "SELECT substr(PatientId, @from) FROM laboratoryrequest WHERE EntryId = @entryId;",
            ("@from", head.Length + 1), ("@entryId", entryId))) ?? string.Empty;

    private static async Task<string> IdentifiersAsync(SqliteConnection connection)
    {
        var lines = new List<string>();
        using var command = new SqliteCommand("SELECT EntryId, PatientId FROM laboratoryrequest ORDER BY EntryId;", connection);
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) lines.Add($"{reader.GetInt64(0)}|{reader.GetString(1)}");
        return string.Join('\n', lines);
    }

    // An identifier issued by another clinic, which no re-head of this workstation may move.
    private static Task InsertIdentifierAsync(SqliteConnection connection, string patientId) =>
        ExecuteAsync(connection, """
            INSERT INTO laboratoryrequest (PatientId, PatientName, PatientAddress, DateOfBirth, Sex, CivilStatus,
                PhysicianId, DateTimeReceived, Specimen, CreatedByUserId)
            VALUES (@patientId, 'Fixture Patient', 'Isolated test address', '2000-01-01', 'Female', 'Single',
                'Fixture physician', '2026-01-01 09:15:00', 'Blood', 1);
            """, ("@patientId", patientId));

    private static async Task DeleteEntriesAsync(SqliteConnection connection, params int[] entryIds)
    {
        foreach (var entryId in entryIds)
        {
            await ExecuteAsync(connection, "DELETE FROM LaboratoryRequestResult WHERE EntryId = @entryId;", ("@entryId", entryId));
            await ExecuteAsync(connection, "DELETE FROM laboratoryrequest WHERE EntryId = @entryId;", ("@entryId", entryId));
        }
    }

    private static string RequireIsolatedDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("MRHUMEDLIS_DATA_DIRECTORY");
        Check(!string.IsNullOrWhiteSpace(configured), "Run request field tests through the isolated workflow test runner.");
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured!));
        Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), Path.GetDirectoryName(directory));
        var name = Path.GetFileName(directory);
        Check(name.StartsWith("MRHUWorkflow_", StringComparison.Ordinal) && Guid.TryParseExact(name["MRHUWorkflow_".Length..], "N", out _),
            "Request field fixtures are allowed only in the disposable workflow database.");
        return directory;
    }

    private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = new SqliteCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return await command.ExecuteScalarAsync();
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = new SqliteCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Equal(object? expected, object? actual)
    {
        if (!Equals(expected, actual)) throw new InvalidOperationException($"Expected {expected}, got {actual}.");
    }

    private static void Equal(object? expected, object? actual, string message)
    {
        if (!Equals(expected, actual)) throw new InvalidOperationException($"{message} Expected {expected}, got {actual}.");
    }

    private static async Task<T> RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
