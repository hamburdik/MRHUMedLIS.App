using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

/// <summary>
/// Workstation licensing: the Windows Device ID and Product ID, the cost-14 BCrypt key hashed from those two
/// plus the validity period, the seal that binds a stored license to one machine and term, and the
/// revocation path reserved to the two seeded permanent accounts.
/// </summary>
public static class LicenseWorkflowTests
{
    private const string SettingKey = "WorkstationLicense";
    private const string ForeignDevice = "0F0F0F0F-1111-2222-3333-444444444444";
    private const string OtherProduct = "00330-53580-47751-AAPER";

    public static async Task<int> RunAsync()
    {
        var runner = new TestRunner();
        var directory = RequireIsolatedDirectory();
        var databasePath = Path.GetFullPath(new SqliteConnectionStringBuilder(AppConfig.ConnectionString).DataSource);
        Equal(directory, Path.GetDirectoryName(databasePath));
        using var connection = new SqliteConnection(AppConfig.ConnectionString);
        await connection.OpenAsync();
        var permanent = Convert.ToInt32(await ScalarAsync(connection, """
            SELECT u.Id FROM Users AS u JOIN Roles AS r ON r.RoleId = u.RoleId
            WHERE u.Username COLLATE BINARY = @name AND u.AccountStatus = 'Active' AND r.RoleName = @role;
            """, ("@name", "mrhu.superuser"), ("@role", AccountRoles.Superuser)));
        Check(permanent > 0, "The isolated database must contain the seeded permanent Superuser.");
        var superAdmin = Convert.ToInt32(await ScalarAsync(connection, """
            SELECT u.Id FROM Users AS u JOIN Roles AS r ON r.RoleId = u.RoleId
            WHERE u.Username COLLATE BINARY = @name AND u.AccountStatus = 'Active' AND r.RoleName = @role;
            """, ("@name", DatabaseService.SuperAdminUsername), ("@role", AccountRoles.Superuser)));
        Check(superAdmin > 0 && superAdmin != permanent, "The isolated database must contain the vendor super.admin account.");
        var users = new List<int>();
        try
        {
            var admin = await UserAsync(connection, users, AccountRoles.Administrator);
            var staff = await UserAsync(connection, users, AccountRoles.Mls);
            await IdentityAsync(runner);
            await DerivationAsync(runner);
            await TrialAsync(runner, connection);
            var sealedRecord = await ActivationAsync(runner, connection);
            await BindingAsync(runner, connection, sealedRecord);
            await RevocationAsync(runner, connection, admin, staff, permanent, superAdmin);
        }
        finally
        {
            await ExecuteAsync(connection, $"DELETE FROM ActivityLog WHERE Action IN ('Workstation license activated', 'Workstation license removed'); DELETE FROM ApplicationSettings WHERE SettingKey = '{SettingKey}';");
            foreach (var id in users)
                await ExecuteAsync(connection, "DELETE FROM ActivityLog WHERE ActorUserId = @id; DELETE FROM Users WHERE Id = @id;", ("@id", id));
        }
        Console.WriteLine($"License: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
    }

    private static async Task IdentityAsync(TestRunner runner) => await runner.RunAsync("License: the identifiers come from this workstation's Windows information", () =>
    {
        var deviceId = LicenseService.DeviceId;
        Check(Regex.IsMatch(deviceId, @"^[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}$")
            || Regex.IsMatch(deviceId, @"^MRHU-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}$"), $"{deviceId} is not a Windows device identity.");
        Equal(deviceId, LicenseService.DeviceId);
        Equal(Environment.MachineName, LicenseService.ComputerName);
        Check(Regex.IsMatch(LicenseService.ProductId, @"^[0-9A-Z-]{6,40}$"), $"{LicenseService.ProductId} is not a Product ID.");
        if (!OperatingSystem.IsWindows()) return;
        // The values must be the ones an administrator can read on the machine itself, not invented by the app.
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var cryptography = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        using var version = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        var guid = (cryptography?.GetValue("MachineGuid") as string)?.ToUpperInvariant();
        var product = (version?.GetValue("ProductId") as string)?.Trim().ToUpperInvariant();
        if (guid is { Length: > 0 }) Equal(guid, deviceId);
        if (product is { Length: > 0 }) Equal(product, LicenseService.ProductId);
    });

    private static async Task DerivationAsync(TestRunner runner)
    {
        await runner.RunAsync("License: Device ID, Product ID and validity form the text to hash", () =>
        {
            var text = LicenseService.HashText(LicenseService.DeviceId, LicenseService.ProductId, 370);
            Equal($"{LicenseService.DeviceId}|{LicenseService.ProductId}|370", text);
            Equal(text, LicenseService.HashText($"  {LicenseService.DeviceId.ToLowerInvariant()}  ", LicenseService.ProductId.ToLowerInvariant(), 370));
            Equal(text, LicenseService.HashTextForThisDevice(370));
            return Task.CompletedTask;
        });
        await runner.RunAsync("License: a generated key is a cost-14 BCrypt hash of that text", () =>
        {
            var text = LicenseService.HashTextForThisDevice();
            var key = LicenseService.GenerateKey(LicenseService.DeviceId, LicenseService.ProductId, LicenseService.LicenseTermDays);
            Check(Regex.IsMatch(key, @"^\$2[aby]\$14\$[./A-Za-z0-9]{53}$"), $"{key} is not a BCrypt hash at cost 14.");
            Check(BCrypt.Net.BCrypt.Verify(text, key), "A key must validate against the text the generator was given.");
            var again = LicenseService.GenerateKey(LicenseService.DeviceId, LicenseService.ProductId, LicenseService.LicenseTermDays);
            Check(again != key, "Each issue must carry its own salt.");
            Check(BCrypt.Net.BCrypt.Verify(text, again), "A re-issued key must also validate.");
            return Task.CompletedTask;
        });
        await runner.RunAsync("License: changing any of the three values breaks the key", () =>
        {
            var text = LicenseService.HashTextForThisDevice();
            var key = LicenseService.GenerateKey(LicenseService.DeviceId, LicenseService.ProductId, LicenseService.LicenseTermDays);
            Check(BCrypt.Net.BCrypt.Verify(text, key), "The matching text validates.");
            Check(!BCrypt.Net.BCrypt.Verify(LicenseService.HashText(ForeignDevice, LicenseService.ProductId, LicenseService.LicenseTermDays), key),
                "Another workstation must not share this key.");
            Check(!BCrypt.Net.BCrypt.Verify(LicenseService.HashText(LicenseService.DeviceId, OtherProduct, LicenseService.LicenseTermDays), key),
                "Another product must not share this key.");
            Check(!BCrypt.Net.BCrypt.Verify(LicenseService.HashText(LicenseService.DeviceId, LicenseService.ProductId, 365), key),
                "Another validity period must not share this key.");
            return Task.CompletedTask;
        });
        await runner.RunAsync("License: a key from another cost factor is refused", () =>
        {
            var text = LicenseService.HashTextForThisDevice();
            var other = BCrypt.Net.BCrypt.HashPassword(text, workFactor: 16);
            Check(!Regex.IsMatch(other, @"^\$2[aby]\$14\$"), "The fixture must be off-policy.");
            Check(!LicenseService.LicenseKeyAcceptable(other), "Only cost-14 keys may activate a workstation.");
            return Task.CompletedTask;
        });
        await runner.RunAsync("License: a generator using another BCrypt revision still issues a usable key", () =>
        {
            // bcrypt-generator.com and its clones differ on the $2a/$2b/$2y prefix, and none of them may be locked out.
            var text = LicenseService.HashTextForThisDevice();
            var key = BCrypt.Net.BCrypt.HashPassword(text, $"$2b${LicenseService.HashRounds}$./0123456789ABCDEFGHIJ");
            Check(key.StartsWith("$2b$14$"), $"The fixture must carry the revision it asked for, got {key[..7]}.");
            Check(LicenseService.LicenseKeyAcceptable(key), "A cost-14 key of any revision is shaped to activate.");
            Check(BCrypt.Net.BCrypt.Verify(text, key), "A pasted $2b key must validate against the workstation's text.");
            Check(!BCrypt.Net.BCrypt.Verify(LicenseService.HashText(ForeignDevice, LicenseService.ProductId, LicenseService.LicenseTermDays), key),
                "Another workstation must not read the pasted key as its own.");
            return Task.CompletedTask;
        });
        await runner.RunAsync("License: malformed identifiers and periods are refused before a key is issued", () =>
        {
            foreach (var deviceId in new[] { "", "   ", "MSHC-8F2A-91BC-7D30", "8F2A-91BC-7D30", "MRHU-8F2A-91BC",
                "MRHU-8F2A-91BG-7D30", "E6C78C82-2CB8-4B4A-A1C9-7A73D54DC4E", "E6C78C82-2CB8-4B4A-A1C9-7A73D54DC4E90" })
                Reject<ArgumentException>(() => LicenseService.GenerateKey(deviceId, LicenseService.ProductId, 370), deviceId);
            foreach (var productId in new[] { "", "   " })
                Reject<ArgumentException>(() => LicenseService.GenerateKey(LicenseService.DeviceId, productId, 370), productId);
            foreach (var days in new[] { 0, -1, LicenseService.MaxTermDays + 1 })
                Reject<ArgumentException>(() => LicenseService.GenerateKey(LicenseService.DeviceId, LicenseService.ProductId, days), $"{days} days");
            Reject<ArgumentException>(() => LicenseService.GenerateKey(LicenseService.DeviceId, new string('9', 40), 370), "an over-long identity");
        });
    }

    private static async Task TrialAsync(TestRunner runner, SqliteConnection connection)
    {
        await runner.RunAsync("License: an unactivated workstation reads the demo trial clock", async () =>
        {
            Equal(null, await StoredAsync(connection));
            var license = await LicenseService.ReadAsync();
            var trialDays = DemoLicense.DaysRemaining();
            Equal(trialDays > 0 ? LicenseStatus.Trial : LicenseStatus.Expired, license.Status);
            Equal(trialDays, license.RemainingDays);
            Equal(null, license.IssuedAt);
            Equal(null, license.ExpiresAt);
        });
        await runner.RunAsync("License: the demo clock runs seven months from the day this workstation first launched", () =>
        {
            Equal(213, DemoLicense.TermDays);
            // The anchor lives beside the database, so removing and reinstalling the program cannot restart it.
            var marker = Path.Combine(AppConfig.DataDirectory, "license-trial.txt");
            Check(File.Exists(marker), "The first launch date must be recorded on this workstation.");
            var stamped = DateTime.ParseExact(File.ReadAllText(marker).Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
            Equal(stamped, DemoLicense.IssueDate.Date);
            Equal(DemoLicense.IssueDate.Date.AddDays(DemoLicense.TermDays), DemoLicense.ExpiryDate.Date);
            // A workstation whose clock would start before this build shipped still gets only this build's term.
            Check(DemoLicense.IssueDate.Date >= new DateTime(2026, 12, 21), "The trial cannot be anchored before the release date.");
            Check(DemoLicense.IssueDate.Date <= DateTime.Today, "A trial cannot start in the future.");
            var remaining = DemoLicense.DaysRemaining();
            Equal(DemoLicense.TermDays, DemoLicense.DaysRemaining(DemoLicense.IssueDate));
            Equal(Math.Max(0, (int)(DemoLicense.ExpiryDate.Date - DateTime.Today).Days), remaining);
            Check(remaining <= DemoLicense.TermDays, $"A demonstration cannot outlast its {DemoLicense.TermDays}-day term: {remaining} days remain.");
            Equal(remaining <= 30, DemoLicense.IsExpiringSoon());
        });
    }

    private static async Task<string> ActivationAsync(TestRunner runner, SqliteConnection connection)
    {
        var key = LicenseService.GenerateKey(LicenseService.DeviceId, LicenseService.ProductId, LicenseService.LicenseTermDays);
        await runner.RunAsync("License: empty, malformed and foreign keys are refused without a trace", async () =>
        {
            var audit = await AuditCountAsync(connection);
            var error = await RejectAsync<InvalidOperationException>(() => LicenseService.ActivateAsync(string.Empty));
            Check(error.Message.Contains("license key"), $"An empty key is explained: {error.Message}");
            error = await RejectAsync<InvalidOperationException>(() => LicenseService.ActivateAsync("ABCD-EFGH"));
            Check(!error.Message.Contains("BCrypt") && !error.Message.Contains($"cost {LicenseService.HashRounds}"),
                $"A refusal must not teach an operator how a key is built: {error.Message}");
            error = await RejectAsync<InvalidOperationException>(() =>
                LicenseService.ActivateAsync(LicenseService.GenerateKey(ForeignDevice, LicenseService.ProductId, LicenseService.LicenseTermDays)));
            Check(error.Message.Contains("not issued for this workstation") && error.Message.Contains(LicenseService.DeviceId),
                $"A foreign key names this machine: {error.Message}");
            // The pre-image is the whole secret: an operator who reads it can hash it themselves.
            Check(!error.Message.Contains(LicenseService.HashTextForThisDevice()),
                $"A refusal must never echo the text to hash: {error.Message}");
            Equal(null, await StoredAsync(connection));
            Equal(audit, await AuditCountAsync(connection));
        });
        await runner.RunAsync("License: activation stores the cost-14 key and never the hashed text", async () =>
        {
            await LicenseService.ActivateAsync(key);
            var stored = JsonNode.Parse((await StoredAsync(connection))!)!.AsObject();
            Equal(LicenseService.DeviceId, (string?)stored["DeviceId"]);
            Equal(LicenseService.ProductId, (string?)stored["ProductId"]);
            Equal(LicenseService.LicenseTermDays, (int?)stored["Days"]);
            var seal = (string?)stored["LicenseHash"];
            Check(seal is not null && Regex.IsMatch(seal, @"^\$2[aby]\$14\$"), $"The seal must be BCrypt at cost 14, got {seal}");
            Check(!stored.ToJsonString().Contains(LicenseService.HashTextForThisDevice()), "The hashed text must never reach storage.");
            Equal(key, seal);
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey = '{SettingKey}';")));
            Check(1L == Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'Workstation license activated' AND ActorUserId IS NULL AND Details LIKE @like;",
                ("@like", "%" + LicenseService.DeviceId + "%"))), "Activation happens before sign-in and is audited with the Device ID.");
        });
        var record = await StoredAsync(connection);
        await runner.RunAsync("License: the sealed record reads Active for its whole term", async () =>
        {
            var license = await LicenseService.ReadAsync();
            Equal(LicenseStatus.Active, license.Status);
            Equal("Active", license.Detail);
            Equal(LicenseService.LicenseTermDays, license.Days);
            Check(license.IssuedAt is not null, "An activated license records when it was issued.");
            Check(license.ExpiresAt > license.IssuedAt, "An activated license records a later expiry.");
            Check(license.RemainingDays is LicenseService.LicenseTermDays or LicenseService.LicenseTermDays - 1,
                $"A fresh license keeps its full term, got {license.RemainingDays} days.");
            Check(license.ExpiresAt!.Value.Date >= DateTime.Today.AddDays(LicenseService.LicenseTermDays - 1),
                $"A {LicenseService.LicenseTermDays}-day term is counted from issue, got {license.ExpiresAt:yyyy-MM-dd}.");
        });
        return record!;
    }

