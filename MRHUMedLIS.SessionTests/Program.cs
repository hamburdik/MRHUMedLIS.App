using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

// Smoke modes intentionally precede sandbox creation and must never fall back to real app data.
if (args.Length == 1 && args[0] is "--sql" or "--hold-write-lock")
{
    if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MRHUMEDLIS_DATA_DIRECTORY")))
    {
        Console.Error.WriteLine("Smoke modes require an explicitly nonempty MRHUMEDLIS_DATA_DIRECTORY.");
        return 2;
    }
    return SqliteSmokeCommands.Run(args[0]);
}
if (args.Length == 1 && args[0] == "--workbook-preview") return await WorkbookPreviewSmoke.RunAsync();
if (args.Length != 0)
{
    Console.Error.WriteLine("Usage: MRHUMedLIS.SessionTests [--sql | --hold-write-lock | --workbook-preview]");
    return 2;
}

try
{
    using var sandbox = new IsolatedDatabase();
    sandbox.Initialize();
    return await SessionTests.RunAsync();
}
catch (Exception error)
{
    Console.Error.WriteLine($"FAIL test setup/cleanup: {error}");
    return 1;
}

internal static class SessionTests
{
    private static readonly Lazy<string> PasswordHash = new(() => BCrypt.Net.BCrypt.HashPassword("SessionTests!Only2026", 12));

