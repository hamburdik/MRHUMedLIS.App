using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

public static class SettingsWorkflowTests
{
    public static async Task<int> RunAsync()
    {
        var runner = new TestRunner();
        // Program configures this disposable database. Refuse to touch a configured installation.
        var isolatedDirectory = RequireIsolatedDirectory();
        var connectionString = AppConfig.ConnectionString;
        var databasePath = Path.GetFullPath(new SqliteConnectionStringBuilder(connectionString).DataSource);
        Equal(isolatedDirectory, Path.GetDirectoryName(databasePath));
        Equal(databasePath, Path.GetFullPath(new SqliteConnectionStringBuilder(AppConfig.LaboratoryEntryConnectionString).DataSource));
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        var permanent = Convert.ToInt32(await ScalarAsync(connection, """
            SELECT u.Id FROM Users AS u JOIN Roles AS r ON r.RoleId = u.RoleId
            WHERE u.Username COLLATE BINARY = @name AND u.AccountStatus = 'Active' AND r.RoleName = @role;
            """, ("@name", "mrhu.superuser"), ("@role", AccountRoles.Superuser)));
        Check(permanent > 0, "The isolated database must contain the seeded permanent Superuser.");
        var auditStart = Convert.ToInt64(await ScalarAsync(connection, "SELECT COALESCE(MAX(Id), 0) FROM ActivityLog;"));
        var permanentBefore = (await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM Users WHERE Id = @id;", ("@id", permanent))).ToJsonString();
        var schemaBefore = (await LabRequestTests.ReadRowsAsync(connection, "SELECT type, name, sql FROM sqlite_master ORDER BY type, name;")).ToJsonString();
        var versionBefore = await ScalarAsync(connection, "PRAGMA user_version;");
        var directory = Path.Combine(isolatedDirectory, "pdf-settings");
        Directory.CreateDirectory(directory);
        var users = new List<int>();
        var entries = new List<int>();
        var superAdmin = 0;
        var superAdminBefore = string.Empty;
        async Task<int> UserAsync(string role, string status = "Active", string? username = null)
        {
            var name = username ?? "settings_" + Guid.NewGuid().ToString("N");
            using var command = new SqliteCommand("""
                INSERT INTO Users (Username, FirstName, LastName, EmailAddress, PasswordHash, RoleId, AccountStatus)
                SELECT @name, 'Settings', 'Fixture', @email, 'not-a-login-hash', RoleId, @status
                FROM Roles WHERE RoleName = @role RETURNING Id;
                """, connection);
            command.Parameters.AddWithValue("@name", name);
            command.Parameters.AddWithValue("@email", name + "@example.invalid");
            command.Parameters.AddWithValue("@status", status);
            command.Parameters.AddWithValue("@role", role);
            var id = Convert.ToInt32(await command.ExecuteScalarAsync());
            users.Add(id);
            return id;
        }
        try
        {
            var admin = await UserAsync(AccountRoles.Administrator);
            var superuser = await UserAsync(AccountRoles.Superuser);
            var staff = await UserAsync(AccountRoles.Mls);
            var inactive = await UserAsync(AccountRoles.Administrator, "Inactive");
            var pending = await UserAsync(AccountRoles.Administrator, "Pending");
            var caseVariant = await UserAsync(AccountRoles.Superuser, username: "MRHU.SUPERUSER");
            var paddedVariant = await UserAsync(AccountRoles.Superuser, username: "mrhu.superuser ");
            // An upgraded workstation carries the name the predecessor seeded, and that account must keep its authority.
            var migratedVariant = await UserAsync(AccountRoles.Superuser, username: "mshc.superuser");
            var migratedCaseVariant = await UserAsync(AccountRoles.Superuser, username: "MSHC.SUPERUSER");
            var superAdminCaseVariant = await UserAsync(AccountRoles.Superuser, username: "SUPER.ADMIN");
            var superAdminPaddedVariant = await UserAsync(AccountRoles.Superuser, username: "super.admin ");
            var denied = new[] { staff, inactive, pending, 0, -1, int.MaxValue };
            var documents = AdministratorSettingsService.DefaultSaveDirectory;
            await runner.RunAsync("Settings: the vendor super.admin account is created on start, is idempotent and keeps its own credential", async () =>
            {
                await ExecuteAsync(connection, "DELETE FROM Users WHERE Username COLLATE BINARY = 'super.admin';");
                Equal(0L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM Users WHERE Username COLLATE BINARY = 'super.admin';")));
                DatabaseService.EnsurePermanentAccounts();
                DatabaseService.EnsurePermanentAccounts();
                Equal(1L, Convert.ToInt64(await ScalarAsync(connection, """
                    SELECT COUNT(*) FROM Users AS u JOIN Roles AS r ON r.RoleId = u.RoleId
                    WHERE u.Username COLLATE BINARY = 'super.admin' AND u.AccountStatus = 'Active'
                        AND r.RoleName = @role AND u.EmailAddress = 'super.admin@local.invalid';
                    """, ("@role", AccountRoles.Superuser))));
                var hash = Convert.ToString(await ScalarAsync(connection, "SELECT PasswordHash FROM Users WHERE Username COLLATE BINARY = 'super.admin';")) ?? "";
                Check(Regex.IsMatch(hash, @"\A\$2[aby]\$12\$[./A-Za-z0-9]{53}\z"), "The created account must carry a cost-12 BCrypt hash.");
                Check(hash != "$2a$12$IGR4bamPbo.fL5BQsrdmYuX9q0rPbO2v1x8MCBsZFyMBH79puolO." && hash != "$2a$12$0TiByqhLMQM22f.PqZrjP.rN/TZoxAVuHgLvn4dF0hpGav0DgW/M.",
                    "The vendor credential must not be one of the public repository seed passwords.");
                superAdmin = Convert.ToInt32(await ScalarAsync(connection, "SELECT Id FROM Users WHERE Username COLLATE BINARY = 'super.admin';"));
                superAdminBefore = (await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM Users WHERE Id = @id;", ("@id", superAdmin))).ToJsonString();
                Equal(auditStart, Convert.ToInt64(await ScalarAsync(connection, "SELECT COALESCE(MAX(Id), 0) FROM ActivityLog;")));
            });
            var settingsActors = new[] { permanent, superAdmin, admin, superuser, caseVariant, paddedVariant, superAdminCaseVariant, superAdminPaddedVariant };
            await runner.RunAsync("Settings: an active Administrator or Superuser account can access and authorize Settings", async () =>
            {
                foreach (var id in settingsActors)
                {
                    Equal(true, await AdministratorSettingsService.CanAccessAsync(id));
                    await AdministratorSettingsService.AuthorizeAsync(id);
                }
                Equal(auditStart, Convert.ToInt64(await ScalarAsync(connection, "SELECT COALESCE(MAX(Id), 0) FROM ActivityLog;")));
            });
            await runner.RunAsync("Settings: laboratory staff, inactive, pending and missing actors are denied", async () =>
            {
                foreach (var id in denied)
                {
                    Equal(false, await AdministratorSettingsService.CanAccessAsync(id));
                    await RejectAsync<InvalidOperationException>(() => AdministratorSettingsService.AuthorizeAsync(id));
                }
                Equal(auditStart, Convert.ToInt64(await ScalarAsync(connection, "SELECT COALESCE(MAX(Id), 0) FROM ActivityLog;")));
            });
            await runner.RunAsync("Settings: only the seeded mrhu.superuser, the migrated mshc.superuser and super.admin may revoke a workstation license", async () =>
            {
                var unprivileged = new[] { admin, superuser, caseVariant, paddedVariant, migratedCaseVariant, superAdminCaseVariant, superAdminPaddedVariant, staff };
                foreach (var id in unprivileged)
                    await RejectAsync<InvalidOperationException>(() => LicenseService.DeactivateAsync(id));
                Equal(true, await AdministratorSettingsService.IsPermanentSuperuserAsync(permanent));
                Equal(true, await AdministratorSettingsService.IsPermanentSuperuserAsync(migratedVariant));
                Equal(true, await AdministratorSettingsService.IsPermanentSuperuserAsync(superAdmin));
                foreach (var id in unprivileged.Concat(denied))
                    Equal(false, await AdministratorSettingsService.IsPermanentSuperuserAsync(id));
                // The name alone is not the gate: a seeded account demoted to Administrator still keeps Settings but cannot revoke.
                var administratorRole = Convert.ToInt32(await ScalarAsync(connection, "SELECT RoleId FROM Roles WHERE RoleName = @role;", ("@role", AccountRoles.Administrator)));
                foreach (var seeded in new[] { permanent, migratedVariant, superAdmin })
                {
                    var originalRole = Convert.ToInt32(await ScalarAsync(connection, "SELECT RoleId FROM Users WHERE Id = @id;", ("@id", seeded)));
                    try
                    {
                        await ExecuteAsync(connection, "UPDATE Users SET RoleId = @role WHERE Id = @id;", ("@role", administratorRole), ("@id", seeded));
                        Equal(true, await AdministratorSettingsService.CanAccessAsync(seeded));
                        Equal(false, await AdministratorSettingsService.IsPermanentSuperuserAsync(seeded));
                        await RejectAsync<InvalidOperationException>(() => LicenseService.DeactivateAsync(seeded));
                    }
                    finally { await ExecuteAsync(connection, "UPDATE Users SET RoleId = @role WHERE Id = @id;", ("@role", originalRole), ("@id", seeded)); }
                }
                Equal(auditStart, Convert.ToInt64(await ScalarAsync(connection, "SELECT COALESCE(MAX(Id), 0) FROM ActivityLog;")));
            });
            await runner.RunAsync("super.admin page: only the active super.admin account may open it", async () =>
            {
                Equal(true, await AdministratorSettingsService.IsSuperAdminAsync(superAdmin));
                await AdministratorSettingsService.AuthorizeSuperAdminAsync(superAdmin);
                foreach (var id in new[] { permanent, admin, superuser, caseVariant, paddedVariant, superAdminCaseVariant, superAdminPaddedVariant }.Concat(denied))
                {
                    Equal(false, await AdministratorSettingsService.IsSuperAdminAsync(id));
                    await RejectAsync<InvalidOperationException>(() => AdministratorSettingsService.AuthorizeSuperAdminAsync(id));
                }
                var originalRole = Convert.ToInt32(await ScalarAsync(connection, "SELECT RoleId FROM Users WHERE Id = @id;", ("@id", superAdmin)));
                var originalStatus = Convert.ToString(await ScalarAsync(connection, "SELECT AccountStatus FROM Users WHERE Id = @id;", ("@id", superAdmin)))!;
                var administratorRole = Convert.ToInt32(await ScalarAsync(connection, "SELECT RoleId FROM Roles WHERE RoleName = @role;", ("@role", AccountRoles.Administrator)));
                try
                {
                    await ExecuteAsync(connection, "UPDATE Users SET RoleId = @role WHERE Id = @id;", ("@role", administratorRole), ("@id", superAdmin));
                    Equal(false, await AdministratorSettingsService.IsSuperAdminAsync(superAdmin));
                    await RejectAsync<InvalidOperationException>(() => AdministratorSettingsService.AuthorizeSuperAdminAsync(superAdmin));
                    await ExecuteAsync(connection, "UPDATE Users SET RoleId = @role, AccountStatus = 'Inactive' WHERE Id = @id;", ("@role", originalRole), ("@id", superAdmin));
                    Equal(false, await AdministratorSettingsService.IsSuperAdminAsync(superAdmin));
                    await RejectAsync<InvalidOperationException>(() => AdministratorSettingsService.AuthorizeSuperAdminAsync(superAdmin));
                }
                finally
                {
                    await ExecuteAsync(connection, "UPDATE Users SET RoleId = @role, AccountStatus = @status WHERE Id = @id;",
                        ("@role", originalRole), ("@status", originalStatus), ("@id", superAdmin));
                }
                Equal(true, await AdministratorSettingsService.IsSuperAdminAsync(superAdmin));
                Equal(auditStart, Convert.ToInt64(await ScalarAsync(connection, "SELECT COALESCE(MAX(Id), 0) FROM ActivityLog;")));
            });
            await runner.RunAsync("Settings: default PDF location is Documents\\MRHUMedLIS for laboratory staff and administrators", async () =>
            {
                foreach (var id in new[] { permanent, admin, superuser, staff })
                    Equal(documents, await AdministratorSettingsService.GetPdfDirectoryAsync(id));
            });
            await runner.RunAsync("Settings: chosen PDF root persists in SQLite and is shared with MLS", async () =>
            {
                await AdministratorSettingsService.SavePdfDirectoryAsync(permanent, directory);
                foreach (var id in new[] { staff, superuser, admin })
                    Equal(Path.GetFullPath(directory), await AdministratorSettingsService.GetPdfDirectoryAsync(id));
                using var query = new SqliteCommand("SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = 'PdfOutputDirectory';", connection);
                Equal(Path.GetFullPath(directory), await query.ExecuteScalarAsync());
                var file = LabReportFiles.SuggestPdfPath(await AdministratorSettingsService.GetPdfDirectoryAsync(staff), new DateTime(2026, 10, 23), "Fixture_LABCLCH");
                Equal(Path.Combine(directory, "October 2026", "10232026", "Fixture_LABCLCH.pdf"), file);
            });
            await runner.RunAsync("Settings: changing the root leaves existing PDF files untouched", async () =>
            {
                var existing = Path.Combine(directory, "existing.pdf");
                await File.WriteAllTextAsync(existing, "fixture content");
                var next = Path.Combine(directory, "new destination");
                Directory.CreateDirectory(next);
                await AdministratorSettingsService.SavePdfDirectoryAsync(permanent, next);
                Equal("fixture content", await File.ReadAllTextAsync(existing));
                Equal(next, await AdministratorSettingsService.GetPdfDirectoryAsync(admin));
            });
            await runner.RunAsync("Settings: laboratory staff, inactive, pending and missing accounts cannot change or reset the destination", async () =>
            {
                var before = await AdministratorSettingsService.GetPdfDirectoryAsync(admin);
                foreach (var id in denied)
                {
                    await RejectAsync<InvalidOperationException>(() => AdministratorSettingsService.SavePdfDirectoryAsync(id, directory));
                    await RejectAsync<InvalidOperationException>(() => AdministratorSettingsService.ResetPdfDirectoryAsync(id));
                }
                Equal(before, await AdministratorSettingsService.GetPdfDirectoryAsync(admin));
            });
            await runner.RunAsync("Settings: inactive, pending and missing accounts cannot read PDF settings", async () =>
            {
                foreach (var id in new[] { inactive, pending, 0, -1 })
                    await RejectAsync<InvalidOperationException>(() => AdministratorSettingsService.GetPdfDirectoryAsync(id));
            });
            await runner.RunAsync("Settings: monitoring columns default on and remember one machine-wide choice", async () =>
            {
                Equal(true, await AdministratorSettingsService.GetMonitoringColumnsAsync(staff));
                await AdministratorSettingsService.SaveMonitoringColumnsAsync(staff, false);
                Equal(false, await AdministratorSettingsService.GetMonitoringColumnsAsync(admin));
                using (var query = new SqliteCommand("SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = 'LaboratoryMonitoringColumns';", connection))
                    Equal("0", await query.ExecuteScalarAsync());
                await AdministratorSettingsService.SaveMonitoringColumnsAsync(permanent, true);
                Equal(true, await AdministratorSettingsService.GetMonitoringColumnsAsync(superuser));
                using (var query = new SqliteCommand("SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = 'LaboratoryMonitoringColumns';", connection))
                    Equal("1", await query.ExecuteScalarAsync());
            });
            await runner.RunAsync("Settings: inactive, pending and missing accounts cannot read or save monitoring columns", async () =>
            {
                foreach (var id in new[] { inactive, pending, 0, -1 })
                {
                    await RejectAsync<InvalidOperationException>(() => AdministratorSettingsService.GetMonitoringColumnsAsync(id));
                    await RejectAsync<InvalidOperationException>(() => AdministratorSettingsService.SaveMonitoringColumnsAsync(id, false));
                }
                Equal(true, await AdministratorSettingsService.GetMonitoringColumnsAsync(staff));
            });
            await runner.RunAsync("Settings: invalid or unavailable folders never replace the saved destination", async () =>
            {
                var before = await AdministratorSettingsService.GetPdfDirectoryAsync(admin);
                await RejectAsync<ArgumentException>(() => AdministratorSettingsService.SavePdfDirectoryAsync(permanent, "relative-folder"));
                await RejectAsync<ArgumentException>(() => AdministratorSettingsService.SavePdfDirectoryAsync(permanent, ""));
                await RejectAsync<DirectoryNotFoundException>(() => AdministratorSettingsService.SavePdfDirectoryAsync(permanent, Path.Combine(directory, "missing")));
                Equal(before, await AdministratorSettingsService.GetPdfDirectoryAsync(admin));
            });
            await runner.RunAsync("Settings: reset restores Documents\\MRHUMedLIS and setting updates are audited", async () =>
            {
                await AdministratorSettingsService.ResetPdfDirectoryAsync(permanent);
                Equal(documents, await AdministratorSettingsService.GetPdfDirectoryAsync(staff));
                var log = await AuditService.GetEntriesAsync(admin);
                Equal(2, log.Count(entry => entry.Action == "PdfSaveFolderUpdated"));
                Equal(1, log.Count(entry => entry.Action == "PdfSaveFolderReset"));
                Equal(3L, Convert.ToInt64(await ScalarAsync(connection, """
                    SELECT COUNT(*) FROM ActivityLog WHERE Id > @start AND ActorUserId = @actor
                        AND ActorUsername = 'mrhu.superuser' AND Action IN ('PdfSaveFolderUpdated', 'PdfSaveFolderReset');
                    """, ("@start", auditStart), ("@actor", permanent))));
            });
            await runner.RunAsync("Settings: an active administrator saves and resets the PDF destination too", async () =>
            {
                await AdministratorSettingsService.SavePdfDirectoryAsync(admin, directory);
                Equal(Path.GetFullPath(directory), await AdministratorSettingsService.GetPdfDirectoryAsync(staff));
                await AdministratorSettingsService.ResetPdfDirectoryAsync(admin);
                Equal(documents, await AdministratorSettingsService.GetPdfDirectoryAsync(staff));
                Equal(1L, Convert.ToInt64(await ScalarAsync(connection, """
                    SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId = @actor AND Action = 'PdfSaveFolderUpdated';
                    """, ("@actor", admin))));
            });
            await ResultTestsAsync(runner, connection, permanent, admin, staff, denied, entries, directory);
            await OverdueAlertTestsAsync(runner, connection, permanent, staff, inactive, entries);
            await runner.RunAsync("Settings: seeded credentials, account data and schema remain unchanged", async () =>
            {
                Equal(permanentBefore, (await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM Users WHERE Id = @id;", ("@id", permanent))).ToJsonString());
                Equal(superAdminBefore, (await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM Users WHERE Id = @id;", ("@id", superAdmin))).ToJsonString());
                Equal(schemaBefore, (await LabRequestTests.ReadRowsAsync(connection, "SELECT type, name, sql FROM sqlite_master ORDER BY type, name;")).ToJsonString());
                Equal(versionBefore, await ScalarAsync(connection, "PRAGMA user_version;"));
            });
        }
        finally
        {
            foreach (var id in entries)
                await ExecuteAsync(connection, "DELETE FROM ActivityLog WHERE EntryId = @id; DELETE FROM laboratoryrequest WHERE EntryId = @id;", ("@id", id));
            foreach (var id in users)
                await ExecuteAsync(connection, """
                    DELETE FROM ActivityLog WHERE ActorUserId = @id;
                    DELETE FROM LaboratoryRequestSerial WHERE CreatedByUserId = @id;
                    DELETE FROM Users WHERE Id = @id;
                    """, ("@id", id));
            await ExecuteAsync(connection, "DELETE FROM ActivityLog WHERE ActorUserId = @actor AND Id > @start;", ("@actor", permanent), ("@start", auditStart));
            Directory.Delete(directory, recursive: true);
        }
        Console.WriteLine($"Settings: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
    }

    private static async Task ResultTestsAsync(TestRunner runner, SqliteConnection connection, int permanent, int admin, int staff,
        int[] denied, List<int> entries, string directory)
    {
        async Task<LabEntryRecord> FixtureAsync(string code = "LABCLCH", List<LabTestRow>? rows = null, bool signed = false)
        {
            var id = await CreateEntryAsync(connection, staff, entries.Count + 1, code, rows ?? DefaultRows(), signed);
            entries.Add(id);
            return await LabAdminService.GetEntryAsync(staff, id);
        }

        await runner.RunAsync("Settings results: stable revisions, exact editable values and encoded report output persist", async () =>
        {
            var entry = await FixtureAsync();
            Check(!string.IsNullOrWhiteSpace(entry.ResultsRevision), "GetEntryAsync must load a saved-results revision.");
            Equal(entry.ResultsRevision, (await LabAdminService.GetEntryAsync(permanent, entry.EntryId)).ResultsRevision);
            var before = await SnapshotAsync(connection, entry.EntryId);
            const string unsafeText = " <script>alert(\"x\")</script><img src='https://invalid.test'>&\n ";
            var draft = CopyRows(entry.Results);
            draft[0].Result = "Result" + unsafeText;
            draft[0].Description = "Description" + unsafeText;
            draft[0].AfbField = "AFB" + unsafeText;
            Equal(true, await LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, draft));
            var saved = await LabAdminService.GetEntryAsync(staff, entry.EntryId);
            EqualRows(draft, saved.Results);
            Check(saved.ResultsRevision != entry.ResultsRevision, "Changed results must invalidate the old revision.");
            var html = LabReportHtml.Build(saved);
            foreach (var value in new[] { draft[0].Result, draft[0].Description, draft[0].AfbField })
                Check(html.Contains(WebUtility.HtmlEncode(value), StringComparison.Ordinal), "Saved editable text must be encoded, not truncated.");
            Check(!html.Contains("<script", StringComparison.OrdinalIgnoreCase) && !html.Contains("<img src='https", StringComparison.OrdinalIgnoreCase), "Saved text cannot become markup.");
            var after = await SnapshotAsync(connection, entry.EntryId);
            Equal(before.Parent, after.Parent);
            Equal(before.Counters, after.Counters);
            Equal(before.Signatories, after.Signatories);
            Equal(WithoutColumns(before.Rows, "Result", "Description", "AfbField"), WithoutColumns(after.Rows, "Result", "Description", "AfbField"));
        });
        await runner.RunAsync("Settings results: custom saved FECALYSIS tests and RowNumber gaps are retained", async () =>
        {
            var entry = await FixtureAsync("LABSTOE",
            [
                new() { Section = "HISTORICAL MICROSCOPY", Test = "Custom <parasite> test", Result = "None", Unit = "/saved-field", ReferenceRange = "Saved & reference" },
                new() { Section = "HISTORICAL MICROSCOPY", Test = "Another custom test", Result = "Rare", Description = "Saved description" }
            ]);
            var before = await SnapshotAsync(connection, entry.EntryId);
            entry.Results[0].Result = "Observed & verified";
            entry.Results[1].Description = "Rechecked <custom>";
            Equal(true, await LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, entry.Results));
            var saved = await LabAdminService.GetEntryAsync(staff, entry.EntryId);
            EqualRows(entry.Results, saved.Results);
            var after = await SnapshotAsync(connection, entry.EntryId);
            Equal(before.Parent, after.Parent);
            Equal(before.Counters, after.Counters);
            Equal(WithoutColumns(before.Rows, "Result", "Description", "AfbField"), WithoutColumns(after.Rows, "Result", "Description", "AfbField"));
            var rows = JsonNode.Parse(after.Rows)!.AsArray();
            Equal(2, rows[0]!["RowNumber"]!.GetValue<int>());
            Equal(9, rows[1]!["RowNumber"]!.GetValue<int>());
            var html = LabReportHtml.Build(saved);
            foreach (var text in new[] { "FECALYSIS", "Custom &lt;parasite&gt; test", "Observed &amp; verified", "Rechecked &lt;custom&gt;", "/saved-field", "Saved &amp; reference" })
                Check(html.Contains(text, StringComparison.Ordinal), "Custom saved report detail is missing: " + text);
            Check(html.IndexOf("Custom &lt;parasite&gt; test", StringComparison.Ordinal) < html.IndexOf("Another custom test", StringComparison.Ordinal), "Saved order must not be replaced by template order.");
        });
        await runner.RunAsync("Settings results: historical LABHGB single-row entries do not acquire a current template", async () =>
        {
            var entry = await FixtureAsync("LABHGB", [new() { Test = "HEMOGLOBIN", Result = "12.0", Unit = "g/dL", LowerLimit = "11", UpperLimit = "16" }]);
            entry.Results[0].Result = "13.2";
            Equal(true, await LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, entry.Results));
            var saved = await LabAdminService.GetEntryAsync(staff, entry.EntryId);
            Equal("LABHGB", saved.LaboratoryCode);
            EqualRows(entry.Results, saved.Results);
            Check(LabReportHtml.Build(saved).Contains("13.2", StringComparison.Ordinal), "Historical result must render.");
        });
        await runner.RunAsync("Settings results: an immutable historical nonnumeric lower limit does not block unrelated corrections", async () =>
        {
            var rows = DefaultRows();
            rows[0].LowerLimit = "Historical qualitative limit";
            var entry = await FixtureAsync(rows: rows);
            Check(entry.Results[0].Validate() is not null, "The fixture must fail new-entry numeric-limit validation.");
            var before = await SnapshotAsync(connection, entry.EntryId);
            var draft = CopyRows(entry.Results);
            draft[1].Result = "Corrected unrelated result";
            Equal(true, await LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, draft));
            var saved = await LabAdminService.GetEntryAsync(staff, entry.EntryId);
            EqualRows(draft, saved.Results);
            Equal("Historical qualitative limit", saved.Results[0].LowerLimit);
            var after = await SnapshotAsync(connection, entry.EntryId);
            Equal(before.Parent, after.Parent);
            Equal(before.Signatories, after.Signatories);
            Equal(before.Counters, after.Counters);
            Equal(WithoutColumns(before.Rows, "Result"), WithoutColumns(after.Rows, "Result"));
        });
        await runner.RunAsync("Settings results: laboratory staff, inactive, pending and missing actors cannot edit", async () =>
        {
            var entry = await FixtureAsync(signed: true);
            var before = await SnapshotAsync(connection, entry.EntryId);
            var draft = CopyRows(entry.Results);
            draft[0].Result = "Changed";
            foreach (var actor in denied)
            {
                await RejectAsync<InvalidOperationException>(() => LabAdminService.UpdateResultsAsync(actor, entry.EntryId, entry.ResultsRevision, draft));
                await RejectAsync<InvalidOperationException>(() => LabAdminService.UpdateResultsAsync(actor, entry.EntryId, entry.ResultsRevision, entry.Results));
            }
            Equal(before, await SnapshotAsync(connection, entry.EntryId));
        });
        await runner.RunAsync("Settings results: an active administrator corrects a released entry and the change is audited", async () =>
        {
            var entry = await FixtureAsync(signed: true);
            Check(entry.DateTimeReleased is not null, "Fixture must be released.");
            entry.Results[0].Result = "Corrected by an administrator";
            Equal(true, await LabAdminService.UpdateResultsAsync(admin, entry.EntryId, entry.ResultsRevision, entry.Results));
            var saved = await LabAdminService.GetEntryAsync(staff, entry.EntryId);
            Equal("Corrected by an administrator", saved.Results[0].Result);
            Equal(null, saved.DateTimeReleased);
            Check(saved.ResultsRevision != entry.ResultsRevision, "An administrator correction must invalidate the old revision.");
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection, """
                SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId = @actor AND Action = 'LaboratoryResultsUpdated' AND EntryId = @entry;
                """, ("@actor", admin), ("@entry", entry.EntryId))));
        });
        await runner.RunAsync("Settings results: no-op retains release, signatures, revision, rows and all audit history", async () =>
        {
            var entry = await FixtureAsync(signed: true);
            var before = await SnapshotAsync(connection, entry.EntryId);
            Equal(false, await LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, CopyRows(entry.Results)));
            Equal(before, await SnapshotAsync(connection, entry.EntryId));
            Equal(entry.ResultsRevision, (await LabAdminService.GetEntryAsync(staff, entry.EntryId)).ResultsRevision);
        });
        await runner.RunAsync("Settings results: corrections clear release and signatures while recording the invalidation actor", async () =>
        {
            var entry = await FixtureAsync(signed: true);
            Check(entry.DateTimeReleased is not null && entry.Signatories.All(s => s.Signature is not null), "Fixture must be released and signed.");
            var before = await SnapshotAsync(connection, entry.EntryId);
            entry.Results[1].Result = "Corrected";
            Equal(true, await LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, entry.Results));
            var saved = await LabAdminService.GetEntryAsync(staff, entry.EntryId);
            Equal(null, saved.DateTimeReleased);
            Equal(entry.Signatories.Count, saved.Signatories.Count);
            Check(saved.Signatories.All(s => s.Signature is null), "Every saved signature blob must be NULL.");
            var after = await SnapshotAsync(connection, entry.EntryId);
            Equal(WithoutColumns(before.Parent, "DateTimeReleased"), WithoutColumns(after.Parent, "DateTimeReleased"));
            Equal(WithoutColumns(before.Signatories, "Signature", "UpdatedAt", "UpdatedByUserId"),
                WithoutColumns(after.Signatories, "Signature", "UpdatedAt", "UpdatedByUserId"));
            foreach (var signatory in JsonNode.Parse(after.Signatories)!.AsArray())
                Equal(permanent, signatory!["UpdatedByUserId"]!.GetValue<int>());
            Equal(before.Counters, after.Counters);
            Equal(WithoutColumns(before.Rows, "Result"), WithoutColumns(after.Rows, "Result"));
            var html = LabReportHtml.Build(saved);
            Check(html.Contains("Not yet released", StringComparison.Ordinal) && !html.Contains("image/jpeg;base64,", StringComparison.Ordinal), "Reprint must not show the former release or fixture signatures (logos remain).");
        });
        await runner.RunAsync("Settings results: row count, order and every immutable metadata field are enforced atomically", async () =>
        {
            var entry = await FixtureAsync(signed: true);
            var before = await SnapshotAsync(connection, entry.EntryId);
            foreach (var mutate in new Action<LabTestRow>[]
            {
                row => row.Section += "x", row => row.Test += "x", row => row.Unit += "x",
                row => row.ReferenceRange += "x", row => row.LowerLimit = "0", row => row.UpperLimit = "99"
            })
            {
                var draft = CopyRows(entry.Results);
                draft[0].Result = "Must not leak";
                mutate(draft[1]);
                await RejectAsync<ArgumentException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, draft));
                Equal(before, await SnapshotAsync(connection, entry.EntryId));
            }
            foreach (var draft in new[] { entry.Results.Take(1).ToList(), entry.Results.Concat(entry.Results.Take(1)).ToList(), entry.Results.AsEnumerable().Reverse().ToList() })
            {
                await RejectAsync<ArgumentException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, draft));
                Equal(before, await SnapshotAsync(connection, entry.EntryId));
            }
        });
        await runner.RunAsync("Settings results: missing rows and overlength editable fields never partially save", async () =>
        {
            var entry = await FixtureAsync(signed: true);
            var before = await SnapshotAsync(connection, entry.EntryId);
            await RejectAsync<ArgumentException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, null!));
            await RejectAsync<ArgumentException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, []));
            var missingRow = CopyRows(entry.Results);
            missingRow[1] = null!;
            await RejectAsync<ArgumentException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, missingRow));
            foreach (var mutate in new Action<LabTestRow>[]
            {
                row => row.Result = new string('R', 201), row => row.Description = new string('D', 501), row => row.AfbField = new string('A', 201)
            })
            {
                var draft = CopyRows(entry.Results);
                draft[0].Result = "Valid first-row change";
                mutate(draft[1]);
                await RejectAsync<ArgumentException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, draft));
                Equal(before, await SnapshotAsync(connection, entry.EntryId));
            }
        });
        foreach (var code in new[] { "LABHEMA", "LABHGB" })
            await runner.RunAsync($"Settings results: {code} validates the complete saved differential", async () =>
            {
                var entry = await FixtureAsync(code,
                [
                    new() { Test = "SEGMENTERS", Result = "0.60" },
                    new() { Test = "LYMPHOCYTES", Result = "0.30" },
                    new() { Test = "MONOCYTES", Result = "0.10" }
                ], signed: true);
                var before = await SnapshotAsync(connection, entry.EntryId);
                foreach (var invalid in new[] { "0.20", "-0.10", "1.10", "not numeric", "" })
                {
                    var draft = CopyRows(entry.Results);
                    draft[2].Result = invalid;
                    await RejectAsync<ArgumentException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, draft));
                    Equal(before, await SnapshotAsync(connection, entry.EntryId));
                }
                entry.Results[0].Result = "0.65";
                entry.Results[2].Result = "0.05";
                Equal(true, await LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, entry.Results));
                EqualRows(entry.Results, (await LabAdminService.GetEntryAsync(staff, entry.EntryId)).Results);
            });
        foreach (var code in new[] { "LABHEMA", "LABHGB" })
            foreach (var field in new[] { "Description", "Non-differential Result" })
                await runner.RunAsync($"Settings results: {code} {field} corrections do not validate an unchanged historical differential", async () =>
                {
                    var rows = LaboratoryCategory.All.Single(category => category.Code == code).CreateRows().ToList();
                    Equal(18, rows.Count);
                    rows.Single(row => row.Test == "Segmenters").Result = "0.60";
                    rows.Single(row => row.Test == "Lymphocytes").Result = "0.30";
                    rows.Single(row => row.Test == "Monocytes").Result = "0.2000";
                    var entry = await FixtureAsync(code, rows, signed: true);
                    Check(HematologyDifferential.Validate(entry.Results) is not null, "The saved full panel must have a historically invalid total.");
                    var draft = CopyRows(entry.Results);
                    if (field == "Description")
                        draft.Single(row => row.Test == "Monocytes").Description = "Corrected description only";
                    else
                        draft.Single(row => row.Test == "Hemoglobin").Result = "13.2";
                    Equal(true, await LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, draft));
                    var saved = await LabAdminService.GetEntryAsync(staff, entry.EntryId);
                    EqualRows(draft, saved.Results);
                    Equal("0.2000", saved.Results.Single(row => row.Test == "Monocytes").Result);
                    Check(HematologyDifferential.Validate(saved.Results) is not null, "Unrelated edits must not rewrite the historical differential.");
                    var before = await SnapshotAsync(connection, entry.EntryId);
                    saved.Results.Single(row => row.Test == "Segmenters").Result = "0.61";
                    await RejectAsync<ArgumentException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, saved.ResultsRevision, saved.Results));
                    Equal(before, await SnapshotAsync(connection, entry.EntryId));
                });
        await runner.RunAsync("Settings results: stale saved-result drafts, including an otherwise no-op draft, are rejected", async () =>
        {
            var entry = await FixtureAsync();
            var draft = CopyRows(entry.Results);
            draft[0].Result = "Newly saved result";
            Equal(true, await LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, draft));
            var before = await SnapshotAsync(connection, entry.EntryId);
            await RejectAsync<InvalidOperationException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, entry.Results));
            await RejectAsync<InvalidOperationException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, draft));
            Equal(before, await SnapshotAsync(connection, entry.EntryId));
        });
        await runner.RunAsync("Settings results: release changes after loading invalidate a result draft", async () =>
        {
            var entry = await FixtureAsync();
            await LabAdminService.UpdateReleasedAsync(staff, entry.EntryId, null, entry.DateTimeReceived.AddHours(2), entry.ResultsRevision);
            var before = await SnapshotAsync(connection, entry.EntryId);
            Check(entry.ResultsRevision != (await LabAdminService.GetEntryAsync(staff, entry.EntryId)).ResultsRevision, "Revision must include the release snapshot.");
            entry.Results[0].Result = "Outdated draft";
            await RejectAsync<InvalidOperationException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, entry.Results));
            Equal(before, await SnapshotAsync(connection, entry.EntryId));
        });
        foreach (var signed in new[] { false, true })
            await runner.RunAsync($"Settings results: stale release cannot approve corrected {(signed ? "released" : "unreleased")} results", async () =>
            {
                var entry = await FixtureAsync(signed: signed);
                var draft = CopyRows(entry.Results);
                draft[0].Result = "Corrected before release";
                Equal(true, await LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, draft));
                var corrected = await LabAdminService.GetEntryAsync(staff, entry.EntryId);
                Equal(null, corrected.DateTimeReleased);
                var before = await SnapshotAsync(connection, entry.EntryId);
                await RejectAsync<InvalidOperationException>(() => LabAdminService.UpdateReleasedAsync(
                    staff, entry.EntryId, entry.DateTimeReleased, entry.DateTimeReceived.AddHours(2), entry.ResultsRevision));
                Equal(before, await SnapshotAsync(connection, entry.EntryId));
                await LabAdminService.UpdateReleasedAsync(staff, corrected.EntryId, null,
                    corrected.DateTimeReceived.AddHours(2), corrected.ResultsRevision);
                var released = await LabAdminService.GetEntryAsync(staff, entry.EntryId);
                Equal(corrected.DateTimeReceived.AddHours(2), released.DateTimeReleased);
                EqualRows(draft, released.Results);
                Check(released.Signatories.All(s => s.Signature is null), "Releasing corrected results must not restore signatures.");
            });
        await runner.RunAsync("Settings results: signatory changes after loading invalidate a result draft", async () =>
        {
            var entry = await FixtureAsync(signed: true);
            var signature = entry.Signatories.Single(s => s.Role == LabSignatory.Examiner);
            signature.Signature = [0xff, 0xd8, 0xff, 0x02];
            var revision = await LabAdminService.UpdateSignatoriesAsync(staff, entry.EntryId, entry.Signatories, entry.ResultsRevision);
            var before = await SnapshotAsync(connection, entry.EntryId);
            var saved = await LabAdminService.GetEntryAsync(staff, entry.EntryId);
            Equal(saved.ResultsRevision, revision);
            Check(entry.ResultsRevision != revision, "Revision must include saved signatures.");
            Check(signature.Signature.SequenceEqual(saved.Signatories.Single(s => s.Role == LabSignatory.Examiner).Signature!), "Current-revision signing must save the new signature.");
            entry.Results[0].Result = "Outdated draft";
            await RejectAsync<InvalidOperationException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, entry.Results));
            Equal(before, await SnapshotAsync(connection, entry.EntryId));
        });
        await runner.RunAsync("Settings results: an old signed report cannot restore approvals after a correction", async () =>
        {
            var oldReport = await FixtureAsync(signed: true);
            Check(oldReport.Signatories.All(s => s.Signature is not null), "The old report snapshot must hold signed approvals.");
            var draft = CopyRows(oldReport.Results);
            draft[0].Result = "Corrected after report opened";
            Equal(true, await LabAdminService.UpdateResultsAsync(permanent, oldReport.EntryId, oldReport.ResultsRevision, draft));
            var corrected = await LabAdminService.GetEntryAsync(staff, oldReport.EntryId);
            Check(corrected.ResultsRevision != oldReport.ResultsRevision, "Correction must invalidate the report's loaded revision.");
            Check(corrected.Signatories.All(s => s.Signature is null), "Correction must clear every approval.");
            var before = await SnapshotAsync(connection, oldReport.EntryId);
            foreach (var signatories in new IReadOnlyList<LabSignatory>[] { oldReport.Signatories, corrected.Signatories, Array.Empty<LabSignatory>() })
            {
                await RejectAsync<InvalidOperationException>(() => LabAdminService.UpdateSignatoriesAsync(staff, oldReport.EntryId, signatories, oldReport.ResultsRevision));
                Equal(before, await SnapshotAsync(connection, oldReport.EntryId));
            }
            var saved = await LabAdminService.GetEntryAsync(staff, oldReport.EntryId);
            Equal(corrected.ResultsRevision, saved.ResultsRevision);
            EqualRows(draft, saved.Results);
            Equal(null, saved.DateTimeReleased);
            Check(saved.Signatories.All(s => s.Signature is null), "Rejected stale saves must never resurrect cleared signatures.");
            Check(oldReport.Signatories.All(s => s.Signature is not null), "The rejected report still holds its original signed snapshot.");
        });
        await runner.RunAsync("Settings results: revisions include exact row identities and text, not just normalized result values", async () =>
        {
            foreach (var sql in new[]
            {
                "UPDATE LaboratoryRequestResult SET RowNumber = 3 WHERE EntryId = @id AND RowNumber = 2;",
                "UPDATE LaboratoryRequestResult SET Result = ' Original ' WHERE EntryId = @id AND RowNumber = 2;",
                "UPDATE LaboratoryRequestResult SET Result = 'original' WHERE EntryId = @id AND RowNumber = 2;",
                "UPDATE LaboratoryRequestResult SET Description = Description || ' ' WHERE EntryId = @id AND RowNumber = 2;",
                "UPDATE LaboratoryRequestResult SET AfbField = AfbField || ' ' WHERE EntryId = @id AND RowNumber = 2;",
                "UPDATE LaboratoryRequestResult SET ReferenceRange = ReferenceRange || ' ' WHERE EntryId = @id AND RowNumber = 2;"
            })
            {
                var entry = await FixtureAsync();
                await ExecuteAsync(connection, sql, ("@id", entry.EntryId));
                var before = await SnapshotAsync(connection, entry.EntryId);
                var current = await LabAdminService.GetEntryAsync(staff, entry.EntryId);
                Check(entry.ResultsRevision != current.ResultsRevision, "An exact saved-row change must invalidate the revision.");
                // Current metadata avoids conflating concurrency checks with immutable metadata validation.
                current.Results[0].Result = "Stale overwrite";
                await RejectAsync<InvalidOperationException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, current.Results));
                Equal(before, await SnapshotAsync(connection, entry.EntryId));
            }
        });
        await runner.RunAsync("Settings results: missing entries and invalid revisions cannot write or audit", async () =>
        {
            var entry = await FixtureAsync();
            var other = await FixtureAsync();
            var before = await SnapshotAsync(connection, entry.EntryId);
            var audit = await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;");
            foreach (var id in new[] { 0, -1, int.MaxValue })
                await RejectAsync<InvalidOperationException>(() => LabAdminService.UpdateResultsAsync(permanent, id, entry.ResultsRevision, entry.Results));
            foreach (var revision in new[] { "not-a-saved-revision", other.ResultsRevision })
                await RejectAsync<InvalidOperationException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, revision, entry.Results));
            Equal(before, await SnapshotAsync(connection, entry.EntryId));
            Equal(audit, await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"));
        });
        await runner.RunAsync("Settings results: summary and per-field before/after audits retain full boundary-length values", async () =>
        {
            var rows = DefaultRows();
            rows[0].Result = new string('r', 192) + "OLD-END!";
            rows[0].Description = new string('d', 492) + "OLD-END!";
            rows[0].AfbField = new string('a', 192) + "OLD-END!";
            var entry = await FixtureAsync(rows: rows);
            var draft = CopyRows(entry.Results);
            draft[0].Result = new string('R', 192) + "NEW-END!";
            draft[0].Description = new string('D', 492) + "NEW-END!";
            draft[0].AfbField = new string('A', 192) + "NEW-END!";
            draft[1].Result = "Corrected second row";
            Equal(true, await LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, draft));
            EqualRows(draft, (await LabAdminService.GetEntryAsync(staff, entry.EntryId)).Results);
            var log = await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM ActivityLog WHERE EntryId = @id ORDER BY Id;", ("@id", entry.EntryId));
            Equal(9, log.Count);
            Equal(1, log.Count(row => row!["Action"]!.GetValue<string>() == "LaboratoryResultsUpdated"));
            foreach (var row in log)
            {
                Equal(permanent, row!["ActorUserId"]!.GetValue<int>());
                Equal("mrhu.superuser", row["ActorUsername"]!.GetValue<string>());
                Equal(entry.EntryId, row["EntryId"]!.GetValue<int>());
            }
            foreach (var (index, field, oldValue, newValue) in new[]
            {
                (0, "Result", entry.Results[0].Result, draft[0].Result),
                (0, "Description", entry.Results[0].Description, draft[0].Description),
                (0, "AfbField", entry.Results[0].AfbField, draft[0].AfbField),
                (1, "Result", entry.Results[1].Result, draft[1].Result)
            })
                foreach (var (action, value) in new[] { ("LaboratoryResultBefore", oldValue), ("LaboratoryResultAfter", newValue) })
                {
                    var audit = log.Single(row => row!["Action"]!.GetValue<string>() == action
                        && row["Details"]!.GetValue<string>().Contains(entry.Results[index].Test, StringComparison.Ordinal)
                        && row["Details"]!.GetValue<string>().Contains(field, StringComparison.Ordinal));
                    var details = audit!["Details"]!.GetValue<string>();
                    Check(details.Contains((index * 7 + 2).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal), "Audit must identify the saved RowNumber.");
                    Check(details.Contains(value, StringComparison.Ordinal), "Audit must retain the full old/new field value, including its final character.");
                }
        });
        foreach (var boundary in new[] { false, true })
            await runner.RunAsync($"Settings results: {(boundary ? "max-length multipart Unicode" : "control and newline")} audits round-trip every original value", async () =>
            {
                string Text(string label, int limit)
                {
                    const string escaped = "\"\\\r\n\t\u0001\u001f<>&é漢\U00010437";
                    // Keep NUL separate from the multipart fixture because SQLite truncates their combination.
                    var prefix = label + escaped + (boundary ? "" : "\0");
                    return prefix + (boundary ? new string('漢', limit - prefix.Length - 4) : "") + "-END";
                }
                var rows = DefaultRows();
                rows[0].Test = Text("Test", 200);
                rows[0].Result = Text("Old result", 200);
                rows[0].Description = Text("Old description", 500);
                rows[0].AfbField = Text("Old AFB", 200);
                var entry = await FixtureAsync(rows: rows);
                EqualRows(rows, entry.Results);
                var draft = CopyRows(entry.Results);
                draft[0].Result = Text("New result", 200);
                draft[0].Description = Text("New description", 500);
                draft[0].AfbField = Text("New AFB", 200);
                if (boundary)
                {
                    Equal(200, draft[0].Test.Length);
                    Equal(200, draft[0].Result.Length);
                    Equal(500, draft[0].Description.Length);
                    Equal(200, draft[0].AfbField.Length);
                }
                Equal(true, await LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, draft));
                EqualRows(draft, (await LabAdminService.GetEntryAsync(staff, entry.EntryId)).Results);
                var log = await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM ActivityLog WHERE EntryId = @id ORDER BY Id;", ("@id", entry.EntryId));
                Equal(1, log.Count(row => row!["Action"]!.GetValue<string>() == "LaboratoryResultsUpdated"));
                foreach (var row in log)
                {
                    Equal(permanent, row!["ActorUserId"]!.GetValue<int>());
                    Equal("mrhu.superuser", row["ActorUsername"]!.GetValue<string>());
                    Equal(entry.EntryId, row["EntryId"]!.GetValue<int>());
                    var details = row["Details"]!.GetValue<string>();
                    Check(details.Length <= 1000, "Audit records, including multipart prefixes, must fit without truncation.");
                    Check(!details.Any(char.IsControl), "JSON audit details must escape embedded control characters and newlines.");
                }
                var records = log.Where(row => row!["Action"]!.GetValue<string>() != "LaboratoryResultsUpdated").ToArray();
                var next = 0;
                foreach (var (field, oldValue, newValue) in new[]
                {
                    ("Result", entry.Results[0].Result, draft[0].Result),
                    ("Description", entry.Results[0].Description, draft[0].Description),
                    ("AfbField", entry.Results[0].AfbField, draft[0].AfbField)
                })
                    foreach (var (action, value) in new[] { ("LaboratoryResultBefore", oldValue), ("LaboratoryResultAfter", newValue) })
                    {
                        var firstDetails = records[next]!["Details"]!.GetValue<string>();
                        var partCount = 1;
                        if (boundary)
                        {
                            var match = Regex.Match(firstDetails, $@"^Row 2 {field} part 1/([1-9][0-9]*): ");
                            Check(match.Success, "Long serialized JSON must begin with the first numbered part.");
                            partCount = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                            Check(partCount > 1 && partCount <= records.Length - next, "Multipart count must describe all following parts.");
                        }
                        var serialized = new StringBuilder();
                        for (var part = 1; part <= partCount; part++)
                        {
                            var record = records[next++]!;
                            Equal(action, record["Action"]!.GetValue<string>());
                            var details = record["Details"]!.GetValue<string>();
                            var prefix = boundary ? $"Row 2 {field} part {part}/{partCount}: " : "";
                            Check(details.StartsWith(prefix, StringComparison.Ordinal), "Parts must be sequential with the same row, field and count.");
                            Check(details.Length > prefix.Length, "Every part must retain its JSON content.");
                            serialized.Append(details[prefix.Length..]);
                        }
                        Equal(boundary, serialized.Length > 900);
                        using var document = JsonDocument.Parse(serialized.ToString());
                        var detail = document.RootElement;
                        Equal(4, detail.EnumerateObject().Count());
                        Equal(2, detail.GetProperty("RowNumber").GetInt32());
                        Equal(entry.Results[0].Test, detail.GetProperty("Test").GetString());
                        Equal(field, detail.GetProperty("Field").GetString());
                        Equal(value, detail.GetProperty("Value").GetString());
                    }
                Equal(records.Length, next);
            });
        await runner.RunAsync("Settings results: clearing editable values is a real audited change, not a no-op", async () =>
        {
            var entry = await FixtureAsync();
            entry.Results[0].Result = entry.Results[0].Description = entry.Results[0].AfbField = "";
            Equal(true, await LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, entry.Results));
            var saved = await LabAdminService.GetEntryAsync(staff, entry.EntryId);
            EqualRows(entry.Results, saved.Results);
            Equal(7L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog WHERE EntryId = @id;", ("@id", entry.EntryId))));
            Check(!LabReportHtml.Build(saved).Contains(WebUtility.HtmlEncode(saved.Results[0].Test), StringComparison.Ordinal), "A fully blank row is omitted from the report.");
        });
        await runner.RunAsync("Settings results: an audit failure rolls back rows, release, signatures and earlier audit writes", async () =>
        {
            var entry = await FixtureAsync(signed: true);
            var before = await SnapshotAsync(connection, entry.EntryId);
            RequireIsolatedDirectory();
            // A persistent trigger is needed because the service opens its own connection. Never install this outside the disposable DB.
            await ExecuteAsync(connection, """
                CREATE TRIGGER SettingsResultsAbortAudit BEFORE INSERT ON ActivityLog
                WHEN NEW.Action = 'LaboratoryResultAfter'
                BEGIN SELECT RAISE(ABORT, 'settings-result-audit-rollback'); END;
                """);
            try
            {
                entry.Results[0].Result = "Must roll back";
                var error = await RejectAsync<SqliteException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, entry.Results));
                Check(error.Message.Contains("settings-result-audit-rollback", StringComparison.Ordinal), "The fixture audit trigger must cause the failure.");
                Equal(before, await SnapshotAsync(connection, entry.EntryId));
                Equal(entry.ResultsRevision, (await LabAdminService.GetEntryAsync(staff, entry.EntryId)).ResultsRevision);
            }
            finally { await ExecuteAsync(connection, "DROP TRIGGER SettingsResultsAbortAudit;"); }
            Equal(true, await LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, entry.Results));
        });
        foreach (var dimension in new[] { "role", "status" })
            await runner.RunAsync($"Settings: permanent account {dimension} is revalidated after loading and restored in finally", async () =>
            {
                var account = (await LabRequestTests.ReadRowsAsync(connection, "SELECT RoleId, AccountStatus FROM Users WHERE Id = @id;", ("@id", permanent))).Single()!;
                var originalRole = account["RoleId"]!.GetValue<int>();
                var originalStatus = account["AccountStatus"]!.GetValue<string>();
                // An Administrator keeps Settings, so only a role the page rejects proves the revalidation.
                foreach (var value in dimension == "role" ? new[] { AccountRoles.Mls } : new[] { "Inactive", "Pending" })
                {
                    var entry = await FixtureAsync(signed: true);
                    var before = await SnapshotAsync(connection, entry.EntryId);
                    var pdf = await AdministratorSettingsService.GetPdfDirectoryAsync(staff);
                    var audit = await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;");
                    Equal(true, await AdministratorSettingsService.CanAccessAsync(permanent));
                    await AdministratorSettingsService.AuthorizeAsync(permanent);
                    try
                    {
                        var role = dimension == "role" ? Convert.ToInt32(await ScalarAsync(connection, "SELECT RoleId FROM Roles WHERE RoleName = @role;", ("@role", value))) : originalRole;
                        await ExecuteAsync(connection, "UPDATE Users SET RoleId = @role, AccountStatus = @status WHERE Id = @id AND Username COLLATE BINARY = @name;",
                            ("@role", role), ("@status", dimension == "status" ? value : originalStatus), ("@id", permanent), ("@name", "mrhu.superuser"));
                        Equal(false, await AdministratorSettingsService.CanAccessAsync(permanent));
                        await RejectAsync<InvalidOperationException>(() => AdministratorSettingsService.AuthorizeAsync(permanent));
                        await RejectAsync<InvalidOperationException>(() => AdministratorSettingsService.SavePdfDirectoryAsync(permanent, directory));
                        await RejectAsync<InvalidOperationException>(() => AdministratorSettingsService.ResetPdfDirectoryAsync(permanent));
                        await RejectAsync<InvalidOperationException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, entry.Results));
                        entry.Results[0].Result = "After restoration only";
                        await RejectAsync<InvalidOperationException>(() => LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, entry.Results));
                        Equal(before, await SnapshotAsync(connection, entry.EntryId));
                        Equal(pdf, await AdministratorSettingsService.GetPdfDirectoryAsync(staff));
                        Equal(audit, await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"));
                    }
                    finally
                    {
                        await ExecuteAsync(connection, "UPDATE Users SET RoleId = @role, AccountStatus = @status WHERE Id = @id AND Username COLLATE BINARY = @name;",
                            ("@role", originalRole), ("@status", originalStatus), ("@id", permanent), ("@name", "mrhu.superuser"));
                    }
                    Equal(true, await AdministratorSettingsService.CanAccessAsync(permanent));
                    await AdministratorSettingsService.AuthorizeAsync(permanent);
                    Equal(true, await LabAdminService.UpdateResultsAsync(permanent, entry.EntryId, entry.ResultsRevision, entry.Results));
                }
            });
    }

    private static async Task OverdueAlertTestsAsync(TestRunner runner, SqliteConnection connection, int permanent, int staff,
        int inactive, List<int> entries)
    {
        async Task<LabEntryRecord> UnreleasedAsync()
        {
            var id = await CreateEntryAsync(connection, staff, entries.Count + 1, "LABCLCH", DefaultRows(), signed: false);
            entries.Add(id);
            return await LabAdminService.GetEntryAsync(staff, id);
        }

        await runner.RunAsync("Overdue alerts: only unreleased requests reach the monitor and staff may read them", async () =>
        {
            var open = await UnreleasedAsync();
            var done = await UnreleasedAsync();
            await LabAdminService.UpdateReleasedAsync(staff, done.EntryId, null, DateTime.Now, done.ResultsRevision);
            var monitored = await Task.Run(() => LabAdminService.GetUnreleasedEntriesAsync(staff));
            Check(monitored.Any(entry => entry.EntryId == open.EntryId), "An unreleased request must be monitored.");
            Check(!monitored.Any(entry => entry.EntryId == done.EntryId), "A released request must drop out of monitoring.");
            Check(monitored.All(entry => entry.DateTimeReleased is null), "Only unreleased rows may come back.");
            await RejectAsync<InvalidOperationException>(() => LabAdminService.GetUnreleasedEntriesAsync(inactive));
            await RejectAsync<ArgumentOutOfRangeException>(() => LabAdminService.GetUnreleasedEntriesAsync(staff, 0));
        });
        await runner.RunAsync("Overdue alerts: the turnaround target turns an entry overdue after 60 minutes", async () =>
        {
            var entry = await UnreleasedAsync();
            var reference = DateTime.Now;
            async Task<LabEntryRecord> AgedAsync(TimeSpan elapsed)
            {
                await ExecuteAsync(connection, "UPDATE laboratoryrequest SET DateTimeReceived = @received WHERE EntryId = @id;",
                    ("@received", reference - elapsed), ("@id", entry.EntryId));
                return await LabAdminService.GetEntryAsync(staff, entry.EntryId);
            }
            Equal(false, OverdueAlerts.IsOverdue(await AgedAsync(TimeSpan.FromHours(1)), reference));
            Equal(true, OverdueAlerts.IsOverdue(await AgedAsync(TimeSpan.FromHours(1).Add(TimeSpan.FromSeconds(1))), reference));
            var aged = await AgedAsync(TimeSpan.FromHours(2));
            await LabAdminService.UpdateReleasedAsync(staff, entry.EntryId, null, reference, aged.ResultsRevision);
            Equal(false, OverdueAlerts.IsOverdue(await LabAdminService.GetEntryAsync(staff, entry.EntryId), reference));
        });
        await runner.RunAsync("Overdue alerts: one toast carries the patient name, a running elapsed clock and the overdue remark", async () =>
        {
            var entry = await UnreleasedAsync();
            var reference = DateTime.Now;
            entry.RefreshMonitoring(reference);
            var alert = OverdueAlerts.ToAlert(entry);
            Equal(entry.EntryId, alert.EntryId);
            Equal("Patient Name: Settings Fixture", alert.Title);
            var lines = alert.Body.Split("\r\n");
            Check(lines.Length == 2, "The toast body carries the elapsed clock and the overdue remark");
            Check(System.Text.RegularExpressions.Regex.IsMatch(lines[0], @"^Elapsed: \d{2,}:\d{2}:\d{2}$"),
                "Elapsed counts on as a zero-padded hour, minute and second clock");
            Equal("Remarks: OVERDUE", lines[1]);
            var tip = OverdueAlerts.TooltipLine(entry, reference);
            Check(tip.StartsWith("Patient Name: Settings Fixture • Elapsed: ") && tip.EndsWith(" • Remarks: OVERDUE") && tip.Length <= 127,
                "The tray hover repeats the balloon inside the shell tip limit");
            Equal("Cruz, Ana B", OverdueAlerts.PatientDisplayName(new LabEntryRecord { FirstName = "Ana", MiddleName = "B", LastName = "Cruz" }));
            Equal("Cruz", OverdueAlerts.PatientDisplayName(new LabEntryRecord { LastName = "Cruz", FirstName = "   " }));
            var longName = new LabEntryRecord { FirstName = new string('A', 80), LastName = "B" };
            Check(OverdueAlerts.Title(longName).Length == 63, "A long patient name is truncated to the balloon-title limit");
            var tracked = OverdueAlerts.TrackedIds(Enumerable.Range(1, OverdueAlerts.MaxTrackedEntries + 25)
                .Select(id => new LabEntryRecord { EntryId = id }));
            Equal(OverdueAlerts.MaxTrackedEntries, tracked.Count);
            Equal(1, tracked[0]);
            Equal(OverdueAlerts.MaxTrackedEntries, tracked[^1]);
        });
        await runner.RunAsync("Overdue alerts: the ledger writes off only the requests a cycle bannered", () =>
        {
            // A cycle banners a capped number of requests, so anything past the cap must stay unseen in the ledger.
            // Recording it as alerted would quiet it for good without the operator ever being told about it.
            var tracked = Enumerable.Range(1, 12).ToList();
            var bannered = Enumerable.Range(1, OverdueAlerts.MaxAlertsPerCycle).ToList();
            var ledger = OverdueAlerts.LedgerIds(tracked, [], bannered);
            Check(ledger.SequenceEqual(bannered), "Only the requests this cycle told the operator about are written off.");
            Check(!ledger.Contains(bannered[^1] + 1), "A request past the cap keeps its turn in a later cycle.");
            Check(OverdueAlerts.LedgerIds(tracked, ledger, bannered.Select(id => id + OverdueAlerts.MaxAlertsPerCycle))
                .SequenceEqual(tracked), "The rest of the queue joins the ledger as it is bannered.");
            Check(OverdueAlerts.LedgerIds(tracked, [99], []).SequenceEqual([]),
                "A request that left the overdue set drops out of the ledger instead of ageing in it.");
        });
        await runner.RunAsync("Overdue alerts: the tray hover lists every overdue request that fits the shell tip", () =>
        {
            var reference = DateTime.Now;
            LabEntryRecord Entry(string name, double hours) => new() { PatientName = name, DateTimeReceived = reference - TimeSpan.FromHours(hours) };
            var single = Entry("Jennifer Obrero Dalguntas", 3.5);
            Equal(OverdueAlerts.TooltipLine(single, reference), OverdueAlerts.Tooltip([single], reference));
            var tip = OverdueAlerts.Tooltip([single, Entry("Tray Smoke Fixture", 2)], reference);
            Check(tip.Contains("Jennifer Obrero Dalguntas") && tip.Contains("Tray Smoke Fixture"),
                "Both overdue requests are named in the hover tip");
            Check(tip.Split(" • ").Length == 5 && tip.EndsWith("Remarks: OVERDUE"),
                "Each request gets a name-and-clock phrase and one remarks phrase closes the list");
            Check(!tip.Contains('\n'), "The list is one wrapping tip rather than hard line breaks");
            Check(tip.Length <= 127, "The list stays inside the shell tip limit");
            Check(!tip.Contains("background"), "The hover carries no background-monitoring phrase");
            var crowded = OverdueAlerts.Tooltip(Enumerable.Range(1, 12)
                .Select(i => Entry($"Patient With A Rather Long Name {i}", i + 1)).ToList(), reference);
            Check(crowded.Length <= 127, "A long list is still capped to the shell tip");
            Check(crowded.Contains("(+", StringComparison.Ordinal) && crowded.EndsWith("Remarks: OVERDUE"),
                "An overflow line counts the requests that no longer fit");
            return Task.CompletedTask;
        });
        await runner.RunAsync("Overdue alerts: clock-driven display members stay out of the saved-entry revision digest", async () =>
        {
            var entry = await UnreleasedAsync();
            // ReadSavedEntryAsync hashes this record as JSON, so a member that ticks with the clock would make
            // every later read disagree and reject a legitimate release or result save a minute after loading.
            var json = System.Text.Json.JsonSerializer.Serialize(entry);
            foreach (var member in new[] { "ElapsedText", "MonitoringStatus", "IsOverdue", "MonitoringElapsed" })
                Check(!json.Contains($"\"{member}\"", StringComparison.Ordinal), $"{member} must not feed the revision digest");
            await LabAdminService.UpdateReleasedAsync(staff, entry.EntryId, null, DateTime.Now, entry.ResultsRevision);
        });
        await runner.RunAsync("Overdue alerts: a stop that races a cycle cannot latch the monitor off", async () =>
        {
            var owner = new object();
            var ran = false;
            Action<int> onCount = _ => ran = true;
            OverdueMonitor.OverdueCountChanged += onCount;
            try
            {
                await OverdueMonitor.RunCycleAsync();
                OverdueMonitor.Start(owner, staff);
                for (var attempt = 0; attempt < 100 && !ran; attempt++) await Task.Delay(50);
                Check(ran, "The first cycle still runs after a cycle was attempted while stopped");
                OverdueMonitor.Start(owner, staff);
                OverdueMonitor.Stop(owner);
                Check(!OverdueMonitor.IsRunning, "One stop ends monitoring for a repeatedly started owner");
            }
            finally
            {
                OverdueMonitor.OverdueCountChanged -= onCount;
                OverdueMonitor.Stop(owner);
            }
        });
        await runner.RunAsync("Overdue alerts: alerted requests never repeat and the ledger survives a restart", async () =>
        {
            var older = await UnreleasedAsync();
            var newer = await UnreleasedAsync();
            var overdue = new[] { newer, older };
            Check(OverdueAlerts.TrackedIds(overdue).SequenceEqual(new[] { older.EntryId, newer.EntryId }),
                "The ledger tracks overdue requests oldest first.");
            Equal(2, OverdueAlerts.NotYetAlerted(overdue, []).Count);
            Equal(newer.EntryId, OverdueAlerts.NotYetAlerted(overdue, [older.EntryId]).Single().EntryId);
            Equal(0, OverdueAlerts.NotYetAlerted(overdue, OverdueAlerts.TrackedIds(overdue)).Count);
            await AdministratorSettingsService.SaveOverdueAlertedEntriesAsync(staff, OverdueAlerts.TrackedIds(overdue));
            using (var query = new SqliteCommand("SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = 'LaboratoryOverdueAlertedEntries';", connection))
                Equal($"{older.EntryId},{newer.EntryId}", await query.ExecuteScalarAsync());
            var loaded = await AdministratorSettingsService.GetOverdueAlertedEntriesAsync(permanent);
            Check(loaded.SequenceEqual(new[] { older.EntryId, newer.EntryId }), "Every machine account reads the same alerted ledger.");
            await ExecuteAsync(connection, "UPDATE ApplicationSettings SET SettingValue = '7,7,x,9,' WHERE SettingKey = 'LaboratoryOverdueAlertedEntries';");
            Check((await AdministratorSettingsService.GetOverdueAlertedEntriesAsync(staff)).SequenceEqual(new[] { 7, 9 }),
                "Stored ids are de-duplicated, sorted and unreadable entries ignored.");
            foreach (var id in new[] { inactive, 0, -1 })
            {
                await RejectAsync<InvalidOperationException>(() => AdministratorSettingsService.GetOverdueAlertedEntriesAsync(id));
                await RejectAsync<InvalidOperationException>(() => AdministratorSettingsService.SaveOverdueAlertedEntriesAsync(id, [1]));
            }
            await ExecuteAsync(connection, "DELETE FROM ApplicationSettings WHERE SettingKey = 'LaboratoryOverdueAlertedEntries';");
        });
    }

    private static string RequireIsolatedDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("MRHUMEDLIS_DATA_DIRECTORY");
        Check(!string.IsNullOrWhiteSpace(configured), "Run Settings tests through the isolated workflow test runner.");
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured!));
        Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), Path.GetDirectoryName(directory));
        var name = Path.GetFileName(directory);
        Check(name.StartsWith("MRHUWorkflow_", StringComparison.Ordinal) && Guid.TryParseExact(name["MRHUWorkflow_".Length..], "N", out _),
            "Settings fixtures and failure triggers are allowed only in the disposable workflow database.");
        return directory;
    }

    private static List<LabTestRow> DefaultRows() =>
    [
        new() { Section = "Saved section", Test = "First saved test", Result = "Original", Unit = "mg/dL", ReferenceRange = "Saved range", LowerLimit = "1", UpperLimit = "5", Description = "Original description", AfbField = "Original AFB" },
        new() { Section = "Second section", Test = "Second saved test", Result = "Negative", Unit = "/field", ReferenceRange = "Saved reference", LowerLimit = "1", UpperLimit = "10" }
    ];

    private static List<LabTestRow> CopyRows(IEnumerable<LabTestRow> rows) => rows.Select(row => new LabTestRow
    {
        Section = row.Section, Test = row.Test, Result = row.Result, Unit = row.Unit,
        ReferenceRange = row.ReferenceRange, LowerLimit = row.LowerLimit, UpperLimit = row.UpperLimit,
        Description = row.Description, AfbField = row.AfbField
    }).ToList();

    private static void EqualRows(IReadOnlyList<LabTestRow> expected, IReadOnlyList<LabTestRow> actual)
    {
        Equal(expected.Count, actual.Count);
        for (var index = 0; index < expected.Count; index++)
        {
            var before = expected[index];
            var after = actual[index];
            Equal((before.Section, before.Test, before.Result, before.Unit, before.ReferenceRange, before.LowerLimit, before.UpperLimit, before.Description, before.AfbField),
                (after.Section, after.Test, after.Result, after.Unit, after.ReferenceRange, after.LowerLimit, after.UpperLimit, after.Description, after.AfbField));
        }
    }

    private static async Task<int> CreateEntryAsync(SqliteConnection connection, int creator, int serial, string code, List<LabTestRow> rows, bool signed)
    {
        using var transaction = connection.BeginTransaction();
        var received = new DateTime(2026, 10, 23, 9, 15, 0).AddTicks(1234567);
        using var parent = new SqliteCommand("""
            INSERT INTO laboratoryrequest
                (PatientId, PatientName, FirstName, MiddleName, LastName, Suffix, LaboratoryCode, SerialNumber,
                 PatientAddress, DateOfBirth, Sex, CivilStatus, PhysicianId, DateTimeReceived, DateTimeReleased,
                 Specimen, CreatedByUserId, SubmissionId, PayloadHash)
            VALUES (@patient, 'Settings Fixture', 'Settings', 'Saved', 'Fixture', 'Jr.', @code, @serial,
                'Fixture address', @birth, 'Female', 'Single', 'Fixture physician', @received, @released,
                'Saved specimen', @creator, @submission, @hash) RETURNING EntryId;
            """, connection, transaction);
        parent.Parameters.AddWithValue("@patient", "settings-" + Guid.NewGuid().ToString("N"));
        parent.Parameters.AddWithValue("@code", code);
        parent.Parameters.AddWithValue("@serial", serial);
        parent.Parameters.AddWithValue("@birth", new DateTime(1990, 1, 2));
        parent.Parameters.AddWithValue("@received", received);
        parent.Parameters.AddWithValue("@released", signed ? received.AddHours(1) : (object)DBNull.Value);
        parent.Parameters.AddWithValue("@creator", creator);
        parent.Parameters.AddWithValue("@submission", Guid.NewGuid().ToString());
        parent.Parameters.AddWithValue("@hash", new string('A', 64));
        var id = Convert.ToInt32(await parent.ExecuteScalarAsync());
        // Insert out of order so loading and editing must use saved RowNumbers, including gaps.
        for (var index = rows.Count - 1; index >= 0; index--)
        {
            var row = rows[index];
            using var insert = new SqliteCommand("""
                INSERT INTO LaboratoryRequestResult
                    (EntryId, RowNumber, Section, Test, Result, Unit, ReferenceRange, LowerLimit, UpperLimit, Description, AfbField)
                VALUES (@id, @row, @section, @test, @result, @unit, @reference, @lower, @upper, @description, @afb);
                """, connection, transaction);
            insert.Parameters.AddWithValue("@id", id);
            insert.Parameters.AddWithValue("@row", index * 7 + 2);
            foreach (var (key, value) in new[]
            {
                ("@section", row.Section), ("@test", row.Test), ("@result", row.Result), ("@unit", row.Unit),
                ("@reference", row.ReferenceRange), ("@lower", row.LowerLimit), ("@upper", row.UpperLimit),
                ("@description", row.Description), ("@afb", row.AfbField)
            }) insert.Parameters.AddWithValue(key, value);
            await insert.ExecuteNonQueryAsync();
        }
        using (var counter = new SqliteCommand("""
            INSERT INTO LaboratoryRequestSerial (LaboratoryCode, CreatedByUserId, LastSerial) VALUES (@code, @creator, @serial)
            ON CONFLICT (LaboratoryCode, CreatedByUserId) DO UPDATE SET LastSerial = excluded.LastSerial;
            """, connection, transaction))
        {
            counter.Parameters.AddWithValue("@code", code);
            counter.Parameters.AddWithValue("@creator", creator);
            counter.Parameters.AddWithValue("@serial", serial);
            await counter.ExecuteNonQueryAsync();
        }
        if (signed)
            foreach (var role in new[] { LabSignatory.Examiner, LabSignatory.Pathologist })
            {
                using var signatory = new SqliteCommand("""
                    INSERT INTO LaboratoryRequestSignatory (EntryId, Role, Name, Signature, UpdatedByUserId, UserId)
                    VALUES (@id, @role, @name, @signature, @creator, @user);
                    """, connection, transaction);
                signatory.Parameters.AddWithValue("@id", id);
                signatory.Parameters.AddWithValue("@role", role);
                signatory.Parameters.AddWithValue("@name", role == LabSignatory.Pathologist ? LabSignatory.PathologistName : "Settings Fixture");
                signatory.Parameters.Add("@signature", SqliteType.Blob).Value = new byte[] { 0xff, 0xd8, 0xff, 0x01 };
                signatory.Parameters.AddWithValue("@creator", creator);
                signatory.Parameters.AddWithValue("@user", role == LabSignatory.Pathologist ? DBNull.Value : (object)creator);
                await signatory.ExecuteNonQueryAsync();
            }
        await transaction.CommitAsync();
        return id;
    }

    private sealed record Snapshot(string Parent, string Rows, string Signatories, string Counters, string Audit);

    private static async Task<Snapshot> SnapshotAsync(SqliteConnection connection, int id) => new(
        (await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM laboratoryrequest WHERE EntryId = @id;", ("@id", id))).ToJsonString(),
        (await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM LaboratoryRequestResult WHERE EntryId = @id ORDER BY RowNumber;", ("@id", id))).ToJsonString(),
        (await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM LaboratoryRequestSignatory WHERE EntryId = @id ORDER BY Role;", ("@id", id))).ToJsonString(),
        (await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM LaboratoryRequestSerial ORDER BY LaboratoryCode, CreatedByUserId;")).ToJsonString(),
        (await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM ActivityLog WHERE EntryId = @id ORDER BY Id;", ("@id", id))).ToJsonString());

    private static string WithoutColumns(string json, params string[] columns)
    {
        var rows = JsonNode.Parse(json)!.AsArray();
        foreach (var row in rows)
            foreach (var column in columns) row!.AsObject().Remove(column);
        return rows.ToJsonString();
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

    private static async Task<T> RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