    private static async Task BindingAsync(TestRunner runner, SqliteConnection connection, string sealedRecord)
    {
        await runner.RunAsync("License: a record carried from another workstation is Invalid", async () =>
        {
            await RewriteAsync(connection, record => record["DeviceId"] = ForeignDevice);
            var license = await LicenseService.ReadAsync();
            Equal(LicenseStatus.Invalid, license.Status);
            Check(license.Detail.Contains(ForeignDevice) && license.Detail.Contains(LicenseService.DeviceId),
                $"The mismatch names both machines: {license.Detail}");
            await StoreAsync(connection, sealedRecord);
            Equal(LicenseStatus.Active, (await LicenseService.ReadAsync()).Status);
        });
        await runner.RunAsync("License: a record from another product is Invalid", async () =>
        {
            await RewriteAsync(connection, record => record["ProductId"] = OtherProduct);
            Equal(LicenseStatus.Invalid, (await LicenseService.ReadAsync()).Status);
            await StoreAsync(connection, sealedRecord);
            Equal(LicenseStatus.Active, (await LicenseService.ReadAsync()).Status);
        });
        await runner.RunAsync("License: lengthening the stored term invalidates the license", async () =>
        {
            await RewriteAsync(connection, record =>
            {
                record["Days"] = LicenseService.MaxTermDays;
                record["ExpiresAt"] = DateTime.Now.AddDays(LicenseService.MaxTermDays).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
            });
            var license = await LicenseService.ReadAsync();
            Equal(LicenseStatus.Invalid, license.Status);
            Check(license.Detail.Contains("validity period"), $"An edited term is refused as a bad record: {license.Detail}");
            await StoreAsync(connection, sealedRecord);
            Equal(LicenseStatus.Active, (await LicenseService.ReadAsync()).Status);
        });
        await runner.RunAsync("License: a seal from another cost factor no longer matches this workstation", async () =>
        {
            await RewriteAsync(connection, record =>
                record["LicenseHash"] = BCrypt.Net.BCrypt.HashPassword(LicenseService.HashTextForThisDevice(), workFactor: 10));
            var license = await LicenseService.ReadAsync();
            Equal(LicenseStatus.Invalid, license.Status);
            Check(license.Detail.Contains("not a valid key"), $"An off-policy seal is refused: {license.Detail}");
            Check(!license.Detail.Contains("BCrypt"), $"A status readable before sign-in stays silent on the scheme: {license.Detail}");
            await StoreAsync(connection, sealedRecord);
        });
        await runner.RunAsync("License: an unreadable record falls back to the trial clock", async () =>
        {
            await StoreAsync(connection, "this is not a license record");
            var license = await LicenseService.ReadAsync();
            Check(license.Status is LicenseStatus.Trial or LicenseStatus.Expired, $"Garbage cannot sign a machine in: {license.Status}");
            await StoreAsync(connection, sealedRecord);
        });
        await runner.RunAsync("License: a lapsed term reads Expired and stops being usable", async () =>
        {
            await RewriteAsync(connection, record =>
            {
                record["ExpiresAt"] = DateTime.Now.AddDays(-1).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
                record["IssuedAt"] = DateTime.Now.AddDays(-30).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
            });
            var license = await LicenseService.ReadAsync();
            Equal(LicenseStatus.Expired, license.Status);
            Equal(0, license.RemainingDays);
            Check(license.Detail.Contains("expired on"), $"An expired license states the date: {license.Detail}");
            await RejectAsync<InvalidOperationException>(() =>
                LicenseService.ActivateAsync(LicenseService.GenerateKey(ForeignDevice, LicenseService.ProductId, LicenseService.LicenseTermDays)));
            await StoreAsync(connection, sealedRecord);
            Equal(LicenseStatus.Active, (await LicenseService.ReadAsync()).Status);
        });
    }