    public static async Task<int> RunAsync()
    {
        var tests = new List<(string Name, Func<Task> Run)>
        {
            ("SQLCipher sandbox, v5-to-v8 migration preserves history and is repeatable", MigrationAsync),
            ("Draft Save/Load/Delete, replacement and per-user isolation", DraftCrudAsync),
            ("Inactive, pending and invalid account IDs cannot access drafts", DraftAuthorizationAsync),
            ("Account sessions prevent simultaneous draft writers and release on logout", AccountSessionAsync),
            ("A revoked signed-in account can preserve its draft but cannot read it", RevokedSessionDraftAsync),
            ("Account deletion cannot strand a signed-in draft and works after logout", SignedInDeletionAsync),
            ("Idle expiry conceals a busy session and logs out after work completes", IdleMonitorTests.ExpiryWaitsForBusyWorkAsync),
            ("Idle sign-out failures are contained and retried", IdleMonitorTests.FailedSignOutRetriesAsync),
            ("Idle timer does not overlap pending sign-out operations", IdleMonitorTests.SignOutDoesNotOverlapAsync),
            ("Production timeout and polling interval remain ten minutes and fifteen seconds", IdleMonitorTests.ProductionTimingAsync),
            ("Draft save failure is observable and leaves the prior draft intact", DraftSaveFailureAsync),
            ("Successful batch clears only its owner's draft; same submission IDs are idempotent", SubmissionSuccessAsync),
            ("Mid-batch SQL failure and validation failure retain drafts and roll back", SubmissionFailureAsync),
            ("Draft deletion and laboratory batch commit are atomic", SubmissionAtomicityAsync),
            ("JSON and real draft storage preserve every patient field, ID and selection", DraftRoundTripAsync),
            ("Empty/partial forms preserve null dates, empty strings and null specimens", Sync(EmptyDraftRoundTrip)),
            ("Capture snapshots every custom row field without sharing mutable state", Sync(CaptureSnapshot)),
            ("Historical serology drafts restore without losing saved results", Sync(HistoricalSerologyRestore)),
            ("Added, deleted and renamed skin sites named RESULT cannot overwrite the final RESULT", Sync(SkinSiteRestore)),
            ("Deleting all skin sites does not recreate them or lose the final RESULT", Sync(AllSkinSitesRemoved)),
            ("Removing the fecal extra row cannot shift data into CELL STRUCTURE", Sync(FecalRemovalRestore)),
            ("Renamed/added fecal rows retain editable fields and dropdowns", Sync(FecalAdditionRestore)),
            ("Restored hematology remains live through edits, invalid totals and sex changes", Sync(HematologyRestore)),
            ("Blank restored hematology stays unperformed but calculated fields remain read-only", Sync(BlankHematologyRestore)),
            ("PDF filenames use comma-separated names, optional middle initial and full laboratory name", Sync(PdfExportTests.FileNames)),
            ("PDF preview and printed page have equal top and side margins", Sync(PdfExportTests.Layout)),
            ("PDF naming preserves dated folders and prevents duplicate overwrites", Sync(PdfExportTests.DuplicatePaths)),
            ("WebView2 profile lives in the data directory, not beside the executable", Sync(WebView2DataFolder)),
            ("SQL/lock smoke modes require an explicit directory and operate on the sandbox", SmokeModesAsync)
        };
        foreach (var category in LaboratoryCategory.EntryOptions)
            tests.Add(($"Template columns, dropdowns and field behavior survive {category.Code} restore", Sync(() => TemplateRestore(category))));
        var passed = 0;
        foreach (var (name, run) in tests)
        {
            try
            {
                await run();
                passed++;
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"FAIL {name}: {error}");
            }
        }
        Console.WriteLine($"Results: {passed} passed, {tests.Count - passed} failed.");
        return passed == tests.Count ? 0 : 1;
    }

    private static async Task MigrationAsync()
    {
        using (var connection = Open())
        {
            Check(Scalar(connection, "PRAGMA cipher_version;") is string { Length: > 0 }, "SQLCipher must actually be active");
            Equal(10L, Scalar(connection, "PRAGMA user_version;"), "Fresh schema version");
            Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM laboratoryrequest;"), "Migration fixture must start with a fresh DB");
        }
        var owner = await StaffAsync();
        var request = Request(owner, "LABGRAM");
        request.PregnancyStatus = "Pregnant";
        request.Results[0].Result = "Historical finding";
        request.Results[0].Description = "Preserve complete result data";
        var saved = await LabRequestService.CreateAsync(request);
        using (var connection = Open())
        {
            Execute(connection, """
                INSERT INTO DeletedUserAttribution (UserId, FullName, PrcLicenseNumber, RoleName)
                VALUES (987654, 'Archived Session Tester', 'ARCHIVE-123', 'Laboratory Administrator');
                INSERT INTO LaboratoryRequestSignatory (EntryId, Role, Name, Signature, UpdatedByUserId, UserId)
                VALUES ($entry, 'Examiner', 'Archived Session Tester', X'01020304', 987654, 987654);
                UPDATE laboratoryrequest SET DateTimeReleased = '2026-01-03 12:00:00' WHERE EntryId = $entry;
                """, ("$entry", saved.EntryId));
        }
        string[] preserved = ["Users", "Roles", "laboratoryrequest", "LaboratoryRequestResult", "LaboratoryRequestSignatory",
            "DeletedUserAttribution", "ActivityLog", "ApplicationSettings", "PasswordResetRequests", "LaboratoryRequestSerial", "sqlite_sequence"];
        var before = Snapshot(preserved);
        string schema;
        using (var connection = Open())
        {
            // Only this freshly-created sandbox database is deliberately downgraded.
            Execute(connection, "DROP TABLE AccountEntryDraft; PRAGMA user_version = 5;");
            Equal(5L, Scalar(connection, "PRAGMA user_version;"), "Fixture really is version 5");
            Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'AccountEntryDraft';"), "v5 fixture has no draft table");
            schema = Schema(connection, excludeDraft: true);
        }
        SqliteDatabase.Initialize(AppConfig.ConnectionString);
        Equal(before, Snapshot(preserved), "All historical rows must survive v5-to-v8 migration byte-for-byte");
        using (var connection = Open())
        {
            Equal(10L, Scalar(connection, "PRAGMA user_version;"), "Migrated version");
            Equal(schema, Schema(connection, excludeDraft: true), "Existing table/index definitions must not change");
            Equal("Pregnant", Scalar(connection, "SELECT PregnancyStatus FROM laboratoryrequest WHERE EntryId = $entry;", ("$entry", saved.EntryId)), "Pregnancy status survives");
            Equal("Laboratory Administrator", Scalar(connection, "SELECT RoleName FROM DeletedUserAttribution WHERE UserId = 987654;"), "Archived role survives");
            Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM pragma_table_info('AccountEntryDraft') WHERE name = 'UserId' AND pk = 1;"), "Draft has one row per user");
            Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_list('AccountEntryDraft') WHERE \"table\" = 'Users' AND \"from\" = 'UserId' AND \"to\" = 'Id' AND on_delete = 'CASCADE';"), "Draft foreign key retained");
            Equal(null, Scalar(connection, "PRAGMA foreign_key_check;"), "No foreign key violations");
            Equal("ok", Scalar(connection, "PRAGMA integrity_check;"), "Database integrity");
        }
        await EntryDraftService.SaveAsync(owner, Payload("After migration"));
        var withDraft = Snapshot([.. preserved, "AccountEntryDraft"]);
        using var check = Open();
        var migratedSchema = Schema(check);
        var schemaVersion = Scalar(check, "PRAGMA schema_version;");
        SqliteDatabase.Initialize(AppConfig.ConnectionString);
        SqliteDatabase.Initialize(AppConfig.ConnectionString);
        Equal(schemaVersion, Scalar(check, "PRAGMA schema_version;"), "Repeated migration makes no schema writes");
        Equal(migratedSchema, Schema(check), "Repeated migration preserves schema");
        Equal(withDraft, Snapshot([.. preserved, "AccountEntryDraft"]), "Repeated migration preserves all rows including drafts");
    }

    private static async Task DraftCrudAsync()
    {
        var first = await StaffAsync();
        var second = await StaffAsync();
        var one = Payload("First user's partial form");
        var two = Payload("Second user's partial form");
        Equal(null, await EntryDraftService.LoadAsync(first), "New user has no draft");
        await EntryDraftService.SaveAsync(first, one);
        Equal(one, await EntryDraftService.LoadAsync(first), "Saved draft survives a new connection");
        Equal(null, await EntryDraftService.LoadAsync(second), "Another user cannot see the first draft");
        await EntryDraftService.SaveAsync(second, two);
        var replacement = Payload("Edited first user's form");
        await EntryDraftService.SaveAsync(first, replacement);
        Equal(replacement, await EntryDraftService.LoadAsync(first), "Save replaces current user's draft");
        Equal(two, await EntryDraftService.LoadAsync(second), "Save preserves the other user's draft");
        using (var connection = Open())
        {
            Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM AccountEntryDraft WHERE UserId = $id AND length(UpdatedAt) > 0;", ("$id", first)), "Upsert retains exactly one timestamped draft");
        }
        await EntryDraftService.DeleteAsync(first);
        await EntryDraftService.DeleteAsync(first);
        Equal(null, await EntryDraftService.LoadAsync(first), "Delete is durable and idempotent");
        Equal(two, await EntryDraftService.LoadAsync(second), "Delete preserves the other user's draft");
        await EntryDraftService.DeleteAsync(second);
    }

    private static async Task DraftAuthorizationAsync()
    {
        foreach (var status in new[] { "Inactive", "Pending" })
        {
            var user = await StaffAsync();
            var payload = Payload(status);
            await EntryDraftService.SaveAsync(user, payload);
            using (var connection = Open()) Execute(connection, "UPDATE Users SET AccountStatus = $status WHERE Id = $id;", ("$status", status), ("$id", user));
            await ThrowsAsync<InvalidOperationException>(() => EntryDraftService.SaveAsync(user, Payload("Must not overwrite")));
            await ThrowsAsync<InvalidOperationException>(() => EntryDraftService.LoadAsync(user));
            await ThrowsAsync<InvalidOperationException>(() => EntryDraftService.DeleteAsync(user));
            using (var connection = Open()) Execute(connection, "UPDATE Users SET AccountStatus = 'Active' WHERE Id = $id;", ("$id", user));
            Equal(payload, await EntryDraftService.LoadAsync(user), $"{status} access denial must preserve the draft");
        }
        foreach (var id in new[] { 0, -1 })
        {
            await ThrowsAsync<ArgumentException>(() => EntryDraftService.SaveAsync(id, Payload("Invalid ID")));
            await ThrowsAsync<ArgumentException>(() => EntryDraftService.LoadAsync(id));
            await ThrowsAsync<ArgumentException>(() => EntryDraftService.DeleteAsync(id));
        }
        await ThrowsAsync<InvalidOperationException>(() => EntryDraftService.SaveAsync(int.MaxValue, Payload("Missing account")));
        await ThrowsAsync<InvalidOperationException>(() => EntryDraftService.LoadAsync(int.MaxValue));
        await ThrowsAsync<InvalidOperationException>(() => EntryDraftService.DeleteAsync(int.MaxValue));
        var active = await StaffAsync();
        foreach (var blank in new[] { "", " \r\n" })
            await ThrowsAsync<ArgumentException>(() => EntryDraftService.SaveAsync(active, blank));
        Equal(null, await EntryDraftService.LoadAsync(active), "Rejected blank payload creates no row");
    }

    private static async Task AccountSessionAsync()
    {
        var user = await StaffAsync();
        await AccountSession.StartAsync(user);
        var path = Path.Combine(Path.GetDirectoryName(new SqliteConnectionStringBuilder(AppConfig.ConnectionString).DataSource)!, $"account-session-{user}.lock");
        try
        {
            await ThrowsAsync<InvalidOperationException>(() => AccountSession.StartAsync(user));
            await ThrowsAsync<IOException>(() => Task.Run(() =>
            {
                using var competing = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }));
        }
        finally { AccountSession.End(); }
        Check(!File.Exists(path), "An ended session leaves its lease file behind");
        // A lease no process holds is litter: a crash, an upgrade or a deleted account cannot release it, and the
        // file only matters while it is open.
        var abandoned = Path.Combine(Path.GetDirectoryName(path)!, "account-session-999999.lock");
        File.WriteAllText(abandoned, string.Empty);
        using (var released = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
        await AccountSession.StartAsync(user);
        Check(!File.Exists(abandoned), "A sign-in clears a lease no process holds");
        Check(File.Exists(path), "A sign-in keeps the lease of its own account");
        AccountSession.End();
        using (var connection = Open()) Execute(connection, "UPDATE Users SET AccountStatus = 'Inactive' WHERE Id = $id;", ("$id", user));
        await ThrowsAsync<InvalidOperationException>(() => AccountSession.StartAsync(user));
        Equal(null, AccountSession.Current, "Failed sign-in leaves no session");
    }

    private static async Task RevokedSessionDraftAsync()
    {
        var user = await StaffAsync();
        await AccountSession.StartAsync(user);
        var session = AccountSession.Current!;
        try
        {
            using (var connection = Open()) Execute(connection, "UPDATE Users SET AccountStatus = 'Inactive' WHERE Id = $id;", ("$id", user));
            await EntryDraftService.SaveOnSignOutAsync(session, Payload("Retain work after revocation"));
            await ThrowsAsync<InvalidOperationException>(() => EntryDraftService.LoadAsync(user));
            using (var connection = Open())
                Equal(Payload("Retain work after revocation"), Scalar(connection, "SELECT Payload FROM AccountEntryDraft WHERE UserId = $id;", ("$id", user)), "Revocation must not discard entered work");
            await EntryDraftService.SaveOnSignOutAsync(session, null);
            using (var connection = Open())
                Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM AccountEntryDraft WHERE UserId = $id;", ("$id", user)), "Blank revoked session can finish logout");
        }
        finally { AccountSession.End(); }
        await ThrowsAsync<InvalidOperationException>(() => EntryDraftService.SaveOnSignOutAsync(session, Payload("Expired session")));
    }

    private static async Task SignedInDeletionAsync()
    {
        var user = await StaffAsync();
        // Only a permanent Superuser may delete an account at all, so a promoted staff row cannot stand in for the
        // workstation owner here; it would be refused for its rank and never reach the live session under test.
        int actor;
        string username;
        using (var connection = Open())
        {
            actor = Convert.ToInt32(Scalar(connection,
                "SELECT Id FROM Users WHERE Username COLLATE BINARY = 'mrhu.superuser' AND AccountStatus = 'Active';")
                ?? throw new InvalidOperationException("The seeded permanent Superuser is missing from the sandbox."));
            username = (string)Scalar(connection, "SELECT Username FROM Users WHERE Id = $id;", ("$id", user))!;
        }
        await EntryDraftService.SaveAsync(user, Payload("Draft must remain recoverable"));
        await AccountSession.StartAsync(user);
        try
        {
            var blocked = await ThrowsAsync<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(actor, user, username));
            Check(blocked.Message.Contains("signed in", StringComparison.Ordinal),
                "The refusal must name the live session, not the actor rank: " + blocked.Message);
            Equal(Payload("Draft must remain recoverable"), await EntryDraftService.LoadAsync(user), "Blocked deletion preserves the user and draft");
        }
        finally { AccountSession.End(); }
        await AccountAdminService.DeleteUserAsync(actor, user, username);
        using var check = Open();
        Equal(0L, Scalar(check, "SELECT COUNT(*) FROM Users WHERE Id = $id;", ("$id", user)), "Signed-out account can still be deleted");
    }

    private static async Task DraftSaveFailureAsync()
    {
        var user = await StaffAsync();
        var before = Payload("Last durable draft");
        await EntryDraftService.SaveAsync(user, before);
        var snapshot = Snapshot(["AccountEntryDraft"]);
        var trigger = NewTriggerName();
        using (var connection = Open()) Execute(connection, $"""
            CREATE TRIGGER "{trigger}" BEFORE INSERT ON AccountEntryDraft
            WHEN NEW.UserId = {user}
            BEGIN SELECT RAISE(ABORT, 'session-test-draft-save-abort'); END;
            """);
        try
        {
            await SqlFailureAsync(() => EntryDraftService.SaveAsync(user, Payload("Must fail visibly")), "session-test-draft-save-abort");
            Equal(before, await EntryDraftService.LoadAsync(user), "Failed save preserves prior payload");
            Equal(snapshot, Snapshot(["AccountEntryDraft"]), "Failed save preserves timestamp and every user's draft");
        }
        finally { DropTestTrigger(trigger); }
        await EntryDraftService.SaveAsync(user, Payload("Retry after trigger removal"));
        Equal(Payload("Retry after trigger removal"), await EntryDraftService.LoadAsync(user), "Save can recover after the fault is removed");
    }

    private static async Task SubmissionSuccessAsync()
    {
        var user = await StaffAsync();
        var other = await StaffAsync();
        LabRequest[] initial = [Request(user, "LABURIA"), Request(user, "LABGRAM")];
        var draft = new EntryDraft
        {
            FirstName = initial[0].FirstName, MiddleName = initial[0].MiddleName, LastName = initial[0].LastName,
            Suffix = initial[0].Suffix, Address = initial[0].PatientAddress, DateOfBirth = initial[0].DateOfBirth,
            Sex = initial[0].Sex, PregnancyStatus = initial[0].PregnancyStatus, CivilStatus = initial[0].CivilStatus,
            PhysicianId = initial[0].PhysicianId, ReceivedDate = initial[0].DateTimeReceived.Date,
            ReceivedTime = initial[0].DateTimeReceived.TimeOfDay, SelectedCode = initial[0].LaboratoryCode, ResultsVisible = true,
            Labs = initial.Select(request => new EntryDraftLab
            {
                Code = request.LaboratoryCode, IsSelected = true, SubmissionId = request.SubmissionId,
                Specimen = request.Specimen, Rows = request.Results.Select(EntryDraftRow.Capture).ToList()
            }).ToList()
        };
        var payload = JsonSerializer.Serialize(draft);
        var otherPayload = Payload("Other user's unsaved work");
        await EntryDraftService.SaveAsync(user, payload);
        await EntryDraftService.SaveAsync(other, otherPayload);
        var requests = RequestsFromDraft(JsonSerializer.Deserialize<EntryDraft>((await EntryDraftService.LoadAsync(user))!)!, user);
        Check(initial.Select(request => request.SubmissionId).SequenceEqual(requests.Select(request => request.SubmissionId)), "Restored submission IDs must match captured IDs");
        var saved = await LabRequestService.CreateManyAsync(requests);
        Equal(2, saved.Count, "Entire batch is saved");
        Equal(null, await EntryDraftService.LoadAsync(user), "Successful CreateManyAsync must clear its user's draft");
        Equal(otherPayload, await EntryDraftService.LoadAsync(other), "Successful submission preserves another user's draft");
        var after = Snapshot(["laboratoryrequest", "LaboratoryRequestResult", "ActivityLog", "sqlite_sequence"]);
        // Simulate a retry after the acknowledgement was lost, keeping IDs across another Save/Load/restore.
        await EntryDraftService.SaveAsync(user, payload);
        var retry = RequestsFromDraft(JsonSerializer.Deserialize<EntryDraft>((await EntryDraftService.LoadAsync(user))!)!, user);
        Check(requests.Select(request => request.SubmissionId).SequenceEqual(retry.Select(request => request.SubmissionId)), "A second restore must not generate new submission IDs");
        var replay = await LabRequestService.CreateManyAsync(retry);
        Check(saved.SequenceEqual(replay), "A replay must return the same request IDs, patient IDs and serials");
        Equal(after, Snapshot(["laboratoryrequest", "LaboratoryRequestResult", "ActivityLog", "sqlite_sequence"]), "Replay creates no duplicate requests, results or audit entries");
        Equal(null, await EntryDraftService.LoadAsync(user), "An idempotent success also clears the matching draft");
        Equal(otherPayload, await EntryDraftService.LoadAsync(other), "Replay preserves other user's draft");
        await EntryDraftService.SaveAsync(user, payload);
        requests[0].Results[0].Result = "Changed after previous submission";
        await ThrowsAsync<InvalidOperationException>(() => LabRequestService.CreateManyAsync(requests));
        Equal(payload, await EntryDraftService.LoadAsync(user), "Conflicting replay retains the edited draft");
        Equal(after, Snapshot(["laboratoryrequest", "LaboratoryRequestResult", "ActivityLog", "sqlite_sequence"]), "Conflicting replay does not alter saved history");
    }

    private static async Task SubmissionFailureAsync()
    {
        var user = await StaffAsync();
        var other = await StaffAsync();
        var payload = Payload("Keep on failure");
        await EntryDraftService.SaveAsync(user, payload);
        await EntryDraftService.SaveAsync(other, Payload("Other user"));
        LabRequest[] requests = [Request(user, "LABURIA"), Request(user, "LABGRAM")];
        var snapshot = Snapshot(["laboratoryrequest", "LaboratoryRequestResult", "ActivityLog", "sqlite_sequence", "AccountEntryDraft"]);
        var trigger = NewTriggerName();
        using (var connection = Open()) Execute(connection, $"""
            CREATE TRIGGER "{trigger}" BEFORE INSERT ON LaboratoryRequestResult
            WHEN EXISTS (SELECT 1 FROM laboratoryrequest WHERE EntryId = NEW.EntryId
                AND CreatedByUserId = {user} AND LaboratoryCode = 'LABGRAM')
            BEGIN SELECT RAISE(ABORT, 'session-test-second-request-abort'); END;
            """);
        try
        {
            await SqlFailureAsync(() => LabRequestService.CreateManyAsync(requests), "session-test-second-request-abort");
            Equal(snapshot, Snapshot(["laboratoryrequest", "LaboratoryRequestResult", "ActivityLog", "sqlite_sequence", "AccountEntryDraft"]), "Failure in the second request rolls back the first and retains both drafts");
        }
        finally { DropTestTrigger(trigger); }
        requests[1].FirstName = "";
        await ThrowsAsync<ArgumentException>(() => LabRequestService.CreateManyAsync(requests));
        Equal(payload, await EntryDraftService.LoadAsync(user), "Validation failure retains draft");
        Equal(snapshot, Snapshot(["laboratoryrequest", "LaboratoryRequestResult", "ActivityLog", "sqlite_sequence", "AccountEntryDraft"]), "Validation failure writes nothing");
    }

    private static async Task SubmissionAtomicityAsync()
    {
        var user = await StaffAsync();
        var other = await StaffAsync();
        await EntryDraftService.SaveAsync(user, Payload("Atomic draft"));
        var otherPayload = Payload("Untouched draft");
        await EntryDraftService.SaveAsync(other, otherPayload);
        LabRequest[] requests = [Request(user, "LABURIA"), Request(user, "LABGRAM")];
        var snapshot = Snapshot(["laboratoryrequest", "LaboratoryRequestResult", "ActivityLog", "sqlite_sequence", "AccountEntryDraft"]);
        var trigger = NewTriggerName();
        using (var connection = Open()) Execute(connection, $"""
            CREATE TRIGGER "{trigger}" BEFORE DELETE ON AccountEntryDraft
            WHEN OLD.UserId = {user}
            BEGIN SELECT RAISE(ABORT, 'session-test-draft-delete-abort'); END;
            """);
        try
        {
            await SqlFailureAsync(() => LabRequestService.CreateManyAsync(requests), "session-test-draft-delete-abort");
            Equal(snapshot, Snapshot(["laboratoryrequest", "LaboratoryRequestResult", "ActivityLog", "sqlite_sequence", "AccountEntryDraft"]), "Failed draft deletion must roll back requests/results/audit/series in the same transaction");
        }
        finally { DropTestTrigger(trigger); }
        var saved = await LabRequestService.CreateManyAsync(requests);
        Equal(2, saved.Count, "Original submission IDs remain retryable after rollback");
        Equal(null, await EntryDraftService.LoadAsync(user), "Retry commits draft deletion");
        Equal(otherPayload, await EntryDraftService.LoadAsync(other), "Atomic retry preserves other user's draft");
    }

    private static async Task SmokeModesAsync()
    {
        foreach (var mode in new[] { "--sql", "--hold-write-lock" })
        foreach (var missing in new string?[] { null, "", "   " })
        {
            using var child = StartSmoke(mode, missing);
            try
            {
                child.StandardInput.Close();
                var output = child.StandardOutput.ReadToEndAsync();
                var error = child.StandardError.ReadToEndAsync();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                Equal(2, child.ExitCode, "Smoke command rejects absent/empty/whitespace directory before AppConfig");
                Equal("", await output, "Rejected smoke command must not run a database operation");
                Check((await error).Contains("explicitly nonempty MRHUMEDLIS_DATA_DIRECTORY", StringComparison.Ordinal), "Smoke guard reports the required directory");
            }
            finally { StopSmoke(child); }
        }
        var directory = Environment.GetEnvironmentVariable("MRHUMEDLIS_DATA_DIRECTORY")!;
        using (var child = StartSmoke("--sql", directory))
        {
            try
            {
                var request = new
                {
                    Sql = "SELECT $value WHERE EXISTS (SELECT 1 FROM sqlite_schema WHERE name = 'AccountEntryDraft');",
                    Parameters = new { value = "sandbox smoke parameter" }
                };
                // The linked helper accepts exact parameter names including their SQLite prefix.
                await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    request.Sql, Parameters = new Dictionary<string, string> { ["$value"] = request.Parameters.value }
                }));
                child.StandardInput.Close();
                var output = child.StandardOutput.ReadToEndAsync();
                var error = child.StandardError.ReadToEndAsync();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                Equal(0, child.ExitCode, "SQL smoke exit code: " + await error);
                Equal(request.Parameters.value, JsonSerializer.Deserialize<string>(await output), "SQL mode executes parameterized SQL against the existing sandbox");
            }
            finally { StopSmoke(child); }
        }
        using (var child = StartSmoke("--hold-write-lock", directory))
        {
            try
            {
                Equal("READY", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)), "Lock mode signals only after acquiring the writer");
                var settings = new SqliteConnectionStringBuilder(AppConfig.ConnectionString) { DefaultTimeout = 1 };
                using var competing = new SqliteConnection(settings.ConnectionString);
                competing.Open();
                var busy = await ThrowsAsync<SqliteException>(() =>
                {
                    using var transaction = competing.BeginTransaction(deferred: false);
                    return Task.CompletedTask;
                });
                Equal(5, busy.SqliteErrorCode, "Smoke child really holds the database write lock");
                await child.StandardInput.WriteLineAsync("release");
                child.StandardInput.Close();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                Equal(0, child.ExitCode, "Lock smoke exit code: " + await child.StandardError.ReadToEndAsync());
                using var released = competing.BeginTransaction(deferred: false);
                released.Rollback();
            }
            finally { StopSmoke(child); }
        }
    }

    private static Process StartSmoke(string mode, string? directory)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(SessionTests).Assembly.Location);
        start.ArgumentList.Add(mode);
        start.Environment.Remove("MRHUMEDLIS_DATA_DIRECTORY");
        if (directory is not null) start.Environment["MRHUMEDLIS_DATA_DIRECTORY"] = directory;
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start smoke child process.");
    }

    private static void StopSmoke(Process child)
    {
        if (child.HasExited) return;
        child.Kill(entireProcessTree: true);
        child.WaitForExit();
    }

    private static Func<Task> Sync(Action action) => () => { action(); return Task.CompletedTask; };

    private static void WebView2DataFolder()
    {
        // Touching AppConfig.ConnectionString forces the static initializer that must also
        // redirect the WebView2 profile into the data directory (away from the release folder).
        _ = AppConfig.ConnectionString;
        var directory = Path.GetFullPath(Environment.GetEnvironmentVariable("MRHUMEDLIS_DATA_DIRECTORY")!);
        var expected = Path.Combine(directory, "WebView2");
        Equal(expected, Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER"),
            "WebView2 user data folder must be redirected into the data directory");
    }

    private static T RoundTrip<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
    private static LaboratoryCategory Category(string code) => LaboratoryCategory.EntryOptions.Single(category => category.Code == code);
    private static LabTestRow Find(IEnumerable<LabTestRow> rows, string test) => rows.Single(row => string.Equals(row.Test, test, StringComparison.OrdinalIgnoreCase));
    private static EntryDraftLab CaptureLab(string code, IEnumerable<LabTestRow> rows) => new()
    {
        Code = code, IsSelected = true, SubmissionId = Guid.NewGuid(), Specimen = "Custom specimen",
        Rows = rows.Select(EntryDraftRow.Capture).ToList()
    };

    private static EntryDraft RichDraft() => new()
    {
        FirstName = "Ana", MiddleName = "Niño", LastName = "O'Neil", Suffix = "III",
        Address = "42 Test Street", Barangay = "Test Barangay", Municipality = "Test Municipality",
        DateOfBirth = new DateTimeOffset(1994, 8, 7, 0, 0, 0, TimeSpan.FromHours(8)),
        Sex = "Female", PregnancyStatus = "Pregnant", CivilStatus = "Married", PhysicianId = "Dr. Test",
        ReceivedDate = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.FromHours(8)),
        ReceivedTime = new TimeSpan(0, 13, 42, 17, 321), SelectedCode = "LABASSS", ResultsVisible = true,
        Labs =
        [
            CaptureLab("LABASSS", [CustomSite("RESULT", "3+")]),
            new EntryDraftLab { Code = "LABURIA", IsSelected = false, SubmissionId = null, Specimen = null },
            new EntryDraftLab { Code = "LABGRAM", IsSelected = true, SubmissionId = Guid.NewGuid(), Specimen = "" }
        ]
    };

    private static async Task DraftRoundTripAsync()
    {
        var original = RichDraft();
        var json = JsonSerializer.Serialize(original);
        var copy = RoundTrip(original);
        Equal(DraftValues(original), DraftValues(copy), "JSON round-trip preserves every field even if serializer settings change");
        Equal(json, JsonSerializer.Serialize(copy), "JSON round-trip preserves every field, offset and lab order");
        Equal(original.Labs[0].SubmissionId, copy.Labs[0].SubmissionId, "First lab submission ID");
        Equal(original.Labs[2].SubmissionId, copy.Labs[2].SubmissionId, "Second selected lab has its own stable ID");
        Check(copy.Labs[0].SubmissionId != copy.Labs[2].SubmissionId, "Selected labs do not share submission IDs");
        Equal("LABASSS", copy.SelectedCode, "Displayed lab selection");
        Check(copy.ResultsVisible && copy.Labs[0].IsSelected && !copy.Labs[1].IsSelected && copy.Labs[2].IsSelected, "Visible results and selected/unselected states survive");
        Equal(null, copy.Labs[1].SubmissionId, "No ID assigned yet must remain null");
        Equal(null, copy.Labs[1].Specimen, "Null specimen");
        Equal("", copy.Labs[2].Specimen, "Empty specimen is distinct from null");
        var owner = await StaffAsync();
        await EntryDraftService.SaveAsync(owner, json);
        var loaded = await EntryDraftService.LoadAsync(owner);
        Equal(json, loaded, "Real database persists the entire JSON without altering fields");
        var restored = JsonSerializer.Deserialize<EntryDraft>(loaded!)!;
        Equal(DraftValues(original), DraftValues(restored), "Real persistence retains all typed patient and lab fields");
        Equal(json, JsonSerializer.Serialize(restored), "Persisted JSON returns the same typed draft");
        AssertValues(CustomSite("RESULT", "3+"), restored.Labs[0].RestoreRows(restored.Sex).Single(), "Persisted custom skin site");
    }

    // Independent projection catches fields accidentally omitted/ignored by EntryDraft's JSON contract.
    private static string DraftValues(EntryDraft draft) => JsonSerializer.Serialize(new
    {
        Patient = new object?[]
        {
            draft.FirstName, draft.MiddleName, draft.LastName, draft.Suffix, draft.Address, draft.Barangay,
            draft.Municipality, draft.DateOfBirth?.ToString("O"), draft.Sex, draft.PregnancyStatus,
            draft.CivilStatus, draft.PhysicianId, draft.ReceivedDate?.ToString("O"), draft.ReceivedTime,
            draft.SelectedCode, draft.ResultsVisible
        },
        Labs = draft.Labs.Select(lab => new
        {
            lab.Code, lab.IsSelected, lab.SubmissionId, lab.Specimen, Rows = lab.Rows.Select(Values).ToArray()
        }).ToArray()
    });

    private static void EmptyDraftRoundTrip()
    {
        foreach (var missingDob in new[] { false, true })
        foreach (var missingReceived in new[] { false, true })
        {
            var draft = new EntryDraft
            {
                DateOfBirth = missingDob ? null : new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero),
                ReceivedDate = missingReceived ? null : new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero),
                Labs = [new EntryDraftLab { Code = "LABURIA", Specimen = null }]
            };
            var copy = RoundTrip(draft);
            Equal(JsonSerializer.Serialize(draft), JsonSerializer.Serialize(copy), "Empty/partial form round-trip");
            Equal(draft.DateOfBirth, copy.DateOfBirth, "Missing DOB must not be filled with today's date");
            Equal(draft.ReceivedDate, copy.ReceivedDate, "Missing received date must remain empty");
            Equal(TimeSpan.Zero, copy.ReceivedTime, "Empty time");
            Equal("", copy.FirstName, "Empty patient name");
            Equal("", copy.Sex, "Unchosen sex");
            Equal("", copy.PhysicianId, "Unchosen physician");
            Check(!copy.ResultsVisible && !copy.Labs[0].IsSelected, "Empty form is not shown or selected automatically");
            Equal(null, copy.Labs[0].SubmissionId, "Empty form has no submission token");
            Equal(null, copy.Labs[0].Specimen, "Unchosen specimen stays null");
            Equal(draft.SelectedCode, copy.SelectedCode, "Unchosen lab stays unchanged");
        }
    }

    private static LabTestRow CustomSite(string name, string result)
    {
        var row = LaboratoryCategory.CreateAdditionalSkinSlitSmearRow();
        row.Test = name;
        row.Section = "Custom section";
        row.Result = result;
        row.Unit = "Custom unit";
        row.ReferenceRange = "Custom reference\nsecond line";
        row.LowerLimit = "1.25";
        row.UpperLimit = "<9.50";
        row.Description = "Custom finding not in the dropdown";
        row.AfbField = "Custom AFB field";
        return row;
    }

    private static string Values(LabTestRow row) => JsonSerializer.Serialize(new object[]
    {
        row.Section, row.Test, row.Result, row.Unit, row.ReferenceRange, row.LowerLimit, row.UpperLimit,
        row.Description, row.AfbField, row.IsTestEditable, row.IsSkinSlitSmearSite
    });
    private static string Values(EntryDraftRow row) => JsonSerializer.Serialize(new object[]
    {
        row.Section, row.Test, row.Result, row.Unit, row.ReferenceRange, row.LowerLimit, row.UpperLimit,
        row.Description, row.AfbField, row.IsTestEditable, row.IsSkinSlitSmearSite
    });
    private static void AssertValues(LabTestRow expected, LabTestRow actual, string label) => Equal(Values(expected), Values(actual), label);

    private static void CaptureSnapshot()
    {
        var row = CustomSite("Custom lesion", "4+");
        var saved = EntryDraftRow.Capture(row);
        Equal(Values(row), Values(saved), "Capture copies all nine text fields and both dynamic-row flags");
        var before = Values(saved);
        row.Result = "Changed live result";
        row.Test = "Changed live name";
        Equal(before, Values(saved), "Changing live rows does not mutate an already captured snapshot");
        var copy = RoundTrip(saved);
        Equal(before, Values(copy), "JSON retains custom values and flags");
        copy.Description = "Changed snapshot";
        Equal(before, Values(saved), "Deserialized snapshots do not share mutable state");
    }

    private static void AssertBehavior(LabTestRow expected, LabTestRow actual, string label)
    {
        Equal(expected.TemplateColumn, actual.TemplateColumn, label + " template column");
        Equal(expected.IsTestEditable, actual.IsTestEditable, label + " test editability");
        Equal(expected.IsUnitEditable, actual.IsUnitEditable, label + " unit editability");
        Equal(expected.IsSkinSlitSmearSite, actual.IsSkinSlitSmearSite, label + " site marker");
        Equal(expected.IsRemovableFecalSmear, actual.IsRemovableFecalSmear, label + " fecal removal");
        Equal(expected.HasDescription, actual.HasDescription, label + " description field");
        Equal(expected.HasAfbField, actual.HasAfbField, label + " AFB field");
        Equal(expected.FemaleLimits, actual.FemaleLimits, label + " female template limits");
        Equal(expected.MaleLimits, actual.MaleLimits, label + " male template limits");
        Check(expected.ResultChoices.SequenceEqual(actual.ResultChoices), label + " result dropdown");
        Check(expected.DescriptionChoices.SequenceEqual(actual.DescriptionChoices), label + " description dropdown");
        Check(expected.AfbFieldChoices.SequenceEqual(actual.AfbFieldChoices), label + " AFB dropdown");
    }

    private static ObservableCollection<LabTestRow> RestoreAndAssert(string code, ObservableCollection<LabTestRow> original)
    {
        var draft = RoundTrip(CaptureLab(code, original));
        var restored = draft.RestoreRows("Female");
        Equal(original.Count, restored.Count, "Restoration must preserve exact row count");
        for (var i = 0; i < original.Count; i++)
        {
            AssertValues(original[i], restored[i], $"{code} row {i} values/order");
            AssertBehavior(original[i], restored[i], $"{code} row {i}");
        }
        return restored;
    }

    private static void HistoricalSerologyRestore()
    {
        var rows = Category("LABIMSER").CreateRows();
        var row = Find(rows, "Rapid Syphilis Test");
        row.Test = "Rapid Syphilisis Test";
        row.Result = "REACTIVE";
        row.Description = "Saved before the label correction";
        var restored = RestoreAndAssert("LABIMSER", rows);
        Equal("REACTIVE", Find(restored, "Rapid Syphilisis Test").Result, "Historical draft result is preserved");
    }

    private static void SkinSiteRestore()
    {
        var rows = Category("LABASSS").CreateRows();
        rows.Remove(Find(rows, "RIGHT EARLOBE"));
        rows.Remove(Find(rows, "RIGHT LEG"));
        var renamed = Find(rows, "LEFT EARLOBE");
        renamed.Test = "RESULT";
        renamed.Result = "1+";
        renamed.Description = "Renamed original site";
        renamed.AfbField = "Original site AFB";
        Find(rows, "RIGHT FOREARM").Test = "Custom forearm site";
        var final = rows.Single(row => row.Test == "RESULT" && !row.IsSkinSlitSmearSite);
        final.Result = "NEGATIVE";
        rows.Insert(rows.IndexOf(final), CustomSite("RESULT", "3+"));
        rows.Insert(rows.IndexOf(final), CustomSite("New lesion", "4+"));
        Find(rows, "ONGOING TREATMENT").Result = "Continuing treatment";
        var restored = RestoreAndAssert("LABASSS", rows);
        Equal(3, restored.Count(row => row.Test == "RESULT"), "Two distinct site rows and final RESULT retain duplicate labels");
        var finalResult = restored.Single(row => row.Test == "RESULT" && !row.IsSkinSlitSmearSite);
        Equal("NEGATIVE", finalResult.Result, "Dynamic sites cannot corrupt the final RESULT");
        Check(!finalResult.IsTestEditable && !finalResult.HasAfbField && !finalResult.HasDescription, "Final RESULT keeps static behavior");
        Check(finalResult.ResultChoices.SequenceEqual(new[] { "POSITIVE FOR ACID FAST BACILLI", "NEGATIVE FOR ACID FAST BACILLI" }), "Final RESULT keeps its distinct dropdown");
        var sites = restored.Where(row => row.IsSkinSlitSmearSite).ToArray();
        Check(sites.All(row => row.IsTestEditable && row.HasInlineDescription && row.HasAfbField
            && row.ResultChoices.Count > 0 && row.DescriptionChoices.Count > 0 && row.AfbFieldChoices.Count > 0), "All dynamic site editors/dropdowns are reconstructed");
        Check(sites.Distinct(ReferenceEqualityComparer.Instance).Count() == sites.Length, "Duplicate site names must not alias the same row instance");
    }

    private static void AllSkinSitesRemoved()
    {
        var rows = Category("LABASSS").CreateRows();
        foreach (var row in rows.Where(row => row.IsSkinSlitSmearSite).ToArray()) rows.Remove(row);
        Find(rows, "RESULT").Result = "POSITIVE";
        var restored = RestoreAndAssert("LABASSS", rows);
        Equal(3, restored.Count, "Only treatment, final result and remarks remain");
        Check(restored.All(row => !row.IsSkinSlitSmearSite), "Deleted template sites must not reappear");
    }

    private static void FecalRemovalRestore()
    {
        var rows = Category("LABSTOE").CreateRows();
        rows.Remove(rows.Single(row => row.IsTestEditable));
        Find(rows, "DIRECT FECAL SMEAR").Result = "Custom parasite";
        var cell = Find(rows, "CELL STRUCTURE");
        cell.Result = "12-15";
        cell.Description = "Custom cell description";
        var restored = RestoreAndAssert("LABSTOE", rows);
        Equal(6, restored.Count, "Removed extra fecal row stays deleted");
        var actual = Find(restored, "CELL STRUCTURE");
        Equal("12-15", actual.Result, "CELL STRUCTURE is not overwritten by shifted indices");
        Equal("Custom cell description", actual.Description, "Cell description retained");
        Check(actual.HasSeparateDescription && !actual.IsRemovableFecalSmear && !actual.IsUnitEditable, "CELL STRUCTURE keeps its own template behavior");
        Check(actual.ResultChoices.Count > 0 && actual.DescriptionChoices.Count > 0, "Cell dropdowns restored");
    }

    private static void FecalAdditionRestore()
    {
        var rows = Category("LABSTOE").CreateRows();
        var extra = rows.Single(row => row.IsTestEditable);
        extra.Test = "Renamed parasite";
        extra.Result = "Custom observation";
        extra.Unit = "/custom";
        foreach (var name in new[] { "Additional parasite", "" })
        {
            var row = LaboratoryCategory.CreateAdditionalFecalSmearRow();
            row.Test = name; // Incomplete, unnamed dynamic rows are still legitimate unsaved work.
            row.Result = "Custom draft value";
            rows.Insert(rows.IndexOf(Find(rows, "CELL STRUCTURE")), row);
        }
        var restored = RestoreAndAssert("LABSTOE", rows);
        Check(restored.Where(row => row.IsRemovableFecalSmear && row.IsTestEditable).All(row => row.IsUnitEditable
            && row.ResultChoices.Count > 0), "Dynamic fecal rows preserve editable units/names and dropdowns");
        var fixedRemovable = restored.Where(row => row.IsRemovableFecalSmear && !row.IsTestEditable).ToList();
        Check(fixedRemovable.Count == 1 && fixedRemovable[0].Test == LaboratoryCategory.FecalOccultBloodTest
            && fixedRemovable[0].Unit == LaboratoryCategory.FecalSmearUnit && fixedRemovable[0].IsUnitEditable,
            "Occult blood restores as the only fixed-name removable fecal row, with its editable /lpf unit.");
    }

    private static void HematologyRestore()
    {
        var original = Category("LABHEMA").CreateRows();
        foreach (var row in original) row.ApplySex("Female");
        Find(original, "Segmenters").Result = "0.60";
        Find(original, "Lymphocytes").Result = "0.30";
        Find(original, "Monocytes").Result = "0.99"; // Stale persisted value must be recalculated, not trusted.
        var restored = RoundTrip(CaptureLab("LABHEMA", original)).RestoreRows("Female");
        var segmenters = Find(restored, "Segmenters");
        var lymphocytes = Find(restored, "Lymphocytes");
        var monocytes = Find(restored, "Monocytes");
        Equal("0.10", monocytes.Result, "Restore recalculates monocytes without the caller attaching Track");
        Check(monocytes.IsResultReadOnly && lymphocytes.HasDifferentialTotal, "Calculated field and live total restored");
        Equal("1.00 (valid)", lymphocytes.DifferentialTotal, "Initial differential total");
        segmenters.Result = "0.65";
        Equal("0.05", monocytes.Result, "Restored row handlers recalculate on edit");
        segmenters.Result = "0.80";
        Equal("", monocytes.Result, "Impossible differential clears calculated result");
        Check(HematologyDifferential.Validate(restored) is not null, "Invalid differential remains invalid after restoration");
        var hemoglobin = Find(restored, "Hemoglobin");
        Check(hemoglobin.FemaleLimits is not null && hemoglobin.MaleLimits is not null
            && hemoglobin.FemaleLimits != hemoglobin.MaleLimits, "Sex-specific template metadata must be reconstructed");
        hemoglobin.Result = hemoglobin.FemaleLimits!.Value.Lower;
        Equal("Within reference range", hemoglobin.Comparison, "Female lower boundary is within range");
        foreach (var row in restored) row.ApplySex("Male");
        Equal(hemoglobin.MaleLimits!.Value.Lower, hemoglobin.LowerLimit, "Sex change uses male lower limit");
        Equal(hemoglobin.MaleLimits.Value.Upper, hemoglobin.UpperLimit, "Sex change uses male upper limit");
        Equal("Below reference range", hemoglobin.Comparison, "Comparison responds to sex change");
        segmenters.Result = "0.62";
        Equal("0.08", monocytes.Result, "Differential stays live after sex change");
        foreach (var row in restored) row.ApplySex("Female");
        Equal("Within reference range", hemoglobin.Comparison, "Changing sex back restores comparison");
        lymphocytes.Result = "0.25";
        Equal("0.13", monocytes.Result, "Lymphocyte changes also trigger recalculation");
        Equal(null, HematologyDifferential.Validate(restored), "Repaired differential is valid");
    }

    private static void BlankHematologyRestore()
    {
        var restored = RoundTrip(CaptureLab("LABHEMA", Category("LABHEMA").CreateRows())).RestoreRows("");
        Equal("", Find(restored, "Monocytes").Result, "No invented result for unperformed hematology");
        Check(Find(restored, "Monocytes").IsResultReadOnly, "Blank calculated row stays read-only");
        Equal(null, HematologyDifferential.Validate(restored), "Unperformed differential remains valid");
        Equal("Select Gender to compare", Find(restored, "Hemoglobin").Comparison, "Missing sex remains unchosen");
        Find(restored, "Segmenters").Result = "0.55";
        Find(restored, "Lymphocytes").Result = "0.40";
        Equal("0.05", Find(restored, "Monocytes").Result, "Initially blank restored draft becomes live when entered");
    }

    private static void TemplateRestore(LaboratoryCategory category)
    {
        var original = category.CreateRows();
        foreach (var row in original) row.ApplySex("Female");
        var restored = RestoreAndAssert(category.Code, original);
        if (category.HasTwoColumns)
            Check(restored.Any(row => row.TemplateColumn == 0) && restored.Any(row => row.TemplateColumn == 1), "Both template columns must survive");
        if (category.Code == "LABHEMA")
            Check(Find(restored, "Blood Type").ResultChoices.Count > 0, "Blood type dropdown must exist");
        if (category.Code == "LABURIA")
            Check(Find(restored, "pH").ResultChoices.Count > 0 && Find(restored, "Specific Gravity").ResultChoices.Count > 0, "Numeric editable dropdowns must exist");
        if (restored.Count > 0)
        {
            restored[0].Result = "Edited restored draft";
            Equal("", original[0].Result, "Restored rows cannot mutate the original form");
        }
    }

    private static string Payload(string firstName) => JsonSerializer.Serialize(new EntryDraft
    {
        FirstName = firstName, LastName = "Session Test", Sex = "Female", PregnancyStatus = "Unknown"
    });

    private static async Task<int> StaffAsync()
    {
        var name = "session_" + Guid.NewGuid().ToString("N");
        var role = (await DatabaseService.GetRolesAsync()).Single(role => role.Name == AccountRoles.Mls);
        var id = await DatabaseService.CreateUserAsync(new User
        {
            Username = name, FirstName = "Session", LastName = "Tester", EmailAddress = name + "@example.invalid",
            PasswordHash = PasswordHash.Value, RoleId = role.Id
        });
        using var connection = Open();
        Execute(connection, "UPDATE Users SET AccountStatus = 'Active' WHERE Id = $id;", ("$id", id));
        return id;
    }

    private static LabRequest Request(int user, string code)
    {
        var request = new LabRequest
        {
            SubmissionId = Guid.NewGuid(), LaboratoryCode = code, CreatedByUserId = user,
            FirstName = "Session", MiddleName = "Only", LastName = "Patient", Suffix = "Jr.",
            PatientAddress = "Synthetic test address", DateOfBirth = new DateTime(1995, 4, 3), Sex = "Female",
            PregnancyStatus = "Unknown", CivilStatus = "Single", PhysicianId = "Test Physician",
            DateTimeReceived = new DateTime(2026, 1, 2, 10, 30, 0), Specimen = "Test specimen",
            Results = Category(code).CreateRows().ToList()
        };
        foreach (var row in request.Results) row.ApplySex(request.Sex);
        request.Results[0].Result = "Test finding";
        return request;
    }

    private static LabRequest[] RequestsFromDraft(EntryDraft draft, int user) => draft.Labs.Where(lab => lab.IsSelected)
        .Select(lab => new LabRequest
        {
            SubmissionId = lab.SubmissionId ?? throw new InvalidOperationException("Selected draft lost its submission ID."),
            LaboratoryCode = lab.Code, CreatedByUserId = user, FirstName = draft.FirstName, MiddleName = draft.MiddleName,
            LastName = draft.LastName, Suffix = draft.Suffix, PatientAddress = draft.Address,
            DateOfBirth = draft.DateOfBirth!.Value.Date, Sex = draft.Sex, PregnancyStatus = draft.PregnancyStatus,
            CivilStatus = draft.CivilStatus, PhysicianId = draft.PhysicianId,
            DateTimeReceived = draft.ReceivedDate!.Value.Date + draft.ReceivedTime,
            Specimen = lab.Specimen ?? throw new InvalidOperationException("Selected draft lost its specimen."),
            Results = lab.RestoreRows(draft.Sex).ToList()
        }).ToArray();

    private static SqliteConnection Open()
    {
        var connection = new SqliteConnection(AppConfig.ConnectionString);
        connection.Open();
        return connection;
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static void Execute(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, sql, parameters);
        return command.ExecuteScalar();
    }

    private static string RowsJson(SqliteConnection connection, string sql)
    {
        using var command = Command(connection, sql);
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
            rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? null : reader.GetValue(i)).ToArray());
        return JsonSerializer.Serialize(rows);
    }

    private static string Snapshot(string[] tables)
    {
        using var connection = Open();
        return string.Join("\n", tables.Select(table => table + ":" + RowsJson(connection, $"SELECT * FROM \"{table}\" ORDER BY rowid;")));
    }

    private static string Schema(SqliteConnection connection, bool excludeDraft = false) => RowsJson(connection,
        "SELECT type, name, tbl_name, sql FROM sqlite_schema" + (excludeDraft ? " WHERE tbl_name <> 'AccountEntryDraft'" : "") + " ORDER BY type, name;");

    private static string NewTriggerName() => "SessionTests_" + Guid.NewGuid().ToString("N");

    private static void DropTestTrigger(string trigger)
    {
        Check(trigger.StartsWith("SessionTests_", StringComparison.Ordinal), "Only a test-owned trigger may be dropped");
        using var connection = Open();
        Execute(connection, $"DROP TRIGGER \"{trigger}\";");
    }

    private static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}, but the operation succeeded.");
    }

    private static async Task SqlFailureAsync(Func<Task> action, string message)
    {
        var error = await ThrowsAsync<SqliteException>(action);
        Equal(19, error.SqliteErrorCode, "Fault must be the injected SQLite constraint failure");
        Check(error.Message.Contains(message, StringComparison.Ordinal), "The injected failure must be visible to the caller");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{message}: expected <{expected}>, actual <{actual}>.");
    }
}

