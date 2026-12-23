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
            async Task<User> Fixture(int role, string status = "Active")
            {
                var user = Draft(role);
                user.Id = await Scalar<int>(connection, """
                    INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
                    VALUES(@username,'Account','Test',@email,@hash,@role,@status) RETURNING Id;
                    """, ("@username", user.Username), ("@email", user.EmailAddress), ("@hash", InitialHash), ("@role", role), ("@status", status));
                users.Add(user);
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
                    await AccountAdminService.UpdateUserAsync(admin.Id, user);
                    var listed = (await AccountAdminService.GetUsersAsync(admin.Id, user.Username)).Single();
                    Check(listed.PrcLicenseNumber == user.PrcLicenseNumber, "Edited license was not loaded by the admin listing.");
                    var edited = await Saved(user);
                    Check(edited.PrcLicenseNumber == user.PrcLicenseNumber && edited.PasswordHash == created.PasswordHash && edited.AccountStatus == created.AccountStatus,
                        "License edit lost its value or changed credentials/status.");
                    user.PrcLicenseNumber = "";
                    await AccountAdminService.UpdateUserAsync(admin.Id, user);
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
                await AccountAdminService.UpdateUserAsync(admin.Id, user);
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
                await AccountAdminService.SetActiveAsync(super.Id, disabled.Id, true);
                var created = Draft(adminRole);
                await AdminCreate(super.Id, created);
                created.FirstName = "Privileged";
                await AccountAdminService.UpdateUserAsync(super.Id, created);
                Check((await Saved(created)).FirstName == "Privileged", "Superuser cannot update administrator profile.");
                await AccountAdminService.SetActiveAsync(super.Id, created.Id, false);
                Check((await Saved(created)).AccountStatus == "Inactive", "Superuser cannot deactivate administrator.");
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
                await AccountAdminService.ApproveUserAsync(super.Id, registeredAdmin.Id);
                var seededAdminId = await Scalar<int>(connection, "SELECT Id FROM Users WHERE Username='mrhu_db';");
                var seededSuperId = await Scalar<int>(connection, "SELECT Id FROM Users WHERE Username='mrhu.superuser';");
                foreach (var actorId in new[] { seededAdminId, seededSuperId, createdAdmin.Id, registeredAdmin.Id, super.Id })
                {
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
        await runner.RunAsync("Account API: UpdateUserAsync", () => Method("AccountAdminService", "UpdateUserAsync", typeof(Task), typeof(int), typeof(User)));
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