    private static async Task RevocationAsync(TestRunner runner, SqliteConnection connection, int admin, int staff, int permanent, int superAdmin) =>
        await runner.RunAsync("License: only the permanent Superuser accounts may revoke this workstation", async () =>
        {
            var stored = await StoredAsync(connection);
            foreach (var actor in new[] { admin, staff, 0, -1, int.MaxValue })
                await RejectAsync<InvalidOperationException>(() => LicenseService.DeactivateAsync(actor));
            Equal(stored, await StoredAsync(connection));
            Equal(LicenseStatus.Active, (await LicenseService.ReadAsync()).Status);
            await LicenseService.DeactivateAsync(permanent);
            Equal(null, await StoredAsync(connection));
            var license = await LicenseService.ReadAsync();
            Equal(DemoLicense.DaysRemaining() > 0 ? LicenseStatus.Trial : LicenseStatus.Expired, license.Status);
            Check(1L == Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'Workstation license removed' AND ActorUserId = @actor;",
                ("@actor", permanent))), "Revoking a license is audited to the Superuser.");
            await LicenseService.DeactivateAsync(permanent);
            Equal(null, await StoredAsync(connection));
            // The vendor account holds the same authority over the workstation seal as the seeded superuser.
            await LicenseService.DeactivateAsync(superAdmin);
            Equal(null, await StoredAsync(connection));
            Check(1L == Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'Workstation license removed' AND ActorUserId = @actor;",
                ("@actor", superAdmin))), "The vendor revocation is audited to super.admin.");
        });

    private static async Task<int> UserAsync(SqliteConnection connection, List<int> users, string role)
    {
        var name = "license_" + Guid.NewGuid().ToString("N");
        var id = Convert.ToInt32(await ScalarAsync(connection, """
            INSERT INTO Users (Username, FirstName, LastName, EmailAddress, PasswordHash, RoleId, AccountStatus)
            SELECT @name, 'License', 'Fixture', @email, 'not-a-login-hash', RoleId, 'Active'
            FROM Roles WHERE RoleName = @role RETURNING Id;
            """, ("@name", name), ("@email", name + "@example.invalid"), ("@role", role)));
        users.Add(id);
        return id;
    }

    private static async Task<string?> StoredAsync(SqliteConnection connection) =>
        await ScalarAsync(connection, $"SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = '{SettingKey}';") as string;

    private static async Task StoreAsync(SqliteConnection connection, string payload) => await ExecuteAsync(connection, """
        INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES (@key, @value)
        ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
        """, ("@key", SettingKey), ("@value", payload));

    private static async Task RewriteAsync(SqliteConnection connection, Action<JsonObject> edit)
    {
        var stored = JsonNode.Parse((await StoredAsync(connection))!)!.AsObject();
        edit(stored);
        await StoreAsync(connection, stored.ToJsonString());
    }

    private static async Task<long> AuditCountAsync(SqliteConnection connection) =>
        Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"));

    private static string RequireIsolatedDirectory()
    {
        // This MUST precede touching AppConfig: a license is machine-wide, so a direct run must never seal a live database.
        var configured = typeof(SqliteTestDatabase).GetField("_directory", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as string;
        Check(!string.IsNullOrEmpty(configured) && string.Equals(configured, Environment.GetEnvironmentVariable("MRHUMEDLIS_DATA_DIRECTORY"),
            StringComparison.OrdinalIgnoreCase), "Run --license through Program's SqliteTestDatabase wrapper; no live database access is allowed.");
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured!));
        Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), Path.GetDirectoryName(directory));
        Check(Path.GetFileName(directory).StartsWith("MRHUWorkflow_", StringComparison.Ordinal),
            "License fixtures are allowed only in the disposable workflow database.");
        return directory;
    }

    private static void Reject<T>(Action action, string scenario) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name} for '{scenario}'.");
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