internal sealed class IsolatedDatabase : IDisposable
{
    private const string Variable = "MRHUMEDLIS_DATA_DIRECTORY";
    private readonly string? _previousDirectory = Environment.GetEnvironmentVariable(Variable);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "MRHUMedLIS.SessionTests-" + Guid.NewGuid().ToString("N"));

    public void Initialize()
    {
        Directory.CreateDirectory(_directory);
        using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json")));
        // Validate every configured file before AppConfig can initialize or touch a database.
        foreach (var name in new[] { "Default", "LaboratoryEntry" })
            InsideSandbox(new SqliteConnectionStringBuilder(settings.RootElement.GetProperty("ConnectionStrings").GetProperty(name).GetString()!).DataSource);
        var keyPath = InsideSandbox(settings.RootElement.GetProperty("Database").GetProperty("KeyFile").GetString()!);
        var key = Encoding.UTF8.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        try { File.WriteAllBytes(keyPath, ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(key); }
        Environment.SetEnvironmentVariable(Variable, _directory);
        // This is deliberately the first reference to AppConfig in the normal test process.
        var actual = new SqliteConnectionStringBuilder(AppConfig.ConnectionString).DataSource;
        if (!Path.GetFullPath(actual).StartsWith(_directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("AppConfig did not use the isolated data directory.");
        Console.WriteLine($"Isolated SQLCipher database: {actual}");
    }

    private string InsideSandbox(string file)
    {
        var path = Path.GetFullPath(Path.Combine(_directory, file));
        if (Path.IsPathRooted(file) || !path.StartsWith(_directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Test configuration must keep all database and key files inside its sandbox.");
        return path;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Environment.SetEnvironmentVariable(Variable, _previousDirectory);
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
