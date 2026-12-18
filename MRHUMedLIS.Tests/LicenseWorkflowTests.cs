using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

/// <summary>
/// Workstation licensing: the Device ID shape, the Device ID + Product ID key derivation, the cost-16 seal
/// that binds a stored license to one machine, and the superuser-only revocation path.
/// </summary>
public static class LicenseWorkflowTests
{
    private const string SettingKey = "WorkstationLicense";
    private const string ForeignDevice = "MRHU-0123-4567-89AB";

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
            await RevocationAsync(runner, connection, admin, staff, permanent);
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

    private static async Task IdentityAsync(TestRunner runner) => await runner.RunAsync("License: the Device ID identifies this workstation and is stable", () =>
    {
        var deviceId = LicenseService.DeviceId;
        Check(Regex.IsMatch(deviceId, @"^MRHU-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}$"), $"{deviceId} is not an MRHU Device ID.");
        Equal(deviceId, LicenseService.DeviceId);
        Equal(Environment.MachineName, LicenseService.ComputerName);
        Equal("MRHU-MEDLIS-1", LicenseService.ProductId);
        return Task.CompletedTask;
    });

    private static async Task DerivationAsync(TestRunner runner)
    {
        await runner.RunAsync("License: Device ID plus Product ID derive one readable key", () =>
        {
            var key = LicenseService.GenerateKey(LicenseService.DeviceId, LicenseService.ProductId);
            Equal(key, LicenseService.GenerateKey($"  {LicenseService.DeviceId.ToLowerInvariant()}  ", LicenseService.ProductId));
            Equal(key, LicenseService.ExpectedKeyForThisDevice());
            Check(Regex.IsMatch(key, @"^([0-9A-Z]{4}-){3}[0-9A-Z]{4}$"), $"{key} is not four groups of four characters.");
            Check(key.Replace("-", string.Empty).All(character => !"ILOU".Contains(character)), $"{key} can be misread when transcribed.");
            return Task.CompletedTask;
        });
        await runner.RunAsync("License: changing either identifier changes the key", () =>
        {
            var key = LicenseService.ExpectedKeyForThisDevice();
            Check(key != LicenseService.GenerateKey(ForeignDevice, LicenseService.ProductId), "Another workstation must not share this key.");
            Check(key != LicenseService.GenerateKey(LicenseService.DeviceId, "MRHU-MEDLIS-2"), "Another product must not share this key.");
            return Task.CompletedTask;
        });
        await runner.RunAsync("License: malformed identifiers are refused before a key is issued", () =>
        {
            foreach (var deviceId in new[] { "", "   ", "MSHC-8F2A-91BC-7D30", "8F2A-91BC-7D30", "MRHU-8F2A-91BC", "MRHU-8F2A-91BG-7D30" })
                Reject<ArgumentException>(() => LicenseService.GenerateKey(deviceId, LicenseService.ProductId), deviceId);
            foreach (var productId in new[] { "", "   " })
                Reject<ArgumentException>(() => LicenseService.GenerateKey(LicenseService.DeviceId, productId), productId);
        });
    }

    private static async Task TrialAsync(TestRunner runner, SqliteConnection connection) => await runner.RunAsync("License: an unactivated workstation reads the demo trial clock", async () =>
    {
        Equal(null, await StoredAsync(connection));
        var license = await LicenseService.ReadAsync();
        var trialDays = DemoLicense.DaysRemaining();
        Equal(trialDays > 0 ? LicenseStatus.Trial : LicenseStatus.Expired, license.Status);
        Equal(trialDays, license.RemainingDays);
        Equal(null, license.IssuedAt);
        Equal(null, license.ExpiresAt);
    });

    private static async Task<string> ActivationAsync(TestRunner runner, SqliteConnection connection)
    {
        var expected = LicenseService.ExpectedKeyForThisDevice();
        await runner.RunAsync("License: empty, miscounted and foreign keys are refused without a trace", async () =>
        {
            var audit = await AuditCountAsync(connection);
            var error = await RejectAsync<InvalidOperationException>(() => LicenseService.ActivateAsync(string.Empty));
            Check(error.Message.Contains("16-character"), $"An empty key is explained: {error.Message}");
            error = await RejectAsync<InvalidOperationException>(() => LicenseService.ActivateAsync("ABCD-EFGH"));
            Check(error.Message.Contains("16 characters"), $"A short key is counted: {error.Message}");
            error = await RejectAsync<InvalidOperationException>(() => LicenseService.ActivateAsync(LicenseService.GenerateKey(ForeignDevice, LicenseService.ProductId)));
            Check(error.Message.Contains("not issued for this workstation") && error.Message.Contains(LicenseService.DeviceId),
                $"A foreign key names this machine: {error.Message}");
            Equal(null, await StoredAsync(connection));
            Equal(audit, await AuditCountAsync(connection));
        });
        await runner.RunAsync("License: activation stores a cost-16 seal and never the clear key", async () =>
        {
            await LicenseService.ActivateAsync(expected);
            var stored = JsonNode.Parse((await StoredAsync(connection))!)!.AsObject();
            Equal(LicenseService.DeviceId, (string?)stored["DeviceId"]);
            Equal(LicenseService.ProductId, (string?)stored["ProductId"]);
            var seal = (string?)stored["LicenseHash"];
            Check(seal is not null && seal.StartsWith("$2a$16$"), $"The seal must be BCrypt at cost 16, got {seal}");
            Check(!seal!.Contains(expected.Replace("-", string.Empty)), "The license key itself must never reach storage.");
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
            Check(license.IssuedAt is not null, "An activated license records when it was issued.");
            Check(license.ExpiresAt > license.IssuedAt, "An activated license records a later expiry.");
            Check(license.RemainingDays is LicenseService.LicenseTermDays or LicenseService.LicenseTermDays - 1,
                $"A fresh license keeps its full term, got {license.RemainingDays} days.");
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
            await RewriteAsync(connection, record => record["ProductId"] = "MRHU-MEDLIS-2");
            Equal(LicenseStatus.Invalid, (await LicenseService.ReadAsync()).Status);
            await StoreAsync(connection, sealedRecord);
            Equal(LicenseStatus.Active, (await LicenseService.ReadAsync()).Status);
        });
        await runner.RunAsync("License: a tampered seal no longer matches this workstation", async () =>
        {
            await RewriteAsync(connection, record =>
                record["LicenseHash"] = BCrypt.Net.BCrypt.HashPassword("AAAA-BBBB-CCCC-DDDD", workFactor: 10));
            var license = await LicenseService.ReadAsync();
            Equal(LicenseStatus.Invalid, license.Status);
            Check(license.Detail.Contains("does not match this workstation"), $"A forged record is refused: {license.Detail}");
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
            await RejectAsync<InvalidOperationException>(() => LicenseService.ActivateAsync(LicenseService.GenerateKey(ForeignDevice, LicenseService.ProductId)));
            await StoreAsync(connection, sealedRecord);
            Equal(LicenseStatus.Active, (await LicenseService.ReadAsync()).Status);
        });
    }

    private static async Task RevocationAsync(TestRunner runner, SqliteConnection connection, int admin, int staff, int permanent) =>
        await runner.RunAsync("License: only the permanent Superuser may revoke this workstation", async () =>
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
