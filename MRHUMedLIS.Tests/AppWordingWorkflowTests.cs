using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

/// <summary>
/// The wording of the face of the application: the login page, the header and app bar of the windows, and the name
/// every title bar prints. It is renamed by the vendor super.admin account alone, stored apart from the Patient
/// Laboratory Request page so neither reset reaches the other, and read by a window that has no signed in account
/// yet, because the login page has to name the clinic before anyone may sign in.
/// </summary>
public static class AppWordingWorkflowTests
{
    private static readonly int PrefixLength = AppWordingCatalog.StoragePrefix.Length;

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
        var prefixFilter = $"substr(SettingKey, 1, {PrefixLength}) = '{AppWordingCatalog.StoragePrefix}'";

        await runner.RunAsync("App wording: the catalog names every wording of the face once", () =>
        {
            Check(AppWordingCatalog.All.Count >= 24, "The catalog must reach the login page, the headers and the title bars.");
            Equal(AppWordingCatalog.All.Count, AppWordingCatalog.All.Select(wording => wording.Key).Distinct(StringComparer.Ordinal).Count(),
                "Two wordings cannot share one key.");
            Equal(AppWordingCatalog.All.Count, AppWordingCatalog.Groups.Sum(group => AppWordingCatalog.InGroup(group.Key).Count()),
                "Every wording belongs to a group the manager shows.");
            foreach (var group in AppWordingCatalog.Groups)
                Check(AppWordingCatalog.InGroup(group.Key).Any(), "The manager shows a group with no wording in it: " + group.Key);
            foreach (var wording in AppWordingCatalog.All)
            {
                Check(wording.Key.All(character => !char.IsWhiteSpace(character)), $"{wording.Key} must not carry a space.");
                Check(!string.IsNullOrWhiteSpace(wording.Designed), $"{wording.Key} must ship with a wording.");
                Check(!string.IsNullOrWhiteSpace(wording.Row), $"{wording.Key} must be named in the manager.");
                Check(wording.Designed.Length <= AppWordingCatalog.MaxWordingLength,
                    $"{wording.Key} is designed with a wording longer than the manager allows.");
                Check(!wording.Designed.Any(char.IsControl), $"{wording.Key} must be designed without a control character.");
                Equal(wording.Key, AppWordingCatalog.Find(wording.Key)!.Key);
                Equal(wording.Row, AppWordingCatalog.Row(wording.Key));
                Equal(wording.Designed, AppWordingCatalog.Designed(wording.Key));
            }
            Equal("Malungon RHU Clinical Laboratory", AppWordingCatalog.Designed(AppWordingCatalog.ApplicationNameKey));
            Equal("Malungon", AppWordingCatalog.Designed("login.brandFirst"));
            Equal("RHU Clinical Laboratory", AppWordingCatalog.Designed("login.brandSecond"));
            Equal("LOGIN", AppWordingCatalog.Designed("login.signIn"));
            Equal("Medical Laboratory Scientist(MLS)/Medical Technologist(MT)", AppWordingCatalog.Designed("header.entryRole"));
            Equal("Laboratory Administrator", AppWordingCatalog.Designed("header.administrator"));
        });

