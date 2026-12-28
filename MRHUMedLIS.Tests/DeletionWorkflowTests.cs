using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

public static class DeletionWorkflowTests
{
    private const string Password = "Deletion-test-only1!";
    private static readonly string PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password, 12);
    private static readonly byte[] Signature = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a0uoAAAAASUVORK5CYII=");

    public static async Task<int> RunAsync()
    {
        var runner = new TestRunner();
        await runner.RunAsync("Deletion: isolated database prerequisites and workflows", async () =>
        {
            var directory = Environment.GetEnvironmentVariable("MRHUMEDLIS_DATA_DIRECTORY");
            Check(directory is not null && Path.GetFileName(directory).StartsWith("MRHUWorkflow_", StringComparison.Ordinal)
                && string.Equals(Path.GetDirectoryName(Path.GetFullPath(directory)), Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase),
                "Deletion tests require the runner's disposable database directory.");
            var settings = new SqliteConnectionStringBuilder(AppConfig.ConnectionString);
            Check(string.Equals(Path.GetDirectoryName(Path.GetFullPath(settings.DataSource)), Path.GetFullPath(directory!), StringComparison.OrdinalIgnoreCase),
                "Refusing to modify any database outside the isolated runner directory.");
            using var connection = new SqliteConnection(settings.ConnectionString);
            await connection.OpenAsync();
            Equal(10L, Scalar(connection, "PRAGMA user_version;"), "Version 10 prerequisite");
            Equal(1L, Scalar(connection, "PRAGMA foreign_keys;"), "Foreign-key enforcement");
            await runner.RunAsync("Deletion: fresh actor authorization, protected accounts and exact target confirmations", () => PermissionsAsync(connection));
            await runner.RunAsync("Deletion: super.admin shares the seeded superuser's authority and is itself protected", () => SuperAdminAsync(connection));
            await runner.RunAsync("Deletion: account removal preserves laboratory attribution, signatures, charts and every activity", () => RetentionAsync(connection));
            await runner.RunAsync("Deletion: actual administrator and unknown historical roles are never inferred as MLS", () => NonMlsAttributionAsync(connection));
            await runner.RunAsync("Deletion: pending/inactive accounts and privileged target restrictions", () => AccountStatusesAsync(connection));
            await runner.RunAsync("Deletion: archive, account, child and audit failures roll back atomically", () => RollbackAsync(connection));
            await runner.RunAsync("Deletion: entry cascades preserve all activities, attribution and non-reused identifiers", () => EntryDeletionAsync(connection));
            Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;"), "Final foreign-key integrity");
        });
        Console.WriteLine($"Deletion: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
    }

    private static async Task PermissionsAsync(SqliteConnection connection)
    {
        var admin = User(connection, AccountRoles.Administrator);
        var super = User(connection, AccountRoles.Superuser);
        var staff = User(connection, AccountRoles.Mls);
        var otherAdmin = User(connection, AccountRoles.Administrator);
        var otherSuper = User(connection, AccountRoles.Superuser);
        var pendingSuper = User(connection, AccountRoles.Superuser, "Pending");
        var inactiveSuper = User(connection, AccountRoles.Superuser, "Inactive");
        var reserved = User(connection, AccountRoles.Mls, username: "MRHU.SUPERUSER");
        var reservedSuperAdmin = User(connection, AccountRoles.Mls, username: "SUPER.ADMIN");
        var pendingAdmin = User(connection, AccountRoles.Administrator, "Pending");
        var inactiveAdmin = User(connection, AccountRoles.Administrator, "Inactive");
        var inactiveActorSuper = User(connection, AccountRoles.Superuser, "Inactive");
        var entry = await LabRequestService.CreateAsync(Request(staff.Id));
        var snapshot = Snapshot(connection);
        foreach (var actor in new[] { 0, -1, int.MaxValue, staff.Id, pendingAdmin.Id, inactiveAdmin.Id, inactiveActorSuper.Id })
        {
            await Reject<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(actor, staff.Id, staff.Username));
            await Reject<InvalidOperationException>(() => LabAdminService.DeleteEntryAsync(actor, entry.EntryId, entry.PatientId));
        }
        var permanent = PermanentActor(connection);
        foreach (var target in new[] { admin, otherAdmin, super, otherSuper })
            await Reject<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(admin.Id, target.Id, target.Username));
        foreach (var target in new[] { super, otherSuper, pendingSuper, inactiveSuper, reserved, reservedSuperAdmin })
            await Reject<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(permanent, target.Id, target.Username));
        // Sharing Settings and the administrator role does not carry deletion: only the seeded accounts delete at all.
        foreach (var actor in new[] { admin.Id, otherAdmin.Id, super.Id, otherSuper.Id })
        {
            await RejectPermanent<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(actor, staff.Id, staff.Username));
            await RejectPermanent<InvalidOperationException>(() => LabAdminService.DeleteEntryAsync(actor, entry.EntryId, entry.PatientId));
        }
        var permanentId = (int)Scalar(connection, "SELECT Id FROM Users WHERE Username='mrhu.superuser';");
        await Reject<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(permanent, permanentId, "mrhu.superuser"));
        foreach (var expected in new[] { "", null!, staff.Username.ToUpperInvariant(), " " + staff.Username, staff.Username + " ", otherAdmin.Username, "' OR 1=1;--" })
            await Reject<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(permanent, staff.Id, expected));
        foreach (var expected in new[] { "", null!, entry.PatientId.ToLowerInvariant(), " " + entry.PatientId, entry.PatientId + " ", "' OR 1=1;--" })
            await Reject<InvalidOperationException>(() => LabAdminService.DeleteEntryAsync(permanent, entry.EntryId, expected));
        await Reject<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(permanent, int.MaxValue, staff.Username));
        await Reject<InvalidOperationException>(() => LabAdminService.DeleteEntryAsync(permanent, int.MaxValue, entry.PatientId));
        Equal(snapshot, Snapshot(connection), "Denied calls leave all tables and sequences unchanged");
        Execute(connection, "UPDATE Users SET Username=@name WHERE Id=@id;", ("@name", staff.Username + "x"), ("@id", staff.Id));
        Execute(connection, "UPDATE laboratoryrequest SET PatientId=@name WHERE EntryId=@id;", ("@name", "renamed-" + entry.EntryId), ("@id", entry.EntryId));
        snapshot = Snapshot(connection);
        await Reject<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(permanent, staff.Id, staff.Username));
        await Reject<InvalidOperationException>(() => LabAdminService.DeleteEntryAsync(permanent, entry.EntryId, entry.PatientId));
        Equal(snapshot, Snapshot(connection), "Stale selections cannot target renamed rows");
    }

    private static async Task SuperAdminAsync(SqliteConnection connection)
    {
        var superAdmin = SuperAdminActor(connection);
        var permanent = PermanentActor(connection);
        Check(superAdmin > 0 && superAdmin != permanent, "The vendor super.admin account must exist beside the seeded superuser.");
        var target = User(connection, AccountRoles.Mls);
        var other = User(connection, AccountRoles.Mls);
        var entry = await LabRequestService.CreateAsync(Request(target.Id));
        var otherEntry = await LabRequestService.CreateAsync(Request(other.Id));
        // The vendor account holds exactly the seeded superuser's authority over saved records.
        await AccountAdminService.DeleteUserAsync(superAdmin, target.Id, target.Username);
        Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM DeletedUserAttribution WHERE UserId=@id;", ("@id", target.Id)), "super.admin deletion retains attribution");
        await LabAdminService.DeleteEntryAsync(superAdmin, entry.EntryId, entry.PatientId);
        Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM laboratoryrequest WHERE EntryId=@id;", ("@id", entry.EntryId)), "super.admin entry deletion removes only its target");
        // The vendor row is the last authority on the workstation, so neither the seeded identity nor the account that
        // carries it can remove it. The seeded identity cannot reach a superuser rank at all, and only the vendor
        // account takes one of those back for good.
        foreach (var (actor, id, username) in new[]
        {
            (permanent, superAdmin, "super.admin"), (superAdmin, superAdmin, "super.admin")
        })
            await Reject<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(actor, id, username));
        var rank = User(connection, AccountRoles.Superuser);
        await Reject<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(permanent, rank.Id, rank.Username));
        await AccountAdminService.DeleteUserAsync(superAdmin, rank.Id, rank.Username);
        Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM Users WHERE Id=@id;", ("@id", rank.Id)), "super.admin cannot delete a superuser account");
        // A case variant is an ordinary account and carries none of that authority.
        var variant = User(connection, AccountRoles.Superuser, username: "Super.Admin");
        await RejectPermanent<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(variant.Id, other.Id, other.Username));
        await RejectPermanent<InvalidOperationException>(() => LabAdminService.DeleteEntryAsync(variant.Id, otherEntry.EntryId, otherEntry.PatientId));
        Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM Users WHERE Id=@id;", ("@id", other.Id)), "A denied deletion must leave its target in place");
        Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM laboratoryrequest WHERE EntryId=@id;", ("@id", otherEntry.EntryId)), "A denied deletion must leave its entry in place");
    }

    private static async Task RetentionAsync(SqliteConnection connection)
    {
        var admin = User(connection, AccountRoles.Administrator);
        var permanent = PermanentActor(connection);
        var creator = User(connection, AccountRoles.Mls, first: "  Retained  ", middle: " Middle ", last: " Creator ", license: "0012345");
        var verifier = User(connection, AccountRoles.Mls, first: "Retained", middle: null, last: "Verifier", license: "0076543");
        var replacement = User(connection, AccountRoles.Mls);
        var entry = await LabRequestService.CreateAsync(Request(creator.Id));
        var unsigned = await LabRequestService.CreateAsync(Request(creator.Id));
        var other = await LabRequestService.CreateAsync(Request(replacement.Id));
        await SaveSignatoriesAsync(admin.Id, other.EntryId,
            [new() { Role = LabSignatory.Verifier, UserId = verifier.Id, Name = "ignored" }]);
        await SaveSignatoriesAsync(admin.Id, entry.EntryId,
        [
            new() { Role = LabSignatory.Pathologist, Name = LabSignatory.PathologistName, Signature = Signature.ToArray() },
            new() { Role = LabSignatory.Examiner, Name = "ignored", UserId = creator.Id, Signature = Signature.ToArray() },
            new() { Role = LabSignatory.Verifier, Name = "ignored", UserId = verifier.Id, Signature = Signature.ToArray() }
        ]);
        Execute(connection, "UPDATE LaboratoryRequestSignatory SET Name='Original signed examiner' WHERE EntryId=@id AND Role='Examiner';", ("@id", entry.EntryId));
        await LabAdminService.RecordPdfAsync(creator.Id, entry.EntryId);
        await LabAdminService.RecordPdfAsync(verifier.Id, entry.EntryId);
        foreach (var user in new[] { creator, verifier })
        {
            Execute(connection, "INSERT INTO PasswordResetRequests (UserId) VALUES (@id); INSERT INTO PasswordResetRequests (UserId,Status) VALUES (@id,'Consumed');", ("@id", user.Id));
            Execute(connection, "INSERT INTO ActivityLog (ActorUserId,ActorUsername,Action,TargetUserId,EntryId,Details) VALUES (@id,@name,'Recovery history',@id,@entry,'Keep original activity');",
                ("@id", user.Id), ("@name", user.Username), ("@entry", entry.EntryId));
        }
        Execute(connection, """
            INSERT INTO LaboratoryRequestSerial VALUES ('LABCLCH',@id,99)
            ON CONFLICT (LaboratoryCode, CreatedByUserId) DO UPDATE SET LastSerial = excluded.LastSerial;
            """, ("@id", creator.Id));
        var lab = LaboratorySnapshot(connection);
        var summaries = new Dictionary<LaboratoryEntryGrouping, string>();
        foreach (var grouping in Enum.GetValues<LaboratoryEntryGrouping>())
            summaries[grouping] = JsonSerializer.Serialize(await LabAdminService.GetStatusAsync(admin.Id, grouping));
        var activity = await AuditService.GetActivitySummaryAsync(admin.Id);
        foreach (var user in new[] { verifier, creator })
        {
            var logs = Logs(connection);
            var lastLog = Scalar(connection, "SELECT COALESCE(MAX(Id),0) FROM ActivityLog;");
            await AccountAdminService.DeleteUserAsync(permanent, user.Id, user.Username);
            AssertAuditAppended(connection, logs, lastLog, "AccountDeleted", permanent, user.Id, null, user.Username);
            Equal(lab, LaboratorySnapshot(connection), "Account deletion leaves every laboratory column, child, serial and sequence untouched");
            Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM PasswordResetRequests WHERE UserId=@id;", ("@id", user.Id)), "Recovery credentials cascade");
            Check(await DatabaseService.GetUserByUsernameAsync(user.Username) is null, "Login lookup must no longer return the deleted credential hash.");
            Check((await AccountAdminService.GetUsersAsync(admin.Id)).All(item => item.Id != user.Id), "Deleted account is absent from management.");
            await Reject<InvalidOperationException>(() => LabAdminService.GetEntryAsync(user.Id, entry.EntryId));
            await Reject<InvalidOperationException>(() => LabRequestService.CreateAsync(Request(user.Id)));
            var after = Snapshot(connection);
            await Reject<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(permanent, user.Id, user.Username));
            Equal(after, Snapshot(connection), "Repeated deletion cannot alter the archive or append another event");
        }
        Equal("Retained Middle Creator", Text(connection, "SELECT FullName FROM DeletedUserAttribution WHERE UserId=@id;", ("@id", creator.Id)), "Trimmed complete attribution name");
        Equal("Retained Verifier", Text(connection, "SELECT FullName FROM DeletedUserAttribution WHERE UserId=@id;", ("@id", verifier.Id)), "Optional middle name attribution");
        var saved = await LabAdminService.GetEntryAsync(admin.Id, entry.EntryId);
        Equal("Retained Middle Creator", saved.EnteredByName, "Archived creator name");
        Equal("0012345", saved.EnteredByPrcLicenseNumber, "Archived creator PRC");
        Equal(creator.Id, saved.CreatedByUserId, "Historical creator ID");
        Check(saved.IsCreatorDeleted, "Archived creator is explicitly identified for read-only report attribution.");
        foreach (var (role, user, license, name) in new[]
        {
            (LabSignatory.Examiner, creator, "0012345", "Original signed examiner"),
            (LabSignatory.Verifier, verifier, "0076543", "Retained Verifier")
        })
        {
            var signatory = saved.Signatories.Single(item => item.Role == role);
            Equal<int?>(user.Id, signatory.UserId, "Archived signatory retains its ID");
            Equal(name, signatory.Name, "Saved signature name is not replaced by archive display name");
            Equal(license, signatory.PrcLicenseNumber, "Archived signatory license");
            Check(signatory.IsUserDeleted, "Archived signatures are identified as read-only in reports.");
            Check(Signature.SequenceEqual(signatory.Signature!), "Signature bytes remain identical.");
            var choice = (await LabAdminService.GetSignatoryChoicesAsync(admin.Id)).Single(item => item.UserId == user.Id && item.Role == role);
            Equal(license, choice.PrcLicenseNumber, "Historical choice has its retained license");
            Check((await LabAdminService.GetMlsStaffAsync(admin.Id)).All(item => item.Id != user.Id), "Archived users cannot be selected as new active staff.");
        }
        var html = LabReportHtml.Build(saved);
        foreach (var text in new[] { "Original signed examiner", "Retained Verifier", "0012345", "0076543", Convert.ToBase64String(Signature) })
            Check(html.Contains(text, StringComparison.Ordinal), "Reprint must retain " + text);
        foreach (var grouping in Enum.GetValues<LaboratoryEntryGrouping>())
            Equal(summaries[grouping], JsonSerializer.Serialize(await LabAdminService.GetStatusAsync(admin.Id, grouping)), "All laboratory chart groups remain unchanged");
        var drilldown = await LabAdminService.GetEntriesAsync(admin.Id, "", new LaboratoryEntryFilter(LaboratoryEntryGrouping.MedicalTechnologist, creator.Id.ToString(CultureInfo.InvariantCulture)));
        Check(drilldown.Select(item => item.EntryId).Order().SequenceEqual(new[] { entry.EntryId, unsigned.EntryId }.Order()), "Archived creator drill-down retains exact members.");
        Check(drilldown.All(item => item.EnteredByName == saved.EnteredByName && item.EnteredByPrcLicenseNumber == "0012345"), "List attribution matches report attribution.");
        var activityAfter = await AuditService.GetActivitySummaryAsync(admin.Id);
        foreach (var user in new[] { creator, verifier })
            Equal(activity.Single(slice => slice.Key == user.Id.ToString()), activityAfter.Single(slice => slice.Key == user.Id.ToString()), "Deleted actor activity chart retains original username and count");

        var signatoryRows = Rows(connection, "SELECT * FROM LaboratoryRequestSignatory WHERE EntryId=@id AND Role<>'Pathologist' ORDER BY Role;", ("@id", entry.EntryId));
        await SaveSignatoriesAsync(admin.Id, entry.EntryId, saved.Signatories);
        Equal(signatoryRows, Rows(connection, "SELECT * FROM LaboratoryRequestSignatory WHERE EntryId=@id AND Role<>'Pathologist' ORDER BY Role;", ("@id", entry.EntryId)), "Retaining deleted signatures does not rewrite even updater or timestamp");
        var withoutImage = (await LabAdminService.GetEntryAsync(admin.Id, other.EntryId)).Signatories;
        Check(withoutImage.Single().Signature is null, "Fixture has an explicitly saved signatory without an image.");
        var unsignedRows = Rows(connection, "SELECT * FROM LaboratoryRequestSignatory WHERE EntryId=@id;", ("@id", other.EntryId));
        await SaveSignatoriesAsync(admin.Id, other.EntryId, withoutImage);
        Equal(unsignedRows, Rows(connection, "SELECT * FROM LaboratoryRequestSignatory WHERE EntryId=@id;", ("@id", other.EntryId)), "A saved null signature is retained without fabricating an image");
        withoutImage.Single().Signature = Signature.ToArray();
        var beforeImage = Snapshot(connection);
        await Reject<ArgumentException>(() => SaveSignatoriesAsync(admin.Id, other.EntryId, withoutImage));
        Equal(beforeImage, Snapshot(connection), "No new signature may be added for a deleted account");
        foreach (var role in new[] { LabSignatory.Examiner, LabSignatory.Verifier })
        {
            foreach (var change in new Action<LabSignatory>[]
            {
                item => item.Name += " ", item => item.Name = "Forged name", item => item.UserId = int.MaxValue,
                item => item.Signature = null, item => item.Signature = Signature.Concat(new byte[] { 1 }).ToArray(),
                item => item.Role = role == LabSignatory.Examiner ? LabSignatory.Verifier : LabSignatory.Examiner
            })
            {
                var altered = Copy(saved.Signatories.Single(item => item.Role == role));
                change(altered);
                var before = Snapshot(connection);
                await Reject<ArgumentException>(() => SaveSignatoriesAsync(admin.Id, entry.EntryId, [altered]));
                Equal(before, Snapshot(connection), "Rejected deleted-user signatory changes are fully atomic");
            }
        }
        foreach (var destination in new[] { unsigned, other })
        {
            foreach (var signatory in saved.Signatories.Where(item => item.UserId is not null))
            {
                var before = Snapshot(connection);
                await Reject<ArgumentException>(() => SaveSignatoriesAsync(admin.Id, destination.EntryId, [Copy(signatory)]));
                Equal(before, Snapshot(connection), "A historical signature cannot be copied into another entry");
            }
        }
        await Reject<ArgumentException>(() => SaveSignatoriesAsync(admin.Id, unsigned.EntryId,
            [new() { Role = LabSignatory.Examiner, UserId = creator.Id, Name = saved.EnteredByName }]));
        var live = new LabSignatory { Role = LabSignatory.Verifier, UserId = replacement.Id, Name = "untrusted", PrcLicenseNumber = "untrusted" };
        await SaveSignatoriesAsync(admin.Id, entry.EntryId, [Copy(saved.Signatories.Single(item => item.Role == LabSignatory.Examiner)), live]);
        Equal("Fixture Middle Staff", live.Name, "Live account validation still canonicalizes names");
        Equal("", live.PrcLicenseNumber, "Live account validation still canonicalizes licenses");
        var beforeRestore = Snapshot(connection);
        await Reject<ArgumentException>(() => SaveSignatoriesAsync(admin.Id, entry.EntryId, saved.Signatories));
        Equal(beforeRestore, Snapshot(connection), "A removed deleted verifier signature cannot be reattached later");
    }

    private static async Task NonMlsAttributionAsync(SqliteConnection connection)
    {
        var super = User(connection, AccountRoles.Superuser);
        foreach (var archivedRole in new[] { AccountRoles.Administrator, "" })
        {
            var creator = User(connection, AccountRoles.Mls, first: "Historical", middle: null, last: "Creator", license: "0098765");
            var entry = await LabRequestService.CreateAsync(Request(creator.Id));
            await SaveSignatoriesAsync(super.Id, entry.EntryId,
                [new() { Role = LabSignatory.Examiner, UserId = creator.Id, Name = "ignored", Signature = Signature.ToArray() }]);
            if (archivedRole == AccountRoles.Administrator)
            {
                // A formerly authorized creator can now be an administrator; report attribution
                // must use the actual account role, never infer MLS from its historical entries.
                Execute(connection, "UPDATE Users SET RoleId=(SELECT RoleId FROM Roles WHERE RoleName=@role) WHERE Id=@id;",
                    ("@role", archivedRole), ("@id", creator.Id));
                var live = await LabAdminService.GetEntryAsync(super.Id, entry.EntryId);
                Equal(archivedRole, live.EnteredByRoleName, "Live administrator creator role");
                Equal(archivedRole, live.Signatories.Single().UserRoleName, "Live administrator signatory role");
                Check(!LabReportHtml.Build(live).Contains("Historical Creator, RMT", StringComparison.Ordinal), "A live administrator is not labeled RMT.");
                await AccountAdminService.DeleteUserAsync(PermanentActor(connection), creator.Id, creator.Username);
            }
            else
            {
                // Reproduce a v4 archive, which retained a license and name but no known role.
                Execute(connection, """
                    INSERT INTO DeletedUserAttribution (UserId, FullName, PrcLicenseNumber)
                    SELECT Id, 'Historical Creator', PrcLicenseNumber FROM Users WHERE Id=@id;
                    DELETE FROM Users WHERE Id=@id;
                    """, ("@id", creator.Id));
            }
            Equal(archivedRole, Text(connection, "SELECT RoleName FROM DeletedUserAttribution WHERE UserId=@id;", ("@id", creator.Id)), "Exact archived role, including unknown");
            var saved = await LabAdminService.GetEntryAsync(super.Id, entry.EntryId);
            var listed = (await LabAdminService.GetEntriesAsync(super.Id, entry.PatientId)).Single();
            foreach (var record in new[] { saved, listed })
            {
                Equal(archivedRole, record.EnteredByRoleName, "Loaded historical creator is never inferred as MLS");
                Equal("Historical Creator", record.EnteredByName, "Historical creator name");
                Equal("0098765", record.EnteredByPrcLicenseNumber, "A retained PRC license does not imply an MLS role");
                Check(record.IsCreatorDeleted, "Creator remains explicitly marked as deleted.");
            }
            var examiner = saved.Signatories.Single();
            var choice = (await LabAdminService.GetSignatoryChoicesAsync(super.Id)).Single(item => item.UserId == creator.Id && item.Role == LabSignatory.Examiner);
            foreach (var signatory in new[] { examiner, choice })
            {
                Equal(archivedRole, signatory.UserRoleName, "Historical signatory role comes only from the archive");
                Equal("Historical Creator", signatory.Name, "Historical signatory name remains undecorated");
                Equal("0098765", signatory.PrcLicenseNumber, "Historical signatory license survives");
                Check(signatory.IsUserDeleted, "Historical signatory stays marked as a deleted account.");
            }
            Check(Signature.SequenceEqual(examiner.Signature!), "The saved entry carries the historical signature.");
            Check(choice.Signature is null, "Name suggestions stay light so a preview never reads the whole signature archive.");
            var attached = await LabAdminService.GetSignatorySignatureAsync(super.Id, choice.Role, choice.Name, choice.UserId);
            Check(Signature.SequenceEqual(attached!), "The historical signature is still attached when that name is chosen.");
            Check((await LabAdminService.GetMlsStaffAsync(super.Id)).All(item => item.Id != creator.Id), "Historical accounts are not active MLS choices.");
            var html = LabReportHtml.Build(saved);
            Check(html.Contains("Historical Creator", StringComparison.Ordinal) && html.Contains("0098765", StringComparison.Ordinal), "Reports retain known attribution.");
            Check(!html.Contains("Historical Creator, RMT", StringComparison.Ordinal), "Neither an administrator nor an unknown archived role gains MLS credentials.");
            var rows = LaboratorySnapshot(connection);
            examiner.UserRoleName = AccountRoles.Mls;
            examiner.PrcLicenseNumber = "untrusted";
            await SaveSignatoriesAsync(super.Id, entry.EntryId, saved.Signatories);
            Equal(archivedRole, examiner.UserRoleName, "Retaining a signature restores the actual archived role, not caller-supplied MLS attribution");
            Equal("0098765", examiner.PrcLicenseNumber, "Retaining a signature restores the actual archived license");
            Equal(rows, LaboratorySnapshot(connection), "Retaining non-MLS historical signatures leaves all saved laboratory data untouched");
        }
    }

    private static async Task AccountStatusesAsync(SqliteConnection connection)
    {
        var admin = User(connection, AccountRoles.Administrator);
        foreach (var status in new[] { "Active", "Pending", "Inactive" })
        {
            var target = User(connection, AccountRoles.Mls, status);
            await AccountAdminService.DeleteUserAsync(PermanentActor(connection), target.Id, target.Username);
            Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM DeletedUserAttribution WHERE UserId=@id;", ("@id", target.Id)), "Every deletable status retains attribution");
            var privileged = User(connection, AccountRoles.Administrator, status);
            await Reject<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(admin.Id, privileged.Id, privileged.Username));
            await AccountAdminService.DeleteUserAsync(PermanentActor(connection), privileged.Id, privileged.Username);
        }
    }

    private static async Task RollbackAsync(SqliteConnection connection)
    {
        var admin = User(connection, AccountRoles.Administrator);
        var permanent = PermanentActor(connection);
        var target = User(connection, AccountRoles.Mls);
        var entry = await LabRequestService.CreateAsync(Request(target.Id));
        await SaveSignatoriesAsync(admin.Id, entry.EntryId,
            [new() { Role = LabSignatory.Examiner, UserId = target.Id, Name = "fixture", Signature = Signature.ToArray() }]);
        Execute(connection, "INSERT INTO PasswordResetRequests (UserId) VALUES (@id);", ("@id", target.Id));
        foreach (var failure in new[]
        {
            "BEFORE INSERT ON DeletedUserAttribution",
            "BEFORE DELETE ON Users",
            "BEFORE INSERT ON ActivityLog WHEN NEW.Action='AccountDeleted'"
        })
        {
            Execute(connection, $"CREATE TRIGGER DeletionFailure {failure} BEGIN SELECT RAISE(ABORT,'isolated failure'); END;");
            try
            {
                var before = Snapshot(connection);
                await Reject<SqliteException>(() => AccountAdminService.DeleteUserAsync(permanent, target.Id, target.Username));
                Equal(before, Snapshot(connection), "Failed account deletion rolls back archive, login, reset requests, logs and sequences");
            }
            finally { Execute(connection, "DROP TRIGGER DeletionFailure;"); }
        }
        foreach (var failure in new[]
        {
            "BEFORE DELETE ON LaboratoryRequestResult",
            "BEFORE INSERT ON ActivityLog WHEN NEW.Action='LaboratoryEntryDeleted'"
        })
        {
            Execute(connection, $"CREATE TRIGGER DeletionFailure {failure} BEGIN SELECT RAISE(ABORT,'isolated failure'); END;");
            try
            {
                var before = Snapshot(connection);
                await Reject<SqliteException>(() => LabAdminService.DeleteEntryAsync(permanent, entry.EntryId, entry.PatientId));
                Equal(before, Snapshot(connection), "Failed entry deletion rolls back parent, cascading children, audit and counters");
            }
            finally { Execute(connection, "DROP TRIGGER DeletionFailure;"); }
        }
        await AccountAdminService.DeleteUserAsync(permanent, target.Id, target.Username);
        await LabAdminService.DeleteEntryAsync(permanent, entry.EntryId, entry.PatientId);
        Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM DeletedUserAttribution WHERE UserId=@id;", ("@id", target.Id)), "Archive remains after deletion retry and last laboratory removal");
    }

    private static async Task EntryDeletionAsync(SqliteConnection connection)
    {
        var admin = User(connection, AccountRoles.Administrator);
        var permanent = PermanentActor(connection);
        var creator = User(connection, AccountRoles.Mls);
        var another = User(connection, AccountRoles.Mls);
        var survivor = await LabRequestService.CreateAsync(Request(creator.Id));
        var entry = await LabRequestService.CreateAsync(Request(creator.Id));
        await SaveSignatoriesAsync(admin.Id, entry.EntryId,
            [new() { Role = LabSignatory.Examiner, UserId = creator.Id, Name = "fixture", Signature = Signature.ToArray() }]);
        await LabAdminService.RecordPdfAsync(creator.Id, entry.EntryId);
        Execute(connection, """
            INSERT INTO LaboratoryRequestSerial VALUES ('LABCLCH',@id,1000)
            ON CONFLICT (LaboratoryCode, CreatedByUserId) DO UPDATE SET LastSerial = excluded.LastSerial;
            """, ("@id", creator.Id));
        await AccountAdminService.DeleteUserAsync(permanent, creator.Id, creator.Username);
        var archive = Rows(connection, "SELECT * FROM DeletedUserAttribution ORDER BY UserId;");
        var serials = Rows(connection, "SELECT * FROM LaboratoryRequestSerial ORDER BY LaboratoryCode, CreatedByUserId;");
        var sequence = Scalar(connection, "SELECT seq FROM sqlite_sequence WHERE name='laboratoryrequest';");
        var logs = Logs(connection);
        var lastLog = Scalar(connection, "SELECT MAX(Id) FROM ActivityLog;");
        var survivorBefore = JsonSerializer.Serialize(await LabAdminService.GetEntryAsync(admin.Id, survivor.EntryId));
        await LabAdminService.DeleteEntryAsync(permanent, entry.EntryId, entry.PatientId);
        AssertAuditAppended(connection, logs, lastLog, "LaboratoryEntryDeleted", permanent, null, entry.EntryId, entry.PatientId);
        Check(Text(connection, "SELECT Details FROM ActivityLog WHERE Id>@id;", ("@id", lastLog)).Contains("Fixture Patient", StringComparison.Ordinal), "Entry deletion audit retains useful patient-name context.");
        foreach (var table in new[] { "laboratoryrequest", "LaboratoryRequestResult", "LaboratoryRequestSignatory" })
            Equal(0L, Scalar(connection, $"SELECT COUNT(*) FROM {table} WHERE EntryId=@id;", ("@id", entry.EntryId)), "Only selected parent and its children are deleted");
        Equal(survivorBefore, JsonSerializer.Serialize(await LabAdminService.GetEntryAsync(admin.Id, survivor.EntryId)), "Other historical laboratory entry is unchanged");
        Equal(archive, Rows(connection, "SELECT * FROM DeletedUserAttribution ORDER BY UserId;"), "Entry deletion never purges attribution");
        Equal(serials, Rows(connection, "SELECT * FROM LaboratoryRequestSerial ORDER BY LaboratoryCode, CreatedByUserId;"), "Serial table is untouched");
        Equal(sequence, Scalar(connection, "SELECT seq FROM sqlite_sequence WHERE name='laboratoryrequest';"), "Highest deleted EntryId remains reserved");
        var after = Snapshot(connection);
        await Reject<InvalidOperationException>(() => LabAdminService.DeleteEntryAsync(permanent, entry.EntryId, entry.PatientId));
        Equal(after, Snapshot(connection), "Repeated entry deletion fails without appending an event");
        var next = await LabRequestService.CreateAsync(Request(another.Id));
        Equal(sequence + 1, (long)next.EntryId, "New entry does not reuse highest deleted identifier");
        Check(next.PatientId != entry.PatientId, "Patient identifier is not reused.");
        await LabAdminService.DeleteEntryAsync(permanent, survivor.EntryId, survivor.PatientId);
        Equal(archive, Rows(connection, "SELECT * FROM DeletedUserAttribution ORDER BY UserId;"), "Seeded account deletion of final historical entry retains attribution");
        var latestUser = User(connection, AccountRoles.Mls);
        var userSequence = Scalar(connection, "SELECT seq FROM sqlite_sequence WHERE name='Users';");
        await AccountAdminService.DeleteUserAsync(permanent, latestUser.Id, latestUser.Username);
        var recreated = User(connection, AccountRoles.Mls, username: latestUser.Username);
        Equal(userSequence + 1, (long)recreated.Id, "Recreated username receives a new ID, never archived identity");
        Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM DeletedUserAttribution WHERE UserId=@id;", ("@id", latestUser.Id)), "Old identity attribution survives username reuse");
    }
    // Only the seeded accounts may delete anything, so every successful deletion in these cases is attributed to one of them.
    private static int PermanentActor(SqliteConnection connection) =>
        (int)Scalar(connection, "SELECT Id FROM Users WHERE Username COLLATE BINARY = 'mrhu.superuser' AND AccountStatus = 'Active';");

    private static int SuperAdminActor(SqliteConnection connection) =>
        (int)Scalar(connection, "SELECT Id FROM Users WHERE Username COLLATE BINARY = 'super.admin' AND AccountStatus = 'Active';");

    private static async Task RejectPermanent<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T error)
        {
            Check(error.Message.Contains("mrhu.superuser", StringComparison.Ordinal), "A refusal must name the seeded accounts that may delete: " + error.Message);
            return;
        }
        throw new TestFailure("Expected " + typeof(T).Name + ".");
    }

    private static User User(SqliteConnection connection, string role, string status = "Active", string first = "Fixture", string? middle = "Middle", string last = "Staff", string license = "", string? username = null)
    {
        var user = new User { Username = username ?? "deletion_" + Guid.NewGuid().ToString("N"), FirstName = first, MiddleName = middle ?? "", LastName = last, PrcLicenseNumber = license };
        user.Id = (int)Scalar(connection, """
            INSERT INTO Users (Username,FirstName,MiddleName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus,PrcLicenseNumber)
            SELECT @username,@first,@middle,@last,@email,@hash,RoleId,@status,@license FROM Roles WHERE RoleName=@role RETURNING Id;
            """, ("@username", user.Username), ("@first", first), ("@middle", (object?)middle ?? DBNull.Value), ("@last", last),
            ("@email", Guid.NewGuid().ToString("N") + "@example.invalid"), ("@hash", PasswordHash), ("@status", status), ("@license", license), ("@role", role));
        Check(user.Id > 0, "Fixture role must already exist.");
        return user;
    }

    private static LabRequest Request(int creator) => new()
    {
        CreatedByUserId = creator, LaboratoryCode = "LABCLCH", FirstName = "Fixture", LastName = "Patient",
        PatientAddress = "Isolated test address", DateOfBirth = new DateTime(2000, 1, 1), Sex = "Female", CivilStatus = "Single",
        PhysicianId = "Fixture physician", Specimen = "Blood", DateTimeReceived = new DateTime(2026, 1, 1, 9, 15, 0),
        Results = [new() { Test = "Fixture test", Result = "4", Unit = "mg/dL", ReferenceRange = "1-3", LowerLimit = "1", UpperLimit = "3" }]
    };

    // These deletion tests exercise retained-account rules, not stale report drafts.
    private static async Task<string> SaveSignatoriesAsync(int actorId, int entryId, IReadOnlyList<LabSignatory> signatories)
    {
        var current = await LabAdminService.GetEntryAsync(actorId, entryId);
        return await LabAdminService.UpdateSignatoriesAsync(actorId, entryId, signatories, current.ResultsRevision);
    }

    private static LabSignatory Copy(LabSignatory value) => new()
    {
        Role = value.Role, UserId = value.UserId, Name = value.Name, Signature = value.Signature?.ToArray(), PrcLicenseNumber = value.PrcLicenseNumber
    };

    private static string LaboratorySnapshot(SqliteConnection connection) => string.Join("\n",
        Rows(connection, "SELECT * FROM laboratoryrequest ORDER BY EntryId;"),
        Rows(connection, "SELECT * FROM LaboratoryRequestResult ORDER BY EntryId,RowNumber;"),
        Rows(connection, "SELECT rowid,* FROM LaboratoryRequestSignatory ORDER BY EntryId,Role;"),
        Rows(connection, "SELECT * FROM LaboratoryRequestSerial ORDER BY LaboratoryCode,CreatedByUserId;"),
        Rows(connection, "SELECT * FROM sqlite_sequence WHERE name='laboratoryrequest';"));

    private static string Snapshot(SqliteConnection connection) => string.Join("\n", LaboratorySnapshot(connection), Logs(connection),
        Rows(connection, "SELECT * FROM Users ORDER BY Id;"), Rows(connection, "SELECT * FROM PasswordResetRequests ORDER BY Id;"),
        Rows(connection, "SELECT * FROM DeletedUserAttribution ORDER BY UserId;"), Rows(connection, "SELECT * FROM ApplicationSettings ORDER BY SettingKey;"),
        Rows(connection, "SELECT * FROM sqlite_sequence ORDER BY name;"));

    private static string Logs(SqliteConnection connection) => Rows(connection, "SELECT * FROM ActivityLog ORDER BY Id;");

    private static void AssertAuditAppended(SqliteConnection connection, string previous, long lastId, string action, int actor, int? target, int? entry, string context)
    {
        Equal(previous, Rows(connection, "SELECT * FROM ActivityLog WHERE Id<=@id ORDER BY Id;", ("@id", lastId)), "Every pre-existing activity field is retained exactly");
        Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM ActivityLog WHERE Id>@id;", ("@id", lastId)), "Exactly one new activity");
        Equal(1L, Scalar(connection, """
            SELECT COUNT(*) FROM ActivityLog WHERE Id>@last AND Action=@action AND ActorUserId=@actor
                AND TargetUserId IS @target AND EntryId IS @entry AND instr(Details,@context)>0;
            """, ("@last", lastId), ("@action", action), ("@actor", actor), ("@target", (object?)target ?? DBNull.Value),
            ("@entry", (object?)entry ?? DBNull.Value), ("@context", context)), "Deletion audit has original target identity and actor");
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        var command = new SqliteCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static long Scalar(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, sql, parameters);
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static string Text(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, sql, parameters);
        return command.ExecuteScalar() as string ?? "";
    }

    private static void Execute(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static string Rows(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, sql, parameters);
        using var reader = command.ExecuteReader();
        var rows = new List<object[]>();
        while (reader.Read())
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(values);
        }
        return JsonSerializer.Serialize(rows);
    }

    private static async Task Reject<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T error)
        {
            if (error is SqliteException sqlite) Equal(19, sqlite.SqliteErrorCode, "Injected failure must be a constraint failure");
            return;
        }
        throw new TestFailure("Expected " + typeof(T).Name + ".");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new TestFailure(message); }
    private static void Equal<T>(T expected, T actual, string message) => Check(EqualityComparer<T>.Default.Equals(expected, actual), message + " does not match.");
}
