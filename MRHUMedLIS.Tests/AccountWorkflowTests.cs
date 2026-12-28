using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

public static class AccountWorkflowTests
{
    private static readonly Assembly Assembly = typeof(DatabaseService).Assembly;

    public static async Task<int> RunAsync()
    {
        var runner = new TestRunner();
        await ContractsAsync(runner);
        await ValidationAsync(runner);
        await runner.RunAsync("Accounts: seeded default credentials are detected and forced to change", DefaultSeedGuardAsync);
        await runner.RunAsync("SQLite: isolated schemas and seed are repeatable without changing accounts", SeedSmokeAsync);
        await runner.RunAsync("Accounts: SQLite prerequisites and exact-ID fixture cleanup", () => IntegrationAsync(runner));
        await runner.RunAsync("Accounts: operator password reset changes, audits, and refuses reuse", OperatorPasswordCommandAsync);
        Console.WriteLine($"Accounts: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
    }

    private static async Task SeedSmokeAsync()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Password=isolated-account-seed;Foreign Keys=True");
        await connection.OpenAsync();
        async Task Seed()
        {
            foreach (var file in new[] { "UserDatabase.sql", "LaboratoryEntryDatabase.sql" })
                await Execute(connection, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Database", file)));
        }
        await Seed();
        Check(await Scalar<int>(connection, "SELECT COUNT(*) FROM Roles;") == 3, "Exactly three canonical roles are seeded.");
        foreach (var role in new[] { AccountRoles.Mls, AccountRoles.Administrator, AccountRoles.Superuser })
            Check(await Scalar<int>(connection, "SELECT COUNT(*) FROM Roles WHERE RoleName=@role;", ("@role", role)) == 1, "Missing canonical role " + role);
        Check(await Scalar<int>(connection, """
            SELECT COUNT(*) FROM sqlite_master WHERE type='table'
                AND name IN ('Users','PasswordResetRequests','ActivityLog','laboratoryrequest','LaboratoryRequestResult','LaboratoryRequestSerial');
            """) == 6, "Both account and laboratory schemas must coexist.");
        Check(await Scalar<int>(connection, "SELECT COUNT(*) FROM pragma_table_info('Users') WHERE name='AccountStatus';") == 1, "Account status column missing.");
        var seeded = await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM Users ORDER BY Id;");
        Check(seeded.Count > 0, "An initial administrator must be seeded.");
        Check(await Scalar<int>(connection, """
            SELECT COUNT(*) FROM Users u JOIN Roles r ON r.RoleId=u.RoleId
            WHERE u.Username='mrhu_db' AND u.AccountStatus='Active' AND r.RoleName=@role AND u.PasswordHash LIKE '$2a$12$%';
            """, ("@role", AccountRoles.Administrator)) == 1, "Seeded database administrator credentials/status incorrect.");
        var fixture = Draft(await Scalar<int>(connection, "SELECT RoleId FROM Roles WHERE RoleName=@role;", ("@role", AccountRoles.Mls)));
        fixture.Id = await Scalar<int>(connection, """
            INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
            VALUES(@username,'Account','Test',@email,@hash,@role,'Pending') RETURNING Id;
            """, ("@username", fixture.Username), ("@email", fixture.EmailAddress), ("@hash", InitialHash), ("@role", fixture.RoleId));
        var before = (await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM Users ORDER BY Id;")).ToJsonString();
        var rolesBefore = (await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM Roles ORDER BY RoleId;")).ToJsonString();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await Seed();
            Check(before == (await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM Users ORDER BY Id;")).ToJsonString(), "Repeated schema/seed execution changed identities, credentials or Pending status.");
            Check(rolesBefore == (await LabRequestTests.ReadRowsAsync(connection, "SELECT * FROM Roles ORDER BY RoleId;")).ToJsonString(), "Repeated seeding changed role identities or duplicated roles.");
            Check(await Scalar<int>(connection, "PRAGMA foreign_keys;") == 1, "Schema initialization must retain FK enforcement.");
        }
    }

    private const string InitialPassword = "Account-test-pass1!";
    private static readonly string InitialHash = BCrypt.Net.BCrypt.HashPassword(InitialPassword, workFactor: 12);

    private static User Draft(int roleId = 1) => new()
    {
        Username = "accttest_" + Guid.NewGuid().ToString("N"), FirstName = "Account", LastName = "Test",
        EmailAddress = Guid.NewGuid().ToString("N") + "@example.invalid", RoleId = roleId,
        PasswordHash = InitialHash, AccountStatus = "Active"
    };

    private static async Task ValidationAsync(TestRunner runner)
    {
        foreach (var field in new[] { "Username", "FirstName", "MiddleName", "LastName", "EmailAddress", "PrcLicenseNumber" })
            await runner.RunAsync("Validation: service rejects oversized " + field, async () =>
            {
                var user = Draft();
                typeof(User).GetProperty(field)!.SetValue(user, new string('x', field == "EmailAddress" ? 257 : 51));
                await Throws<ArgumentException>(() => DatabaseService.CreateUserAsync(user));
                await Throws<ArgumentException>(() => AccountAdminService.CreateUserAsync(0, user, InitialPassword));
                await Throws<ArgumentException>(() => AccountAdminService.UpdateUserAsync(0, user));
            });
        await runner.RunAsync("Validation: PRC license rejects control characters at all account write boundaries", async () =>
        {
            foreach (var license in new[] { "123\n456", "123\0", "123\t456" })
            {
                var user = Draft(); user.PrcLicenseNumber = license;
                await Throws<ArgumentException>(() => DatabaseService.CreateUserAsync(user));
                await Throws<ArgumentException>(() => AccountAdminService.CreateUserAsync(0, user, InitialPassword));
                await Throws<ArgumentException>(() => AccountAdminService.UpdateUserAsync(0, user));
            }
        });
        foreach (var email in new[] { "not-email", "Display <valid@example.invalid>", "valid@example.invalid\r\n" })
            await runner.RunAsync("Validation: invalid email is rejected at service boundary", async () =>
            {
                var user = Draft(); user.EmailAddress = email;
                await Throws<ArgumentException>(() => DatabaseService.CreateUserAsync(user));
                await Throws<ArgumentException>(() => AccountAdminService.UpdateUserAsync(0, user));
            });
        foreach (var hash in new[] { "plaintext", "", new string('a', 101), "$2a$11$ZwOfOVycE1GpZ6bYsCEce.yJXEipFKcSVRBb36Q0QBQ7tN4wxBLbW" })
            await runner.RunAsync("Validation: registration rejects invalid or weak BCrypt hash", async () =>
            {
                var user = Draft(); user.PasswordHash = hash;
                await Throws<ArgumentException>(() => DatabaseService.CreateUserAsync(user));
            });
        foreach (var password in new[] { "short", new string('a', 73), new string('é', 37), "abcdefgh\0", "        " })
            await runner.RunAsync("Validation: reset/create enforce BCrypt password bounds", async () =>
            {
                await Throws<ArgumentException>(() => AccountRecoveryService.CompleteAsync("unused", "unused", password));
                await Throws<ArgumentException>(() => AccountAdminService.CreateUserAsync(0, Draft(), password));
            });
        await runner.RunAsync("Recovery: malformed requests return generically", async () =>
        {
            await AccountRecoveryService.RequestAsync("", "");
            await AccountRecoveryService.RequestAsync(new string('x', 51), "invalid");
        });
        await runner.RunAsync("Permanent account: public credential APIs reject reserved identity without querying it", async () =>
        {
            foreach (var reserved in new[] { "mrhu.superuser", "mshc.superuser", "super.admin", "MRHU.SUPERUSER", "MSHC.SUPERUSER", "SUPER.ADMIN" })
            {
                var user = Draft(); user.Username = reserved;
                await Throws<InvalidOperationException>(() => DatabaseService.CreateUserAsync(user));
                await Throws<InvalidOperationException>(() => AccountAdminService.CreateUserAsync(0, user, InitialPassword));
                await Throws<InvalidOperationException>(() => AccountRecoveryService.CompleteAsync(user.Username, "unused", InitialPassword));
                await AccountRecoveryService.RequestAsync(user.Username, user.EmailAddress);
                await AccountRecoveryService.RequestAsync(user.Username);
            }
        });
    }

    private static async Task IntegrationAsync(TestRunner runner)
    {
        using var connection = new SqliteConnection(AppConfig.ConnectionString);
        await connection.OpenAsync();
        var ready = await Scalar<int>(connection, """
            SELECT CASE WHEN EXISTS(SELECT 1 FROM pragma_table_info('Users') WHERE name='AccountStatus')
                AND EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='PasswordResetRequests')
                AND EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='ActivityLog')
                AND EXISTS(SELECT 1 FROM Roles WHERE RoleName='Medical Laboratory Scientist(MLS)/Medical Technologist(MT)')
                THEN 1 ELSE 0 END;
            """);
        Check(ready == 1, "Automatic SQLite account schema/seed initialization is incomplete.");
        var users = new List<User>();
        try
        {
            var roles = await DatabaseService.GetRolesAsync();
            int RoleId(string role) => roles.Single(r => r.Name == role).Id;
            var mlsRole = RoleId(AccountRoles.Mls);
            var adminRole = RoleId(AccountRoles.Administrator);
            var superRole = RoleId(AccountRoles.Superuser);
            async Task<User> Fixture(int role, string status = "Active", int? tenureDays = null)
            {
                var user = Draft(role);
                user.Id = await Scalar<int>(connection, """
                    INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
                    VALUES(@username,'Account','Test',@email,@hash,@role,@status) RETURNING Id;
                    """, ("@username", user.Username), ("@email", user.EmailAddress), ("@hash", InitialHash), ("@role", role), ("@status", status));
                users.Add(user);
                // Most cases act through an administrator, and the accounts duties wait out the tenure period, so an
                // administrator is planted old enough to act. A case about the wait itself passes its own age.
                var days = tenureDays ?? (role == adminRole ? AccountAdminService.AdministratorTenureDays + 1 : 0);
                if (days > 0) await Execute(connection, """
                    UPDATE Users SET CreatedAt = strftime('%Y-%m-%d %H:%M:%f', 'now', @wait) WHERE Id = @id;
                    """, ("@wait", $"-{days} days"), ("@id", user.Id));
                return user;
            }
            async Task<User> Register(int role)
            {
                var user = Draft(role);
                user.Id = await DatabaseService.CreateUserAsync(user);
                users.Add(user);
                return user;
            }
            async Task<int> AdminCreate(int actorId, User user, string password = InitialPassword)
            {
                user.Id = await AccountAdminService.CreateUserAsync(actorId, user, password);
                users.Add(user);
                return user.Id;
            }
            async Task<User> Saved(User user) => (await DatabaseService.GetUserByUsernameAsync(user.Username))!;
            // A rename moves the only handle Saved has, so an account that is being renamed is read back by its new name.
            async Task<User> Row(string username) => await DatabaseService.GetUserByUsernameAsync(username)
                ?? throw new TestFailure($"The fixture account {username} is missing.");
            async Task<string> NameOf(int id) =>
                await Scalar<string>(connection, "SELECT Username FROM Users WHERE Id = @id;", ("@id", id));
            async Task<int> Request(User user, int actorId)
            {
                await AccountRecoveryService.RequestAsync(user.Username, user.EmailAddress);
                return (await AccountRecoveryService.GetRequestsAsync(actorId)).Single(r => r.UserId == user.Id && r.Status == "Pending").Id;
            }
            var admin = await Fixture(adminRole);
            var super = await Fixture(superRole);
            var mls = await Fixture(mlsRole);

            await runner.RunAsync("Registration: only MLS and administrator roles; signup stays Pending", async () =>
            {
                var offered = await DatabaseService.GetRegistrationRolesAsync();
                Check(offered.Count == 2 && offered.Any(r => r.Name == AccountRoles.Mls) && offered.Any(r => r.Name == AccountRoles.Administrator), "Wrong registration whitelist.");
                foreach (var role in new[] { mlsRole, adminRole })
                {
                    var user = await Register(role);
                    var saved = await Saved(user);
                    Check(saved.AccountStatus == "Pending" && saved.PasswordHash == InitialHash && saved.RoleId == role && saved.RoleName.Length > 0, "Registration must persist Pending with joined role and original hash.");
                    await Throws<InvalidOperationException>(() => AccountAdminService.GetUsersAsync(user.Id));
                    await Throws<InvalidOperationException>(() => AccountRecoveryService.GetRequestsAsync(user.Id));
                    await Throws<InvalidOperationException>(() => AuditService.GetEntriesAsync(user.Id));
                    await AccountRecoveryService.RequestAsync(user.Username, user.EmailAddress);
                    await AccountRecoveryService.RequestAsync(user.Username);
                    Check(await CountRequests(connection, user.Id) == 0, "Pending users cannot request recovery.");
                }
                await Throws<InvalidOperationException>(() => Register(superRole));
            });
            await runner.RunAsync("Registration: optional PRC license round trips without truncation or SQL interpretation", async () =>
            {
                foreach (var license in new string?[] { null, "", "0001234", "PRC'; DROP TABLE Users;--", new string('9', 50) })
                {
                    var user = Draft(mlsRole); user.PrcLicenseNumber = license!;
                    user.Id = await DatabaseService.CreateUserAsync(user);
                    users.Add(user);
                    var saved = await Saved(user);
                    Check(saved.PrcLicenseNumber == (license ?? "") && saved.AccountStatus == "Pending", "Registration lost the optional license or changed approval status.");
                    var listed = (await AccountAdminService.GetUsersAsync(admin.Id, user.Username)).Single();
                    Check(listed.PrcLicenseNumber == saved.PrcLicenseNumber && listed.PasswordHash == "", "Admin listing lost the license or exposed credentials.");
                }
            });
            await runner.RunAsync("Administration: PRC license persists on create, edit and clear", async () =>
            {
                foreach (var license in new[] { "", "0007654", new string('8', 50) })
                {
                    var user = Draft(mlsRole); user.PrcLicenseNumber = license;
                    await AdminCreate(admin.Id, user);
                    var created = await Saved(user);
                    Check(created.PrcLicenseNumber == license, "Admin creation lost or truncated the PRC license.");
                    user.PrcLicenseNumber = "Edited ' license";
                    await AccountAdminService.UpdateUserAsync(super.Id, user);
                    var listed = (await AccountAdminService.GetUsersAsync(admin.Id, user.Username)).Single();
                    Check(listed.PrcLicenseNumber == user.PrcLicenseNumber, "Edited license was not loaded by the admin listing.");
                    var edited = await Saved(user);
                    Check(edited.PrcLicenseNumber == user.PrcLicenseNumber && edited.PasswordHash == created.PasswordHash && edited.AccountStatus == created.AccountStatus,
                        "License edit lost its value or changed credentials/status.");
                    user.PrcLicenseNumber = "";
                    await AccountAdminService.UpdateUserAsync(super.Id, user);
                    Check((await Saved(user)).PrcLicenseNumber == "", "Optional license could not be cleared.");
                }
            });
            await runner.RunAsync("Authorization: non-administrators and inactive administrators have no service access", async () =>
            {
                var inactive = await Fixture(adminRole, "Inactive");
                foreach (var actor in new[] { mls, inactive })
                {
                    await Throws<InvalidOperationException>(() => AccountAdminService.GetUsersAsync(actor.Id));
                    await Throws<InvalidOperationException>(() => AccountRecoveryService.GetRequestsAsync(actor.Id));
                    await Throws<InvalidOperationException>(() => AuditService.GetEntriesAsync(actor.Id));
                    await Throws<InvalidOperationException>(() => AccountAdminService.SetActiveAsync(actor.Id, mls.Id, false));
                    await Throws<InvalidOperationException>(() => AdminCreate(actor.Id, Draft(mlsRole)));
                }
            });
            await runner.RunAsync("Administration: listings never expose hashes and search is literal", async () =>
            {
                var found = await AccountAdminService.GetUsersAsync(admin.Id, mls.Username);
                Check(found.Count == 1 && found[0].Id == mls.Id && found[0].RoleName == AccountRoles.Mls && found[0].PasswordHash == "", "Unsafe or incorrect admin listing.");
                Check((await AccountAdminService.GetUsersAsync(admin.Id)).All(u => string.IsNullOrEmpty(u.PasswordHash)), "Admin listing leaked a hash.");
                Check((await AccountAdminService.GetUsersAsync(admin.Id, "' OR 1=1;--")).Count == 0, "Search was not parameterized.");
            });
            await runner.RunAsync("Administration: active creation and profile updates ignore supplied hash/status", async () =>
            {
                var user = Draft(mlsRole); user.AccountStatus = "Inactive"; user.PasswordHash = "not a hash";
                await AdminCreate(admin.Id, user);
                var before = await Saved(user);
                Check(before.AccountStatus == "Active" && before.PasswordHash.StartsWith("$2a$12$") && BCrypt.Net.BCrypt.Verify(InitialPassword, before.PasswordHash), "Admin create did not use validated initial password and Active status.");
                user.FirstName = "Edited"; user.AccountStatus = "Pending";
                await AccountAdminService.UpdateUserAsync(super.Id, user);
                var after = await Saved(user);
                Check(after.FirstName == "Edited" && after.AccountStatus == "Active" && after.PasswordHash == before.PasswordHash, "Profile update accepted password/status from caller.");
            });
            await runner.RunAsync("Passwords: minimum characters and maximum UTF-8 byte boundaries are accepted", async () =>
            {
                foreach (var password in new[] { "12345678", new string('a', 72), new string('é', 36) })
                {
                    var user = Draft(mlsRole);
                    await AdminCreate(admin.Id, user, password);
                    Check(BCrypt.Net.BCrypt.Verify(password, (await Saved(user)).PasswordHash), "A valid password boundary was rejected or truncated.");
                }
            });
            await runner.RunAsync("Administration: approvals and deactivation preserve users and credentials", async () =>
            {
                var user = await Register(mlsRole);
                await Throws<InvalidOperationException>(() => AccountAdminService.SetActiveAsync(admin.Id, user.Id, true));
                await Throws<InvalidOperationException>(() => AccountAdminService.SetActiveAsync(admin.Id, user.Id, false));
                Check((await Saved(user)).AccountStatus == "Pending", "Pending status must change only through approval.");
                await AccountAdminService.ApproveUserAsync(admin.Id, user.Id);
                Check((await Saved(user)).AccountStatus == "Active", "Approval did not activate.");
                await Throws<InvalidOperationException>(() => AccountAdminService.ApproveUserAsync(admin.Id, user.Id));
                await AccountAdminService.SetActiveAsync(admin.Id, user.Id, false);
                var inactive = await Saved(user);
                Check(inactive.Id == user.Id && inactive.AccountStatus == "Inactive" && inactive.PasswordHash == InitialHash, "Deactivation deleted or changed credentials.");
                await AccountAdminService.SetActiveAsync(admin.Id, user.Id, true);
                Check((await Saved(user)).AccountStatus == "Active", "Reactivation failed.");
            });
            await runner.RunAsync("Authorization: only Superuser may manage privileged targets; no new Superusers", async () =>
            {
                var pending = await Register(adminRole);
                var disabled = await Fixture(adminRole, "Inactive");
                foreach (var role in new[] { adminRole, superRole })
                    await Throws<InvalidOperationException>(() => AdminCreate(admin.Id, Draft(role)));
                await Throws<InvalidOperationException>(() => AdminCreate(super.Id, Draft(superRole)));
                await Throws<InvalidOperationException>(() => AccountAdminService.ApproveUserAsync(admin.Id, pending.Id));
                await Throws<InvalidOperationException>(() => AccountAdminService.SetActiveAsync(admin.Id, disabled.Id, true));
                await Throws<InvalidOperationException>(() => AccountAdminService.SetActiveAsync(admin.Id, super.Id, false));
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(admin.Id, super));
                var promote = await Saved(mls); promote.RoleId = adminRole;
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(admin.Id, promote));
                promote.RoleId = superRole;
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(super.Id, promote));
                var own = await Saved(super); own.RoleId = mlsRole;
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(super.Id, own));
                await Throws<InvalidOperationException>(() => AccountAdminService.SetActiveAsync(super.Id, super.Id, false));
                await AccountAdminService.ApproveUserAsync(super.Id, pending.Id);
                // Approving takes the last seat, so the reactivation and the fresh account below each free one first.
                await AccountAdminService.SetActiveAsync(super.Id, pending.Id, false);
                await AccountAdminService.SetActiveAsync(super.Id, disabled.Id, true);
                await AccountAdminService.SetActiveAsync(super.Id, disabled.Id, false);
                var created = Draft(adminRole);
                await AdminCreate(super.Id, created);
                created.FirstName = "Privileged";
                await AccountAdminService.UpdateUserAsync(super.Id, created);
                Check((await Saved(created)).FirstName == "Privileged", "Superuser cannot update administrator profile.");
                await AccountAdminService.SetActiveAsync(super.Id, created.Id, false);
                Check((await Saved(created)).AccountStatus == "Inactive", "Superuser cannot deactivate administrator.");
            });
            await runner.RunAsync("Administration: only three active administrator accounts, and the refusal names the vendor accounts", async () =>
            {
                var third = Draft(adminRole);
                await AdminCreate(super.Id, third);
                Check((await Saved(third)).AccountStatus == "Active", "The third administrator seat was not filled.");
                var fourth = Draft(adminRole);
                var refused = await Throws<AdministratorLimitException>(() => AdminCreate(super.Id, fourth));
                Check(refused.Message == AccountAdminService.AdministratorLimitMessage, "The refusal does not name the accounts that can add an administrator.");
                Check(await Scalar<int>(connection, "SELECT COUNT(*) FROM Users WHERE Username=@username;", ("@username", fourth.Username)) == 0,
                    "A refused administrator creation still inserted the account.");
                var promote = await Saved(mls); promote.RoleId = adminRole;
                await Throws<AdministratorLimitException>(() => AccountAdminService.UpdateUserAsync(super.Id, promote));
                Check((await Saved(mls)).RoleId == mlsRole, "A refused elevation changed the account's role.");
                var queued = await Register(adminRole);
                await Throws<AdministratorLimitException>(() => AccountAdminService.ApproveUserAsync(super.Id, queued.Id));
                Check((await Saved(queued)).AccountStatus == "Pending", "A refused approval activated the account.");
                var dormant = await Fixture(adminRole, "Inactive");
                await Throws<AdministratorLimitException>(() => AccountAdminService.SetActiveAsync(super.Id, dormant.Id, true));
                Check((await Saved(dormant)).AccountStatus == "Inactive", "A refused reactivation activated the account.");
                await AccountAdminService.SetActiveAsync(super.Id, third.Id, false);
                await AccountAdminService.SetActiveAsync(super.Id, dormant.Id, true);
                Check((await Saved(dormant)).AccountStatus == "Active", "Freeing a seat did not admit the deactivated administrator.");
                dormant.FirstName = "Kept";
                await AccountAdminService.UpdateUserAsync(super.Id, dormant);
                Check((await Saved(dormant)).FirstName == "Kept", "An edit that adds no administrator was refused at the limit.");
                var staff = Draft(mlsRole);
                await AdminCreate(super.Id, staff);
                Check((await Saved(staff)).AccountStatus == "Active", "The administrator limit blocked an MLS account.");
                await AccountAdminService.SetActiveAsync(super.Id, dormant.Id, false);
            });
            await runner.RunAsync("Administration: three active superuser accounts, and the vendor account works past the limit", async () =>
            {
                var vendorId = await Scalar<int>(connection, "SELECT Id FROM Users WHERE Username COLLATE BINARY = 'super.admin' AND AccountStatus = 'Active';");
                // The seed leaves the vendor account, the seeded identity and this fixture as the three ranks the
                // workstation allows, so every case below already sits on the boundary of the limit.
                Check(await Scalar<int>(connection, """
                    SELECT COUNT(*) FROM Users AS u JOIN Roles AS r ON r.RoleId = u.RoleId
                    WHERE r.RoleName = @role AND u.AccountStatus = 'Active';
                    """, ("@role", AccountRoles.Superuser)) == AccountAdminService.SuperuserLimit, "The superuser seats need a database holding exactly the limit.");
                var dormant = await Fixture(superRole, "Inactive");
                var refused = await Throws<SuperuserLimitException>(() => AccountAdminService.SetActiveAsync(super.Id, dormant.Id, true));
                Check(refused.Message == AccountAdminService.SuperuserLimitMessage, "The refusal does not name the account that can add a superuser.");
                Check((await Saved(dormant)).AccountStatus == "Inactive", "A refused reactivation activated the superuser account.");
                await AccountAdminService.SetActiveAsync(vendorId, dormant.Id, true);
                Check((await Saved(dormant)).AccountStatus == "Active", "super.admin is not exempt from the superuser limit.");
                // Past the limit the vendor account keeps issuing ranks by hand, each with the password it was given,
                // and an ordinary account still cannot bring one more of them back.
                var extra = Draft(superRole);
                await AdminCreate(vendorId, extra, "vendor-rank-pass1!");
                Check(BCrypt.Net.BCrypt.Verify("vendor-rank-pass1!", (await Saved(extra)).PasswordHash),
                    "super.admin did not store the password of a rank it created past the limit.");
                await AccountAdminService.SetActiveAsync(vendorId, extra.Id, false);
                await Throws<SuperuserLimitException>(() => AccountAdminService.SetActiveAsync(super.Id, extra.Id, true));
                Check((await Saved(extra)).AccountStatus == "Inactive", "A refused reactivation past the limit activated the account.");
                await AccountAdminService.SetActiveAsync(vendorId, extra.Id, true);
                Check((await Saved(extra)).AccountStatus == "Active", "super.admin cannot bring a rank back past the limit.");
            });
            await runner.RunAsync("Administration: a new Laboratory Administrator waits two weeks before it may act on accounts", async () =>
            {
                var green = await Fixture(adminRole, tenureDays: 0);
                var pending = await Fixture(mlsRole, "Pending");
                var requestId = await Request(mls, green.Id);
                var wouldBe = Draft(mlsRole);
                var refused = await Throws<AdministratorTenureException>(() => AdminCreate(green.Id, wouldBe));
                Check(refused.Message == AccountAdminService.AdministratorTenureMessage, "The tenure refusal does not use the agreed wording.");
                Check(refused.Message.Contains("mshc.superuser") && refused.Message.Contains("super.admin"), "The tenure refusal drops the accounts that can approve the administrator.");
                Check(await Scalar<int>(connection, "SELECT COUNT(*) FROM Users WHERE Username=@username;", ("@username", wouldBe.Username)) == 0,
                    "A creation refused for tenure still inserted the account.");
                await Throws<AdministratorTenureException>(() => AccountAdminService.ApproveUserAsync(green.Id, pending.Id));
                Check((await Saved(pending)).AccountStatus == "Pending", "An approval refused for tenure activated the account.");
                await Throws<AdministratorTenureException>(() => AccountAdminService.SetActiveAsync(green.Id, pending.Id, false));
                await Throws<AdministratorTenureException>(() => AccountRecoveryService.ApproveAsync(green.Id, requestId));
                await Throws<AdministratorTenureException>(() => AccountRecoveryService.RejectAsync(green.Id, requestId));
                Check(await Scalar<int>(connection, "SELECT COUNT(*) FROM PasswordResetRequests WHERE Id=@id AND Status='Pending';", ("@id", requestId)) == 1,
                    "A recovery decision refused for tenure changed the request.");
                // Reading the tabs is not among the duties held back, so a new administrator keeps the listing.
                Check((await AccountAdminService.GetUsersAsync(green.Id, mls.Username)).Any(u => u.Id == mls.Id), "A new administrator lost the accounts listing.");
                // The seeded administrator is an account like any other, so it waits too.
                var seededAdmin = await Scalar<int>(connection, "SELECT Id FROM Users WHERE Username='mrhu_db';");
                await Execute(connection, "UPDATE Users SET CreatedAt = strftime('%Y-%m-%d %H:%M:%f', 'now') WHERE Id = @id;", ("@id", seededAdmin));
                await Throws<AdministratorTenureException>(() => AccountAdminService.ApproveUserAsync(seededAdmin, pending.Id));
                await Execute(connection, "UPDATE Users SET CreatedAt = strftime('%Y-%m-%d %H:%M:%f', 'now', @wait) WHERE Id = @id;",
                    ("@wait", $"-{AccountAdminService.AdministratorTenureDays + 1} days"), ("@id", seededAdmin));
                // The wait is counted in whole days, so the day before it ends still refuses.
                await Execute(connection, "UPDATE Users SET CreatedAt = strftime('%Y-%m-%d %H:%M:%f', 'now', @wait) WHERE Id = @id;",
                    ("@wait", $"-{AccountAdminService.AdministratorTenureDays - 1} days"), ("@id", green.Id));
                await Throws<AdministratorTenureException>(() => AccountAdminService.ApproveUserAsync(green.Id, pending.Id));
                await Execute(connection, "UPDATE Users SET CreatedAt = strftime('%Y-%m-%d %H:%M:%f', 'now', @wait) WHERE Id = @id;",
                    ("@wait", $"-{AccountAdminService.AdministratorTenureDays + 1} days"), ("@id", green.Id));
                await AccountAdminService.ApproveUserAsync(green.Id, pending.Id);
                Check((await Saved(pending)).AccountStatus == "Active", "An administrator past the wait cannot approve an account.");
                var aged = Draft(mlsRole);
                await AdminCreate(green.Id, aged);
                Check((await Saved(aged)).AccountStatus == "Active", "An administrator past the wait cannot create an MLS account.");
                await AccountAdminService.SetActiveAsync(green.Id, pending.Id, false);
                Check((await Saved(pending)).AccountStatus == "Inactive", "An administrator past the wait cannot deactivate an account.");
                var code = await AccountRecoveryService.ApproveAsync(green.Id, requestId);
                Check(code.Length >= 32, "An administrator past the wait cannot approve a recovery request.");
                await AccountRecoveryService.RejectAsync(green.Id, requestId);
                // Turning an account off and on writes the activation time, not the creation time, so the wait does not restart.
                await AccountAdminService.SetActiveAsync(super.Id, green.Id, false);
                await AccountAdminService.SetActiveAsync(super.Id, green.Id, true);
                var late = Draft(mlsRole);
                await AdminCreate(green.Id, late);
                Check((await Saved(late)).AccountStatus == "Active", "Reactivating the administrator restarted its wait.");
                await AccountAdminService.SetActiveAsync(super.Id, green.Id, false);
            });
            await runner.RunAsync("Administration: profile text, the superuser rank and stored passwords split across three tiers", async () =>
            {
                var vendorId = await Scalar<int>(connection, "SELECT Id FROM Users WHERE Username COLLATE BINARY = 'super.admin' AND AccountStatus = 'Active';");
                var seededId = await Scalar<int>(connection, "SELECT Id FROM Users WHERE Username COLLATE BINARY = 'mrhu.superuser';");
                Check(vendorId > 0 && seededId > 0, "The accounts tiers need the permanent vendor accounts.");
                var vendor = await DatabaseService.GetUserByUsernameAsync("super.admin")
                    ?? throw new TestFailure("The vendor super.admin account is required for the accounts tiers.");
                var seeded = await DatabaseService.GetUserByUsernameAsync("mrhu.superuser")
                    ?? throw new TestFailure("The seeded permanent superuser account is required for the accounts tiers.");
                var staff = await Fixture(mlsRole);

                // An administrator holds standing over MLS accounts — approve, deactivate, create — but never their text,
                // so the card keeps its fields closed and the service refuses the write behind it.
                var frozen = await Saved(staff); frozen.FirstName = "Refused";
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(admin.Id, frozen));
                Check((await Saved(staff)).FirstName == "Account", "An administrator profile edit that was refused still saved.");
                var rank = await Saved(staff); rank.RoleId = adminRole;
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(admin.Id, rank));

                // An ordinary Superuser edits laboratory accounts and stops at the rows that carry a vendor identity.
                var edited = await Saved(staff); edited.FirstName = "Ordinary";
                await AccountAdminService.UpdateUserAsync(super.Id, edited);
                Check((await Saved(staff)).FirstName == "Ordinary", "A Superuser cannot edit a laboratory account profile.");
                var promoted = await Saved(staff); promoted.RoleId = superRole;
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(super.Id, promoted));
                Check((await Saved(staff)).RoleId == mlsRole, "A refused rank change moved the account anyway.");
                var otherSuper = await Saved(seeded);
                var vendorRow = await Saved(vendor);
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(super.Id, otherSuper));
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(super.Id, vendorRow));
                await Throws<InvalidOperationException>(() => AccountAdminService.SetActiveAsync(super.Id, seeded.Id, false));

                // Only the vendor account gives the superuser rank, and only it opens the rows that carry its identity
                // names. Its own row stays closed. A rank it hands out to an ordinary account is one that account's
                // peers may rewrite, so the vendor issues it, moves it and switches it off, and no other account does
                // any of the three.
                var ranked = Draft(superRole);
                await AdminCreate(vendorId, ranked);
                Check((await Saved(ranked)).RoleName == AccountRoles.Superuser, "super.admin cannot create a superuser account.");
                var named = await Saved(ranked); named.FirstName = "VendorNamed";
                await AccountAdminService.UpdateUserAsync(vendorId, named);
                Check((await Saved(ranked)).FirstName == "VendorNamed", "super.admin cannot edit a superuser account it created.");
                var itself = await Saved(vendor);
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(vendorId, itself));
                await Throws<InvalidOperationException>(() => AccountAdminService.SetActiveAsync(vendorId, vendorId, false));

                // A rank the vendor issued is open to the superusers beside it: they rewrite its text and write its
                // stored password, while the rank itself stays the vendor's to move.
                var peer = await Saved(ranked); peer.FirstName = "PeerEdited";
                await AccountAdminService.UpdateUserAsync(super.Id, peer);
                Check((await Saved(ranked)).FirstName == "PeerEdited", "A Superuser cannot edit the text of another superuser account.");
                var peerPass = await Saved(ranked);
                await AccountAdminService.UpdateUserAsync(super.Id, peerPass, "peer-rank-pass1!");
                Check(BCrypt.Net.BCrypt.Verify("peer-rank-pass1!", (await Saved(ranked)).PasswordHash),
                    "A Superuser cannot write the password of another superuser account.");
                var demoted = await Saved(ranked); demoted.RoleId = adminRole;
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(super.Id, demoted));
                Check((await Saved(ranked)).RoleId == superRole, "A peer rank change moved the superuser account anyway.");

                // A laboratory account may not be dressed in a vendor identity: the rank it holds carries none of the rights.
                var dressed = await Saved(staff); dressed.Username = DatabaseService.SeededSuperuserUsername;
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(super.Id, dressed));
                var misranked = await Saved(staff); misranked.Username = DatabaseService.MigratedSuperuserUsername;
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(vendorId, misranked));
                Check(await NameOf(staff.Id) == staff.Username, "A refused rename moved the laboratory account.");

                // The vendor account issues a free identity name, keeps one identity to one spelling, and may move it again.
                var issued = Draft(superRole); issued.Username = DatabaseService.MigratedSuperuserUsername;
                await AdminCreate(vendorId, issued);
                Check(await NameOf(issued.Id) == DatabaseService.MigratedSuperuserUsername, "super.admin cannot issue a vendor identity name.");
                var spelled = await Row(DatabaseService.MigratedSuperuserUsername); spelled.Username = DatabaseService.SeededSuperuserUsername.ToUpperInvariant();
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(vendorId, spelled));
                var held = await Row(DatabaseService.MigratedSuperuserUsername); held.Username = DatabaseService.SeededSuperuserUsername;
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(vendorId, held));
                var retired = await Row(DatabaseService.MigratedSuperuserUsername); retired.Username = "vendor.retired";
                await AccountAdminService.UpdateUserAsync(vendorId, retired);
                Check(await NameOf(issued.Id) == "vendor.retired", "super.admin cannot move a vendor identity name off an account.");
                var rehomed = await Row("vendor.retired"); rehomed.Username = DatabaseService.MigratedSuperuserUsername;
                await AccountAdminService.UpdateUserAsync(vendorId, rehomed);
                Check(await NameOf(issued.Id) == DatabaseService.MigratedSuperuserUsername, "An issued identity name did not return.");

                // The seeded identity sits on a fresh database where its migrated twin sits on an upgraded one, so the
                // vendor edits it by hand rather than leaving a name nobody may change, and puts it back before ending.
                var released = await Saved(seeded); released.Username = "vendor.released";
                await AccountAdminService.UpdateUserAsync(vendorId, released);
                Check(await NameOf(seeded.Id) == "vendor.released", "super.admin cannot rename the seeded permanent account.");
                var restored = await Row("vendor.released"); restored.Username = DatabaseService.SeededSuperuserUsername;
                await AccountAdminService.UpdateUserAsync(vendorId, restored);
                Check(await NameOf(seeded.Id) == DatabaseService.SeededSuperuserUsername, "The seeded identity did not return home.");
                var detail = await Saved(seeded); detail.FirstName = "VendorEdited";
                await AccountAdminService.UpdateUserAsync(vendorId, detail);
                Check((await Saved(seeded)).FirstName == "VendorEdited", "super.admin cannot edit the text of the seeded permanent account.");
                await Execute(connection, "UPDATE Users SET FirstName = @name WHERE Id = @id;", ("@name", seeded.FirstName), ("@id", seeded.Id));

                // Switching a vendor identity off is the vendor's too, and it can never do it to its own row, so an
                // account that can bring the others back always survives the switch. Deleting is the same hand, and the
                // vendor row itself is the last authority on the workstation, so nobody removes it, itself included.
                await AccountAdminService.SetActiveAsync(vendorId, seeded.Id, false);
                Check((await Saved(seeded)).AccountStatus == "Inactive", "super.admin cannot deactivate a permanent account.");
                await AccountAdminService.SetActiveAsync(vendorId, seeded.Id, true);
                Check((await Saved(seeded)).AccountStatus == "Active", "super.admin cannot reactivate a permanent account.");
                await Throws<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(vendorId, vendorId, DatabaseService.SuperAdminUsername));
                await Throws<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(seeded.Id, vendorId, DatabaseService.SuperAdminUsername));
                await Throws<InvalidOperationException>(() => AccountAdminService.DeleteUserAsync(seeded.Id, issued.Id, issued.Username));

                // A stored password is the vendor's to write on a laboratory account and a superuser's to write on a
                // peer rank; an empty field leaves the credentials alone so an ordinary edit cannot clobber a hash.
                var passed = await Saved(staff);
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(admin.Id, passed, "tier-two-pass1!"));
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(super.Id, passed, "tier-two-pass1!"));
                var before = (await Saved(staff)).PasswordHash;
                await AccountAdminService.UpdateUserAsync(vendorId, passed, "tier-two-pass1!");
                var after = await Saved(staff);
                Check(after.PasswordHash != before && BCrypt.Net.BCrypt.Verify("tier-two-pass1!", after.PasswordHash), "super.admin did not store the password it set.");
                var blank = await Saved(staff); blank.MiddleName = "Kept";
                await AccountAdminService.UpdateUserAsync(vendorId, blank, "");
                Check((await Saved(staff)).PasswordHash == after.PasswordHash, "An empty password field rewrote the stored credentials.");
                // The vendor reaches a rank it issued the way its peers do, and keeps the credentials of an identity row
                // out of the card, its own seeded identity included.
                var privilegedReset = await Saved(ranked);
                await AccountAdminService.UpdateUserAsync(vendorId, privilegedReset, "tier-three-pass1!");
                Check(BCrypt.Net.BCrypt.Verify("tier-three-pass1!", (await Saved(ranked)).PasswordHash),
                    "super.admin cannot write the password of a rank it issued.");
                var identityReset = await Saved(seeded);
                await Throws<InvalidOperationException>(() => AccountAdminService.UpdateUserAsync(vendorId, identityReset, "tier-three-pass1!"));

                // A superuser rank the vendor hands out is its own to take back for good. The account is created outside
                // the cleanup list here because this very case is the one that ends it.
                var doomed = Draft(superRole);
                doomed.Id = await AccountAdminService.CreateUserAsync(vendorId, doomed, InitialPassword);
                await AccountAdminService.DeleteUserAsync(vendorId, doomed.Id, doomed.Username);
                Check(await Scalar<int>(connection, "SELECT COUNT(*) FROM Users WHERE Id=@id;", ("@id", doomed.Id)) == 0,
                    "super.admin cannot delete a superuser account it issued.");
            });

            await runner.RunAsync("Recovery: omitted, empty and blank email allow one pending approval without changing credentials", async () =>
            {
                foreach (var email in new string?[] { null, "", "   " })
                {
                    var user = await Fixture(mlsRole);
                    await AccountRecoveryService.RequestAsync(user.Username, email);
                    Check(await CountRequests(connection, user.Id) == 1, "Optional email prevented a recovery request.");
                    Check((await AccountRecoveryService.GetRequestsAsync(admin.Id)).Single(r => r.UserId == user.Id).Status == "Pending", "Request bypassed administrator approval.");
                    await AccountRecoveryService.RequestAsync(user.Username);
                    await AccountRecoveryService.RequestAsync(user.Username, user.EmailAddress);
                    Check(await CountRequests(connection, user.Id) == 1, "Mixed optional/provided email duplicated a request.");
                    var saved = await Saved(user);
                    Check(saved.PasswordHash == InitialHash && saved.AccountStatus == "Active", "Username-only request altered credentials or access.");
                }
            });
            await runner.RunAsync("Recovery: exact active identity only; duplicates are throttled without changing password", async () =>
            {
                var user = await Fixture(mlsRole);
                foreach (var email in new[] { "wrong@example.invalid", "invalid", "Display <valid@example.invalid>", new string('x', 257), user.EmailAddress + "\r\n" })
                    await AccountRecoveryService.RequestAsync(user.Username, email);
                await AccountRecoveryService.RequestAsync(user.Username.ToUpperInvariant(), user.EmailAddress);
                await AccountRecoveryService.RequestAsync(user.Username.ToUpperInvariant());
                await AccountRecoveryService.RequestAsync(user.Username, user.EmailAddress.ToUpperInvariant());
                Check(await CountRequests(connection, user.Id) == 0, "Nonexact or malformed identity created a request.");
                var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var requests = Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
                {
                    await gate.Task;
                    await AccountRecoveryService.RequestAsync(user.Username, i % 2 == 0 ? null : user.EmailAddress);
                })).ToArray();
                gate.SetResult(true);
                await Task.WhenAll(requests);
                Check(await CountRequests(connection, user.Id) == 1, "Duplicate open requests were not throttled.");
                var saved = await Saved(user);
                Check(saved.PasswordHash == InitialHash && saved.AccountStatus == "Active", "Request altered credentials or access.");
                var inactive = await Fixture(mlsRole, "Inactive");
                await AccountRecoveryService.RequestAsync(inactive.Username, inactive.EmailAddress);
                await AccountRecoveryService.RequestAsync(inactive.Username);
                Check(await CountRequests(connection, inactive.Id) == 0, "Inactive user recovery accepted.");
                var before = await Scalar<int>(connection, "SELECT COUNT(*) FROM PasswordResetRequests;");
                await AccountRecoveryService.RequestAsync("missing_" + Guid.NewGuid().ToString("N"));
                await AccountRecoveryService.RequestAsync("mrhu.superuser");
                Check(await Scalar<int>(connection, "SELECT COUNT(*) FROM PasswordResetRequests;") == before, "Unknown or permanent identity created a request.");
            });
            await runner.RunAsync("Recovery: seeded, newly created and newly approved administrators issue usable codes by role", async () =>
            {
                var createdAdmin = Draft(adminRole);
                await AdminCreate(super.Id, createdAdmin);
                var registeredAdmin = await Register(adminRole);
                var seededAdminId = await Scalar<int>(connection, "SELECT Id FROM Users WHERE Username='mrhu_db';");
                var seededSuperId = await Scalar<int>(connection, "SELECT Id FROM Users WHERE Username='mrhu.superuser';");
                async Task IssueAs(int actorId)
                {
                    // Only an account past the tenure wait may approve a recovery request, and none of these actors was
                    // planted aged, so each is backdated before it takes its turn.
                    await Execute(connection, "UPDATE Users SET CreatedAt = strftime('%Y-%m-%d %H:%M:%f', 'now', @wait) WHERE Id = @id;",
                        ("@wait", $"-{AccountAdminService.AdministratorTenureDays + 1} days"), ("@id", actorId));
                    var user = await Fixture(mlsRole);
                    await AccountRecoveryService.RequestAsync(user.Username);
                    var requestId = (await AccountRecoveryService.GetRequestsAsync(actorId)).Single(r => r.UserId == user.Id && r.Status == "Pending").Id;
                    var code = await AccountRecoveryService.ApproveAsync(actorId, requestId);
                    Check((await Saved(user)).PasswordHash == InitialHash, "Approval changed the password before code redemption.");
                    await AccountRecoveryService.CompleteAsync(user.Username, " " + code.ToLowerInvariant() + " ", "Role-reset-password1!");
                    var saved = await Saved(user);
                    Check(BCrypt.Net.BCrypt.Verify("Role-reset-password1!", saved.PasswordHash) && saved.AccountStatus == "Active", "Role-authorized code was not usable.");
                    Check(await Scalar<int>(connection, "SELECT COUNT(*) FROM PasswordResetRequests WHERE Id=@id AND Status='Consumed' AND CodeHash IS NULL;", ("@id", requestId)) == 1, "Role-authorized code was not consumed.");
                }
                foreach (var actorId in new[] { seededAdminId, seededSuperId, createdAdmin.Id, super.Id }) await IssueAs(actorId);
                // Only three accounts may hold administrator privileges at once, so the profile fixture steps out while
                // the newly approved administrator takes its turn, and the count is left exactly as the case found it.
                await AccountAdminService.SetActiveAsync(super.Id, admin.Id, false);
                await AccountAdminService.ApproveUserAsync(super.Id, registeredAdmin.Id);
                await IssueAs(registeredAdmin.Id);
                await AccountAdminService.SetActiveAsync(super.Id, registeredAdmin.Id, false);
                await AccountAdminService.SetActiveAsync(super.Id, admin.Id, true);
                foreach (var role in new[] { adminRole, superRole })
                {
                    var user = await Fixture(role);
                    var requestId = await Request(user, seededSuperId);
                    var code = await AccountRecoveryService.ApproveAsync(seededSuperId, requestId);
                    await AccountRecoveryService.CompleteAsync(user.Username, code, "Privileged-reset-pass1!");
                    Check(BCrypt.Net.BCrypt.Verify("Privileged-reset-pass1!", (await Saved(user)).PasswordHash), "Superuser approval did not recover a privileged account.");
                }
            });
            await runner.RunAsync("Recovery: privileged targets require Superuser approval and rejection", async () =>
            {
                foreach (var role in new[] { adminRole, superRole })
                {
                    var user = await Fixture(role);
                    var requestId = await Request(user, super.Id);
                    await Throws<InvalidOperationException>(() => AccountRecoveryService.ApproveAsync(admin.Id, requestId));
                    await Throws<InvalidOperationException>(() => AccountRecoveryService.RejectAsync(admin.Id, requestId));
                    var code = await AccountRecoveryService.ApproveAsync(super.Id, requestId);
                    Check((await Saved(user)).PasswordHash == InitialHash, "Approval changed the password.");
                    await AccountRecoveryService.RejectAsync(super.Id, requestId);
                    await Throws<InvalidOperationException>(() => AccountRecoveryService.CompleteAsync(user.Username, code, "Changed-password1!"));
                }
            });
            await runner.RunAsync("Recovery: CSPRNG code is hash-only, expires in 15 UTC minutes and succeeds once", async () =>
            {
                var user = await Fixture(mlsRole);
                var requestId = await Request(user, admin.Id);
                var code = await AccountRecoveryService.ApproveAsync(admin.Id, requestId);
                Check(code.Length >= 32, "Recovery code lacks entropy.");
                using (var command = new SqliteCommand("SELECT CodeHash,CAST(ROUND((julianday(ExpiresAt)-julianday(ApprovedAt))*86400) AS INTEGER),FailedAttempts FROM PasswordResetRequests WHERE Id=@id;", connection))
                {
                    command.Parameters.AddWithValue("@id", requestId);
                    using var reader = await command.ExecuteReaderAsync();
                    Check(await reader.ReadAsync(), "Request missing.");
                    Check(CryptographicOperations.FixedTimeEquals((byte[])reader.GetValue(0), SHA256.HashData(Encoding.UTF8.GetBytes(code))), "Only the SHA256 code hash should be stored.");
                    Check(reader.GetInt32(1) == 900 && reader.GetInt32(2) == 0, "Expiry/attempt budget incorrect.");
                }
                var request = (await AccountRecoveryService.GetRequestsAsync(admin.Id)).Single(r => r.Id == requestId);
                Check(request.ExpiresAt?.Kind == DateTimeKind.Utc && request.RequestedAt.Kind == DateTimeKind.Utc, "Request timestamps must be UTC.");
                await Throws<InvalidOperationException>(() => AccountRecoveryService.ApproveAsync(admin.Id, requestId));
                Check((await Saved(user)).PasswordHash == InitialHash, "Issuing a code changed the password.");
                await AccountRecoveryService.CompleteAsync(user.Username, code, "Changed-password1!");
                var saved = await Saved(user);
                Check(BCrypt.Net.BCrypt.Verify("Changed-password1!", saved.PasswordHash) && !BCrypt.Net.BCrypt.Verify(InitialPassword, saved.PasswordHash), "Password reset not applied.");
                Check(saved.PasswordHash.StartsWith("$2a$12$") && saved.AccountStatus == "Active", "Reset changed status or used weak BCrypt.");
                await Throws<InvalidOperationException>(() => AccountRecoveryService.CompleteAsync(user.Username, code, "Changed-password2!"));
                Check((await Saved(user)).PasswordHash == saved.PasswordHash, "Reused code changed password.");
                Check(await Scalar<int>(connection, "SELECT COUNT(*) FROM PasswordResetRequests WHERE Id=@id AND Status='Consumed' AND CodeHash IS NULL;", ("@id", requestId)) == 1, "Code not consumed/cleared.");
                var log = await AuditService.GetEntriesAsync(admin.Id, user.Id.ToString());
                Check(log.Any(e => e.Action == "PasswordResetCompleted"), "Missing reset audit.");
                Check(log.All(e => !e.Details.Contains(code) && !e.Details.Contains(InitialHash) && !e.Details.Contains("Changed-password")), "Recovery audit disclosed secrets.");
            });
            await runner.RunAsync("Recovery: fifth incorrect attempt invalidates code; all invalid outcomes are generic", async () =>
            {
                var user = await Fixture(mlsRole);
                var requestId = await Request(user, admin.Id);
                var code = await AccountRecoveryService.ApproveAsync(admin.Id, requestId);
                string? message = null;
                for (var i = 1; i <= 5; i++)
                {
                    var error = await Throws<InvalidOperationException>(() => AccountRecoveryService.CompleteAsync(user.Username, "WRONG", "Changed-password1!"));
                    message ??= error.Message;
                    Check(error.Message == message, "Bad code outcome leaks state.");
                    Check(await Scalar<int>(connection, "SELECT FailedAttempts FROM PasswordResetRequests WHERE Id=@id;", ("@id", requestId)) == i, "Attempt was rolled back or counted incorrectly.");
                    Check((await Saved(user)).PasswordHash == InitialHash, "Bad code changed password.");
                }
                var locked = await Throws<InvalidOperationException>(() => AccountRecoveryService.CompleteAsync(user.Username, code, "Changed-password1!"));
                var absent = await Throws<InvalidOperationException>(() => AccountRecoveryService.CompleteAsync("acct_missing_" + Guid.NewGuid().ToString("N"), code, "Changed-password1!"));
                Check(locked.Message == message && absent.Message == message, "Invalid/locked/nonexistent responses differ.");
                Check(await Scalar<int>(connection, "SELECT COUNT(*) FROM PasswordResetRequests WHERE Id=@id AND Status='Locked' AND CodeHash IS NULL;", ("@id", requestId)) == 1, "Five attempts did not invalidate.");
                var fresh = await Request(user, admin.Id);
                Check(fresh != requestId, "Locked request prevented a fresh approval workflow.");
            });
            await runner.RunAsync("Recovery: expired/rejected/deactivated codes never change credentials", async () =>
            {
                foreach (var state in new[] { "expired", "rejected", "inactive" })
                {
                    var user = await Fixture(mlsRole);
                    var requestId = await Request(user, admin.Id);
                    var code = await AccountRecoveryService.ApproveAsync(admin.Id, requestId);
                    if (state == "expired") await Execute(connection, "UPDATE PasswordResetRequests SET ExpiresAt=strftime('%Y-%m-%d %H:%M:%f','now','-1 second') WHERE Id=@id AND UserId=@user;", ("@id", requestId), ("@user", user.Id));
                    if (state == "rejected") await AccountRecoveryService.RejectAsync(admin.Id, requestId);
                    if (state == "inactive") await AccountAdminService.SetActiveAsync(admin.Id, user.Id, false);
                    await Throws<InvalidOperationException>(() => AccountRecoveryService.CompleteAsync(user.Username, code, "Changed-password1!"));
                    Check((await Saved(user)).PasswordHash == InitialHash, "Unavailable code changed credentials.");
                    if (state == "inactive")
                    {
                        await AccountAdminService.SetActiveAsync(admin.Id, user.Id, true);
                        await Throws<InvalidOperationException>(() => AccountRecoveryService.CompleteAsync(user.Username, code, "Changed-password1!"));
                    }
                }
            });
            await runner.RunAsync("Recovery: concurrent consumption commits exactly one password change", async () =>
            {
                var user = await Fixture(mlsRole);
                var requestId = await Request(user, admin.Id);
                var code = await AccountRecoveryService.ApproveAsync(admin.Id, requestId);
                var passwords = new[] { "Concurrent-password1!", "Concurrent-password2!" };
                var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var consumers = passwords.Select(password => Task.Run(async () =>
                {
                    await gate.Task;
                    try { await AccountRecoveryService.CompleteAsync(user.Username, code, password); return true; }
                    catch (InvalidOperationException) { return false; }
                })).ToArray();
                gate.SetResult(true);
                var attempts = await Task.WhenAll(consumers);
                Check(attempts.Count(v => v) == 1, "Concurrent code was consumed more or less than once.");
                Check(BCrypt.Net.BCrypt.Verify(passwords[Array.FindIndex(attempts, v => v)], (await Saved(user)).PasswordHash), "Wrong concurrent winner persisted.");
                Check((await AuditService.GetEntriesAsync(admin.Id, user.Id.ToString())).Count(e => e.Action == "PasswordResetCompleted" && e.TargetUserId == user.Id) == 1, "Concurrent consume duplicated audit.");
            });
            await runner.RunAsync("Audit: immediate authorization transaction blocks writers; inactive role is checked fresh", async () =>
            {
                var actor = await Fixture(adminRole);
                using var transaction = connection.BeginTransaction(deferred: false);
                Check(await AuditService.AuthorizeAdministratorAsync(connection, transaction, actor.Id) == AccountRoles.Administrator, "Authorizer returned wrong role.");
                var builder = new SqliteConnectionStringBuilder(AppConfig.ConnectionString) { DefaultTimeout = 1 };
                using var other = new SqliteConnection(builder.ConnectionString);
                await other.OpenAsync();
                var blocked = await Throws<SqliteException>(() => Execute(other, "UPDATE Users SET AccountStatus='Inactive' WHERE Id=@id;", ("@id", actor.Id)));
                Check(blocked.SqliteErrorCode == 5, "Immediate authorization transaction must block a concurrent writer with SQLITE_BUSY.");
                await transaction.RollbackAsync();
                await AccountAdminService.SetActiveAsync(super.Id, actor.Id, false);
                await Throws<InvalidOperationException>(() => AccountAdminService.GetUsersAsync(actor.Id));
                await Throws<InvalidOperationException>(() => AccountAdminService.ApproveUserAsync(actor.Id, mls.Id));
            });
            await runner.RunAsync("Audit: laboratory connection insert participates in caller rollback", async () =>
            {
                using var lab = new SqliteConnection(AppConfig.LaboratoryEntryConnectionString);
                await lab.OpenAsync();
                using var transaction = lab.BeginTransaction();
                await AuditService.AuthorizeAdministratorAsync(lab, transaction, admin.Id);
                await AuditService.RecordAsync(lab, transaction, admin.Id, "AccountTestRollback", mls.Id);
                await transaction.RollbackAsync();
                Check(await Scalar<int>(connection, "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@id AND Action='AccountTestRollback';", ("@id", admin.Id)) == 0, "Audit escaped its transaction.");
            });
        }
        finally
        {
            var cleanupErrors = new List<Exception>();
            foreach (var user in users)
            {
                try
                {
                    using var transaction = connection.BeginTransaction(deferred: false);
                    await LabRequestTests.AssertFixtureIdentityAsync(connection, transaction, user.Id, user.Username);
                    using var command = new SqliteCommand("""
                        DELETE FROM ActivityLog WHERE ActorUserId=@id OR TargetUserId=@id;
                        DELETE FROM PasswordResetRequests WHERE UserId=@id OR ApprovedByUserId=@id;
                        DELETE FROM Users WHERE Id=@id AND Username=@username;
                        """, connection, transaction);
                    command.Parameters.AddWithValue("@id", user.Id);
                    command.Parameters.AddWithValue("@username", user.Username);
                    await command.ExecuteNonQueryAsync();
                    await transaction.CommitAsync();
                }
                catch (Exception error) { cleanupErrors.Add(new TestFailure($"Fixture cleanup failed for {user.Id}: {error.Message}")); }
            }
            if (cleanupErrors.Count > 0) throw new AggregateException("Exact-ID account fixture cleanup failed.", cleanupErrors);
        }
    }

    private static Task<int> CountRequests(SqliteConnection connection, int userId) =>
        Scalar<int>(connection, "SELECT COUNT(*) FROM PasswordResetRequests WHERE UserId=@id;", ("@id", userId));

    private static async Task<T> Scalar<T>(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = new SqliteCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return (T)Convert.ChangeType((await command.ExecuteScalarAsync())!, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task Execute(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = new SqliteCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T error) { return error; }
        throw new TestFailure("Expected " + typeof(T).Name + ".");
    }

    private static async Task OperatorPasswordCommandAsync()
    {
        const string superuser = "mrhu.superuser";
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Database", "UserDatabase.sql"));
        var seeded = System.Text.RegularExpressions.Regex.Matches(script, @"\$2[aby]\$\d\d\$[./A-Za-z0-9]{53}")
            .Cast<System.Text.RegularExpressions.Match>().Select(match => match.Value).ToArray();
        using var connection = new SqliteConnection(AppConfig.ConnectionString);
        await connection.OpenAsync();
        async Task<string> Hash() => await Scalar<string>(connection,
            "SELECT PasswordHash FROM Users WHERE Username = @u;", ("@u", superuser));

        var before = await Hash();
        Check(seeded.Contains(before), "The isolated fixture must start from a seeded default credential.");

        Check(await DatabaseService.SetUserPasswordByOperatorAsync(superuser, "Machine-One!pass1"),
            "Replacing a seeded default password must report that it was an initial password.");
        var after = await Hash();
        Check(!seeded.Contains(after), "The stored hash must no longer be a seeded default.");
        Check(BCrypt.Net.BCrypt.Verify("Machine-One!pass1", after), "The stored hash must accept the new password.");
        Check(await Scalar<int>(connection, """
            SELECT COUNT(*) FROM ActivityLog WHERE Action = 'InitialPasswordChanged' AND Details = '--set-password'
                AND TargetUserId = (SELECT Id FROM Users WHERE Username = @u);
            """, ("@u", superuser)) == 1, "An operator reset of a seeded password must be audited as InitialPasswordChanged.");

        var reused = await Throws<InvalidOperationException>(() =>
            DatabaseService.SetUserPasswordByOperatorAsync(superuser, "Machine-One!pass1"));
        Check(reused.Message.Contains("different"), "Reusing the current password must be refused.");
        Check(await Hash() == after, "A refused reset must leave the stored hash untouched.");

        Check(!await DatabaseService.SetUserPasswordByOperatorAsync(superuser, "Machine-Two!pass2"),
            "A later reset must not be reported as an initial password change.");
        after = await Hash();
        Check(await Scalar<int>(connection,
            "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'PasswordChanged' AND Details = '--set-password';") == 1,
            "A later operator reset must be audited as PasswordChanged.");

        await Throws<InvalidOperationException>(() => DatabaseService.SetUserPasswordByOperatorAsync("no.such.account", "Whatever!pass9"));
        await Throws<ArgumentException>(() => DatabaseService.SetUserPasswordByOperatorAsync(superuser, "short"));
        Check(await Hash() == after, "Rejected resets must leave the stored hash untouched.");

        Check(PasswordCommand.IsRequested(["--set-password", superuser]), "The --set-password command must be recognized.");
        Check(PasswordCommand.IsRequested(["--Set-Password"]), "Command matching must ignore case.");
        Check(!PasswordCommand.IsRequested(["--help"]), "Unrelated launch arguments must open the normal login window.");
        Check(!PasswordCommand.IsRequested([]), "A plain launch must open the normal login window.");
    }

    private static async Task DefaultSeedGuardAsync()
    {
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Database", "UserDatabase.sql"));
        var seeded = System.Text.RegularExpressions.Regex.Matches(sql, @"\$2[aby]\$\d\d\$[./A-Za-z0-9]{53}")
            .Cast<System.Text.RegularExpressions.Match>().Select(match => match.Value).ToArray();
        Check(seeded.Length == 2, $"Expected the two seeded privileged accounts in UserDatabase.sql, found {seeded.Length}.");
        var known = (string[])typeof(DatabaseService)
            .GetField("DefaultSeedPasswordHashes", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Check(known.OrderBy(value => value, StringComparer.Ordinal).SequenceEqual(seeded.OrderBy(value => value, StringComparer.Ordinal)),
            "The default-credential guard is out of step with the hashes shipped in UserDatabase.sql.");
        var user = new User { PasswordHash = seeded[0] };
        Check((bool)typeof(DatabaseService).GetMethod("UsesDefaultSeedPassword", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [user])!, "A seeded account password must require replacement.");
        user.PasswordHash = BCrypt.Net.BCrypt.HashPassword("Replaced-pass1!A", workFactor: 12);
        Check(!(bool)typeof(DatabaseService).GetMethod("UsesDefaultSeedPassword", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [user])!, "A replaced password must not be treated as a default credential.");
    }

    private static async Task ContractsAsync(TestRunner runner)
    {
        foreach (var property in new[] { "RoleName", "AccountStatus", "PrcLicenseNumber" })
            await runner.RunAsync("Account API: User." + property, () =>
                Check(typeof(User).GetProperty(property)?.PropertyType == typeof(string), "Missing User." + property));
        await runner.RunAsync("Account API: PRC license defaults to empty", () =>
            Check(new User().PrcLicenseNumber == string.Empty, "Optional PRC license must default to empty."));
        foreach (var (name, value) in new[]
        {
            ("Mls", "Medical Laboratory Scientist(MLS)/Medical Technologist(MT)"),
            ("Administrator", "Laboratory Administrator"), ("Superuser", "Superuser")
        })
            await runner.RunAsync("Account API: canonical " + name, () =>
                Check(Model("AccountRoles").GetField(name)?.GetRawConstantValue() as string == value, "Missing canonical role " + name));
        foreach (var (model, properties) in new[]
        {
            ("PasswordResetRequest", new (string, Type)[] { ("Id", typeof(int)), ("UserId", typeof(int)),
                ("Username", typeof(string)), ("RoleName", typeof(string)), ("Status", typeof(string)),
                ("RequestedAt", typeof(DateTime)), ("ExpiresAt", typeof(DateTime?)) }),
            ("ActivityLogEntry", new (string, Type)[] { ("Id", typeof(long)), ("ActorUsername", typeof(string)),
                ("Action", typeof(string)), ("TargetUserId", typeof(int?)), ("EntryId", typeof(int?)),
                ("Details", typeof(string)), ("CreatedAt", typeof(DateTime)) })
        })
            foreach (var (property, type) in properties)
                await runner.RunAsync($"Account API: {model}.{property}", () =>
                    Check(Model(model).GetProperty(property)?.PropertyType == type, "Missing model property " + property));
        await runner.RunAsync("Account API: GetUsersAsync", () => Method("AccountAdminService", "GetUsersAsync", typeof(Task<List<User>>), typeof(int), typeof(string)));
        await runner.RunAsync("Account API: admin CreateUserAsync", () => Method("AccountAdminService", "CreateUserAsync", typeof(Task<int>), typeof(int), typeof(User), typeof(string)));
        await runner.RunAsync("Account API: UpdateUserAsync", () => Method("AccountAdminService", "UpdateUserAsync", typeof(Task), typeof(int), typeof(User), typeof(string)));
        await runner.RunAsync("Account API: ApproveUserAsync", () => Method("AccountAdminService", "ApproveUserAsync", typeof(Task), typeof(int), typeof(int)));
        await runner.RunAsync("Account API: SetActiveAsync", () => Method("AccountAdminService", "SetActiveAsync", typeof(Task), typeof(int), typeof(int), typeof(bool)));
        await runner.RunAsync("Account API: recovery RequestAsync", () => Method("AccountRecoveryService", "RequestAsync", typeof(Task), typeof(string), typeof(string)));
        await runner.RunAsync("Account API: recovery GetRequestsAsync", () => Method("AccountRecoveryService", "GetRequestsAsync", typeof(Task<>).MakeGenericType(typeof(List<>).MakeGenericType(Model("PasswordResetRequest"))), typeof(int)));
        await runner.RunAsync("Account API: recovery ApproveAsync", () => Method("AccountRecoveryService", "ApproveAsync", typeof(Task<string>), typeof(int), typeof(int)));
        await runner.RunAsync("Account API: recovery RejectAsync", () => Method("AccountRecoveryService", "RejectAsync", typeof(Task), typeof(int), typeof(int)));
        await runner.RunAsync("Account API: recovery CompleteAsync", () => Method("AccountRecoveryService", "CompleteAsync", typeof(Task), typeof(string), typeof(string), typeof(string)));
        await runner.RunAsync("Account API: audit authorization", () => Method("AuditService", "AuthorizeAdministratorAsync", typeof(Task<string>), typeof(SqliteConnection), typeof(SqliteTransaction), typeof(int)));
        await runner.RunAsync("Account API: audit recording", () => Method("AuditService", "RecordAsync", typeof(Task), typeof(SqliteConnection), typeof(SqliteTransaction), typeof(int?), typeof(string), typeof(int?), typeof(int?), typeof(string)));
        await runner.RunAsync("Account API: audit listing", () => Method("AuditService", "GetEntriesAsync", typeof(Task<>).MakeGenericType(typeof(List<>).MakeGenericType(Model("ActivityLogEntry"))), typeof(int), typeof(string)));
    }

    private static Type Model(string name) => Assembly.GetType("MRHUMedLIS.App.Models." + name)
        ?? throw new TestFailure("Feature absent: " + name);

    private static void Method(string service, string method, Type returns, params Type[] parameters)
    {
        var type = Assembly.GetType("MRHUMedLIS.App.Services." + service);
        var api = type?.GetMethod(method, BindingFlags.Public | BindingFlags.Static, parameters);
        Check(api is not null && api.ReturnType == returns, "Feature absent: " + service + "." + method);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new TestFailure(message);
    }
}