        await runner.RunAsync("App wording: every window the application brands has a title wording", () =>
        {
            var none = new Dictionary<string, string>(StringComparer.Ordinal);
            Equal("Login", AppWordingCatalog.ModuleTitle("login", none));
            Equal("Laboratory Entry", AppWordingCatalog.ModuleTitle("entry", none));
            Equal("Dashboard", AppWordingCatalog.ModuleTitle("dashboard", none));
            Equal("Create Account", AppWordingCatalog.ModuleTitle("register", none));
            Equal("PDF Preview", AppWordingCatalog.ModuleTitle("report", none));
            Equal("License Activation", AppWordingCatalog.ModuleTitle("license", none));
            Equal("Session expired; finishing sign-out", AppWordingCatalog.ModuleTitle("session", none));
            Equal("Somewhere New", AppWordingCatalog.ModuleTitle("Somewhere New", none),
                "A window nobody catalogued still prints the text it was handed.");
            var stored = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [AppWordingCatalog.ApplicationNameKey] = "RHU Laboratory",
                ["title.entry"] = "Encoding Room"
            };
            Equal("Encoding Room", AppWordingCatalog.ModuleTitle("entry", stored));
            Equal("Login", AppWordingCatalog.ModuleTitle("login", stored), "A renamed module leaves the others standing.");
            Equal("RHU Laboratory", AppWordingCatalog.Effective(AppWordingCatalog.ApplicationNameKey, stored));
        });

        await runner.RunAsync("App wording: a wording is trimmed, and only a usable one is accepted", () =>
        {
            Equal("RHU Laboratory", AppWordingCatalog.Normalize("  RHU Laboratory  "));
            Equal(string.Empty, AppWordingCatalog.Normalize("   "));
            Equal(null, AppWordingCatalog.Validate("app.name", "RHU Laboratory"));
            Equal(null, AppWordingCatalog.Validate("app.name", "  "), "A blank wording stands for the designed one.");
            Check(AppWordingCatalog.Validate("app.name", new string('A', AppWordingCatalog.MaxWordingLength + 1)) is not null,
                "An overlong wording must be refused.");
            Check(AppWordingCatalog.Validate("app.name", new string('A', AppWordingCatalog.MaxWordingLength)) is null,
                "The longest wording a title bar holds must be allowed.");
            Check(AppWordingCatalog.Validate("login.signIn", "LOG\tIN") is not null, "A wording must not carry a control character.");
            var error = AppWordingCatalog.Validate("login.nope", "Anything");
            Check(error is not null, "Text the application never prints cannot be renamed.");
            Check(error!.Contains("application wording", StringComparison.Ordinal), $"An unknown wording names what it is: {error}");
        });

        await runner.RunAsync("App wording: the login page reads its wording with nothing renamed yet", async () =>
        {
            await ExecuteAsync(connection, $"DELETE FROM ApplicationSettings WHERE {prefixFilter};");
            var before = await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;");
            Equal(0, (await AppWordingSettingsService.ReadAsync(staff)).Count,
                "A workstation that renamed nothing carries no wording rows.");
            // The login page has no account to ask with, so its read stands on its own.
            var quiet = await AppWordingSettingsService.ReadWorkstationAsync();
            Equal(0, quiet.Count, "The login page reads the wording of this workstation.");
            Equal("Malungon RHU Clinical Laboratory", AppWordingCatalog.Effective(AppWordingCatalog.ApplicationNameKey, quiet));
            Equal(before, await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"), "Reading the wording is not an activity.");
            foreach (var actor in new[] { superAdmin, admin, staff, permanent })
                Equal(0, (await AppWordingSettingsService.ReadAsync(actor)).Count, $"Account {actor} reads a workstation that renamed nothing.");
            foreach (var actor in denied.Where(actor => actor != staff && actor != admin && actor != permanent))
                await RejectAsync<InvalidOperationException>(() => AppWordingSettingsService.ReadAsync(actor));
        });

        await runner.RunAsync("App wording: super.admin renames the face and the windows read it back", async () =>
        {
            var staged = new Dictionary<string, string?>
            {
                [AppWordingCatalog.ApplicationNameKey] = "RHU Clinical Laboratory",
                ["login.brandFirst"] = "Malungon Town",
                ["header.entryRole"] = "Laboratory Staff",
                ["title.entry"] = "Request Encoding"
            };
            Equal(4, await AppWordingSettingsService.SaveAsync(superAdmin, staged));
            var quiet = await AppWordingSettingsService.ReadWorkstationAsync();
            Equal(4, quiet.Count);
            Equal("RHU Clinical Laboratory", AppWordingCatalog.Effective(AppWordingCatalog.ApplicationNameKey, quiet));
            Equal("Request Encoding", AppWordingCatalog.ModuleTitle("entry", quiet));
            Equal("Login", AppWordingCatalog.ModuleTitle("login", quiet), "A window that was not renamed keeps its own wording.");
            Equal("Laboratory Staff", AppWordingCatalog.Effective("header.entryRole", await AppWordingSettingsService.ReadAsync(staff)));
            var setting = await ScalarAsync(connection, "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;",
                ("@key", AppWordingSettingsService.SettingKey(AppWordingCatalog.ApplicationNameKey)));
            Equal("RHU Clinical Laboratory", setting);
            Equal(4L, Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {prefixFilter};")));
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'ApplicationWordingsUpdated';")));
        });

        await runner.RunAsync("App wording: only the vendor super.admin account may rename the face", async () =>
        {
            foreach (var actor in denied)
            {
                var error = await RejectAsync<InvalidOperationException>(() =>
                    AppWordingSettingsService.SaveAsync(actor, new Dictionary<string, string?> { ["login.username"] = "Account" }));
                Check(error.Message.Length > 0, $"A refusal must say why account {actor} was blocked.");
            }
            // The superuser role opens the administrator dashboard, so only the vendor identity itself is turned away by name.
            var vendorGate = await RejectAsync<InvalidOperationException>(() =>
                AppWordingSettingsService.SaveAsync(permanent, new Dictionary<string, string?> { ["login.username"] = "Account" }));
            Check(vendorGate.Message.Contains("login page", StringComparison.Ordinal),
                $"A refusal must name what was blocked: {vendorGate.Message}");
            Equal(4, (await AppWordingSettingsService.ReadWorkstationAsync()).Count, "A refused rename stores nothing.");
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'ApplicationWordingsUpdated';")));
        });

        await runner.RunAsync("App wording: saving what the application already prints writes and audits nothing", async () =>
        {
            var before = await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;");
            Equal(0, await AppWordingSettingsService.SaveAsync(superAdmin, new Dictionary<string, string?>
            {
                [AppWordingCatalog.ApplicationNameKey] = "RHU Clinical Laboratory",
                ["login.password"] = "Password"
            }));
            Equal(before, await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"),
                "Saving the wording a window already prints is not an activity.");
        });

        await runner.RunAsync("App wording: an unusable rename is refused before anything is written", async () =>
        {
            var rows = await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {prefixFilter};");
            await RejectAsync<InvalidOperationException>(() =>
                AppWordingSettingsService.SaveAsync(superAdmin, new Dictionary<string, string?> { ["app.name"] = "Tab\tName" }));
            await RejectAsync<InvalidOperationException>(() => AppWordingSettingsService.SaveAsync(superAdmin,
                new Dictionary<string, string?> { ["app.name"] = new string('A', AppWordingCatalog.MaxWordingLength + 1) }));
            await RejectAsync<InvalidOperationException>(() => AppWordingSettingsService.SaveAsync(superAdmin,
                new Dictionary<string, string?> { ["login.nope"] = "Anything" }));
            Equal(rows, await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {prefixFilter};"),
                "A refused wording leaves the stored wordings alone.");
            await RejectAsync<InvalidOperationException>(() => AppWordingSettingsService.ResetAsync(superAdmin, "login.nope"));
        });

        await runner.RunAsync("App wording: one reset returns one wording and leaves the others renamed", async () =>
        {
            Equal(true, await AppWordingSettingsService.ResetAsync(superAdmin, "title.entry"));
            var quiet = await AppWordingSettingsService.ReadWorkstationAsync();
            Equal(3, quiet.Count);
            Equal("Laboratory Entry", AppWordingCatalog.ModuleTitle("entry", quiet));
            Equal("RHU Clinical Laboratory", AppWordingCatalog.Effective(AppWordingCatalog.ApplicationNameKey, quiet));
            Equal(false, await AppWordingSettingsService.ResetAsync(superAdmin, "title.entry"), "Resetting a wording that stands as designed removes nothing.");
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'ApplicationWordingReset';")));
            var details = Convert.ToString(await ScalarAsync(connection, """
                SELECT Details FROM ActivityLog WHERE Action = 'ApplicationWordingReset' ORDER BY Id DESC LIMIT 1;
                """)) ?? string.Empty;
            Check(details.Contains(AppWordingCatalog.Row("title.entry"), StringComparison.Ordinal),
                $"The audit line names the wording it returned: {details}");
            // Typing the designed wording over a rename is a rename the operator took back.
            Equal(1, await AppWordingSettingsService.SaveAsync(superAdmin,
                new Dictionary<string, string?> { ["login.brandFirst"] = "Malungon" }));
            Equal(2, (await AppWordingSettingsService.ReadWorkstationAsync()).Count);
        });

        await runner.RunAsync("App wording: resetting the face cannot reach the request page", async () =>
        {
            await RequestFieldSettingsService.SaveAsync(superAdmin,
                new Dictionary<string, string?> { ["field.firstName"] = "Given Name" });
            var requestRows = await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = 'patient_request_field.';");
            Equal(1L, Convert.ToInt64(requestRows));
            Equal(2, await AppWordingSettingsService.ResetAllAsync(superAdmin));
            Equal(0, (await AppWordingSettingsService.ReadWorkstationAsync()).Count);
            Equal(requestRows, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = 'patient_request_field.';"),
                "Resetting the application wording leaves the renamed request fields standing.");
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'ApplicationWordingsReset';")));
            await ExecuteAsync(connection,
                "DELETE FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = 'patient_request_field.';");
        });

        await runner.RunAsync("App wording: renaming the face writes settings rows and no schema", async () =>
        {
            var schemaBefore = await ScalarAsync(connection,
                "SELECT group_concat(name, '|') FROM (SELECT name FROM sqlite_master ORDER BY name);");
            var usersBefore = Convert.ToInt32(await ScalarAsync(connection, "SELECT COUNT(*) FROM Users;"));
            Equal(3, await AppWordingSettingsService.SaveAsync(superAdmin, new Dictionary<string, string?>
            {
                ["app.name"] = "Barangay Laboratory",
                ["login.signIn"] = "ENTER",
                ["button.signOut"] = "Log Out"
            }));
            Equal(0L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM laboratoryrequest;")),
                "Renaming a window wrote a laboratory record.");
            Equal(usersBefore, Convert.ToInt32(await ScalarAsync(connection, "SELECT COUNT(*) FROM Users;")),
                "Renaming a window added or removed an account.");
            Equal(schemaBefore, await ScalarAsync(connection,
                "SELECT group_concat(name, '|') FROM (SELECT name FROM sqlite_master ORDER BY name);"),
                "Renaming a window changed the schema.");
            await ExecuteAsync(connection, $"DELETE FROM ApplicationSettings WHERE {prefixFilter};");
        });

        await runner.RunAsync("App wording: every wording at once stays inside one audit line", async () =>
        {
            var staged = AppWordingCatalog.All.ToDictionary(
                wording => wording.Key, wording => (string?)("Renamed " + new string('x', 40) + " " + wording.Row));
            Equal(AppWordingCatalog.All.Count, await AppWordingSettingsService.SaveAsync(superAdmin, staged));
            var details = Convert.ToString(await ScalarAsync(connection, """
                SELECT Details FROM ActivityLog WHERE Action = 'ApplicationWordingsUpdated' ORDER BY Id DESC LIMIT 1;
                """)) ?? string.Empty;
            Check(details.Length <= 1000, $"One rename of the whole face must fit the activity log column: {details.Length} characters");
            Check(details.EndsWith(" more", StringComparison.Ordinal), "The audit line counts the wordings it could not name.");
            var rows = await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {prefixFilter};");
            Equal(AppWordingCatalog.All.Count, Convert.ToInt32(rows));
            Equal(AppWordingCatalog.All.Count, await AppWordingSettingsService.ResetAllAsync(superAdmin),
                "Resetting every wording must remove the row of each renamed one.");
            Equal(0, (await AppWordingSettingsService.ReadWorkstationAsync()).Count);
        });

        Console.WriteLine($"App wording workflow: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
    }

    private static async Task<int> UserAsync(SqliteConnection connection, string role, string status = "Active")
    {
        var name = "wording_" + Guid.NewGuid().ToString("N");
        using var command = new SqliteCommand("""
            INSERT INTO Users (Username, FirstName, LastName, EmailAddress, PasswordHash, RoleId, AccountStatus)
            SELECT @name, 'Wording', 'Fixture', @email, 'not-a-login-hash', RoleId, @status
            FROM Roles WHERE RoleName = @role RETURNING Id;
            """, connection);
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.AddWithValue("@email", name + "@example.invalid");
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@role", role);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static string RequireIsolatedDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("MRHUMEDLIS_DATA_DIRECTORY");
        Check(!string.IsNullOrWhiteSpace(configured), "Run application wording tests through the isolated workflow test runner.");
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured!));
        Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), Path.GetDirectoryName(directory));
        var name = Path.GetFileName(directory);
        Check(name.StartsWith("MRHUWorkflow_", StringComparison.Ordinal) && Guid.TryParseExact(name["MRHUWorkflow_".Length..], "N", out _),
            "Application wording fixtures are allowed only in the disposable workflow database.");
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
