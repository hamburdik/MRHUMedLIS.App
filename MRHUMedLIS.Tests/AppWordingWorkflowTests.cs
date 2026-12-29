using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

/// <summary>
/// The wording of the face of the application: the clinic name on the login page, the header of the laboratory entry
/// page, and the name every title bar prints. It is renamed by the vendor super.admin account alone, stored apart from
/// the Patient Laboratory Request page so neither reset reaches the other, and read by a window that has no signed in
/// account yet, because the login page has to name the clinic before anyone may sign in. The standing controls of the
/// face — a label, a button, a tab, a link — are deliberately absent: they print the text the application ships with.
/// </summary>
public static class AppWordingWorkflowTests
{
    private static readonly int PrefixLength = AppWordingCatalog.StoragePrefix.Length;

    /// <summary>
    /// Wordings an earlier build offered for the standing controls of the face — its labels, buttons, tabs and links —
    /// which the manager no longer renames. A workstation that renamed one keeps that settings row, so the read must
    /// ignore it rather than paint a wording over text the vendor was never offered.
    /// </summary>
    private static readonly string[] RetiredControlWordings =
    [
        "login.username", "login.password", "login.showPassword", "login.forgotPassword", "login.captcha",
        "login.captchaHint", "login.signIn", "login.clear", "login.noAccount", "login.createAccount",
        "tab.laboratoryEntries", "button.administration", "button.signOut", "header.administrator", "button.adminSignOut"
    ];

    /// <summary>
    /// Wordings an earlier build offered for the title bar of every window, which the manager no longer renames. A bar
    /// that names the work in hand says nothing about the clinic, so each window prints the text it was built for and
    /// only the laboratory entry bar, which sits beside the header the vendor does rename, stays a wording. A
    /// workstation that renamed one of these keeps its settings row, which the read must ignore.
    /// </summary>
    private static readonly string[] RetiredTitleWordings =
    [
        "title.login", "title.dashboard", "title.register", "title.report", "title.license", "title.requestDetails",
        "title.session"
    ];

    /// <summary>
    /// Runs one case against the database rather than the window cache: this suite stores settings rows with raw SQL,
    /// which the rows a previous case left cached cannot know about.
    /// </summary>
    private static Task Case(TestRunner runner, string name, Func<Task> body) => runner.RunAsync(name, async () =>
    {
        WordingStore.ForgetWorkstation();
        await body();
    });

    private static Task Case(TestRunner runner, string name, Action body) => Case(runner, name, () =>
    {
        body();
        return Task.CompletedTask;
    });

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

        await Case(runner, "App wording: the catalog names every wording of the face once", () =>
        {
            Check(AppWordingCatalog.All.Count >= 5, "The catalog must reach the clinic name, the entry header and its title bar.");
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
            Equal("Medical Laboratory Scientist(MLS)/Medical Technologist(MT)", AppWordingCatalog.Designed("header.entryRole"));
            foreach (var key in RetiredControlWordings)
            {
                Check(AppWordingCatalog.Find(key) is null, $"{key} names a standing control, so the manager must not print it.");
                Check(!AppWordingCatalog.IsStyleable(key), $"{key} has no typography to choose once it leaves the catalog.");
                Check(AppWordingCatalog.Validate(key, "Anything") is not null, $"{key} cannot be renamed any more.");
                Check(AppWordingCatalog.Set.ValidateStyleKey(key) is not null, $"{key} cannot be restyled any more.");
            }
            foreach (var key in RetiredTitleWordings)
            {
                Check(AppWordingCatalog.Find(key) is null, $"{key} titles a window that names its own work, so the manager must not print it.");
                Check(AppWordingCatalog.Validate(key, "Anything") is not null, $"{key} cannot be renamed any more.");
                Check(AppWordingCatalog.Set.ValidateStyleKey(key) is not null, $"{key} cannot be restyled any more.");
            }
        });

        await Case(runner, "App wording: the entry bar is the one title the vendor renames", () =>
        {
            var none = new Dictionary<string, string>(StringComparer.Ordinal);
            Equal("Laboratory Entry", AppWordingCatalog.Effective("title.entry", none));
            // The entry window is renamed beside the header it prints above, not among the other title bars.
            Equal(AppWordingCatalog.HeaderGroup, AppWordingCatalog.Find("title.entry")!.Group,
                "The laboratory entry title bar belongs with the header of that page.");
            Equal("Title bar of the laboratory entry window", AppWordingCatalog.Row("title.entry"));
            Check(!AppWordingCatalog.IsStyleable("title.entry"), "A native title bar is renamed but never restyled.");
            Equal(AppWordingCatalog.HeaderGroup, AppWordingCatalog.Find(AppWordingCatalog.ApplicationNameKey)!.Group,
                "The application name is renamed beside the title bar it prints in.");
            Check(AppWordingCatalog.IsStyleable(AppWordingCatalog.ApplicationNameKey),
                "The application name prints as text the application owns, so it is restyled too.");
            Check(AppWordingCatalog.Groups.Count == 3, "The card holds a heading nobody may rename: " +
                string.Join(", ", AppWordingCatalog.Groups.Select(group => group.Title)));
            var stored = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [AppWordingCatalog.ApplicationNameKey] = "RHU Laboratory",
                ["title.entry"] = "Encoding Room"
            };
            Equal("Encoding Room", AppWordingCatalog.Effective("title.entry", stored));
            Equal("RHU Laboratory", AppWordingCatalog.Effective(AppWordingCatalog.ApplicationNameKey, stored));
        });

        await Case(runner, "App wording: the notification area carries a name of its own", () =>
        {
            Equal(AppWordingCatalog.TrayGroup, AppWordingCatalog.Find(AppWordingCatalog.TrayNameKey)!.Group,
                "The name beside the clock is renamed under its own heading, not among the windows.");
            Equal("Application name in the notification area", AppWordingCatalog.Row(AppWordingCatalog.TrayNameKey));
            Equal("MRHUMedLIS", AppWordingCatalog.Designed(AppWordingCatalog.TrayNameKey));
            Check(!AppWordingCatalog.IsStyleable(AppWordingCatalog.TrayNameKey),
                "Windows draws the label beside the clock, so the name there is renamed but never restyled.");
            Check(AppWordingCatalog.Set.ValidateStyleKey(AppWordingCatalog.TrayNameKey) is not null,
                "A name the shell prints must refuse a typography instead of storing one that prints nowhere.");
            var none = new Dictionary<string, string>(StringComparer.Ordinal);
            Equal("MRHUMedLIS", AppWordingCatalog.Effective(AppWordingCatalog.TrayNameKey, none));
            // The icon keeps its own brand while the title bars carry the clinic, so neither rename reaches the other.
            var icon = new Dictionary<string, string>(StringComparer.Ordinal) { [AppWordingCatalog.TrayNameKey] = "Bato Health Office" };
            Equal("Bato Health Office", AppWordingCatalog.Effective(AppWordingCatalog.TrayNameKey, icon));
            Equal("Malungon RHU Clinical Laboratory", AppWordingCatalog.Effective(AppWordingCatalog.ApplicationNameKey, icon));
            var bar = new Dictionary<string, string>(StringComparer.Ordinal) { [AppWordingCatalog.ApplicationNameKey] = "RHU Laboratory" };
            Equal("MRHUMedLIS", AppWordingCatalog.Effective(AppWordingCatalog.TrayNameKey, bar));
            Equal(1, AppWordingCatalog.InGroup(AppWordingCatalog.TrayGroup).Count(),
                "The notification area heading prints a wording the icon does not carry.");
        });

        await Case(runner, "App wording: a wording is trimmed, and only a usable one is accepted", () =>
        {
            Equal("RHU Laboratory", AppWordingCatalog.Normalize("  RHU Laboratory  "));
            Equal(string.Empty, AppWordingCatalog.Normalize("   "));
            Equal(null, AppWordingCatalog.Validate("app.name", "RHU Laboratory"));
            Equal(null, AppWordingCatalog.Validate("app.name", "  "), "A blank wording stands for the designed one.");
            Check(AppWordingCatalog.Validate("app.name", new string('A', AppWordingCatalog.MaxWordingLength + 1)) is not null,
                "An overlong wording must be refused.");
            Check(AppWordingCatalog.Validate("app.name", new string('A', AppWordingCatalog.MaxWordingLength)) is null,
                "The longest wording a title bar holds must be allowed.");
            Check(AppWordingCatalog.Validate("login.brandFirst", "MAL\tUNGNON") is not null, "A wording must not carry a control character.");
            var error = AppWordingCatalog.Validate("login.nope", "Anything");
            Check(error is not null, "Text the application never prints cannot be renamed.");
            Check(error!.Contains("application wording", StringComparison.Ordinal), $"An unknown wording names what it is: {error}");
        });

        await Case(runner, "App wording: the login page reads its wording with nothing renamed yet", async () =>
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

        await Case(runner, "App wording: super.admin renames the face and the windows read it back", async () =>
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
            Equal("Request Encoding", AppWordingCatalog.Effective("title.entry", quiet));
            Equal("Laboratory Staff", AppWordingCatalog.Effective("header.entryRole", await AppWordingSettingsService.ReadAsync(staff)));
            var setting = await ScalarAsync(connection, "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;",
                ("@key", AppWordingSettingsService.SettingKey(AppWordingCatalog.ApplicationNameKey)));
            Equal("RHU Clinical Laboratory", setting);
            Equal(4L, Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {prefixFilter};")));
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'ApplicationWordingsUpdated';")));
        });

        await Case(runner, "App wording: only the vendor super.admin account may rename the face", async () =>
        {
            foreach (var actor in denied)
            {
                var error = await RejectAsync<InvalidOperationException>(() =>
                    AppWordingSettingsService.SaveAsync(actor, new Dictionary<string, string?> { ["header.entryRole"] = "Laboratory Officer" }));
                Check(error.Message.Length > 0, $"A refusal must say why account {actor} was blocked.");
            }
            // The superuser role opens the administrator dashboard, so only the vendor identity itself is turned away by name.
            var vendorGate = await RejectAsync<InvalidOperationException>(() =>
                AppWordingSettingsService.SaveAsync(permanent, new Dictionary<string, string?> { ["header.entryRole"] = "Laboratory Officer" }));
            Check(vendorGate.Message.Contains("login page", StringComparison.Ordinal),
                $"A refusal must name what was blocked: {vendorGate.Message}");
            Equal(4, (await AppWordingSettingsService.ReadWorkstationAsync()).Count, "A refused rename stores nothing.");
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'ApplicationWordingsUpdated';")));
        });

        await Case(runner, "App wording: saving what the application already prints writes and audits nothing", async () =>
        {
            var before = await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;");
            Equal(0, await AppWordingSettingsService.SaveAsync(superAdmin, new Dictionary<string, string?>
            {
                [AppWordingCatalog.ApplicationNameKey] = "RHU Clinical Laboratory",
                ["login.brandSecond"] = "RHU Clinical Laboratory"
            }));
            Equal(before, await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"),
                "Saving the wording a window already prints is not an activity.");
        });

        await Case(runner, "App wording: an unusable rename is refused before anything is written", async () =>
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

        await Case(runner, "App wording: one reset returns one wording and leaves the others renamed", async () =>
        {
            Equal(true, await AppWordingSettingsService.ResetAsync(superAdmin, "title.entry"));
            var quiet = await AppWordingSettingsService.ReadWorkstationAsync();
            Equal(3, quiet.Count);
            Equal("Laboratory Entry", AppWordingCatalog.Effective("title.entry", quiet));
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

        await Case(runner, "App wording: resetting the face cannot reach the request page", async () =>
        {
            await RequestFieldSettingsService.SaveAsync(superAdmin,
                new Dictionary<string, string?> { ["field.firstName"] = "Given Name" });
            var requestRows = await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = 'patient_request_field.';");
            Equal(1L, Convert.ToInt64(requestRows));
            // The card offers only the pair beside each heading, so putting the whole face back is two resets, and the
            // heading with nothing renamed under it audits nothing.
            Equal(2, await AppWordingSettingsService.ResetGroupAsync(superAdmin, AppWordingCatalog.HeaderGroup));
            Equal(0, await AppWordingSettingsService.ResetGroupAsync(superAdmin, AppWordingCatalog.BrandGroup));
            Equal(0, (await AppWordingSettingsService.ReadWorkstationAsync()).Count);
            Equal(requestRows, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = 'patient_request_field.';"),
                "Resetting the application wording leaves the renamed request fields standing.");
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'ApplicationWordingsReset';")));
            await ExecuteAsync(connection,
                "DELETE FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = 'patient_request_field.';");
        });

        await Case(runner, "App wording: a section reset leaves the other sections renamed", async () =>
        {
            Equal(4, await AppWordingSettingsService.SaveAsync(superAdmin, new Dictionary<string, string?>
            {
                ["login.brandFirst"] = "Bato",
                ["login.brandSecond"] = "RHU Bato",
                [AppWordingCatalog.ApplicationNameKey] = "Bato Town Laboratory",
                ["title.entry"] = "Encoding Desk"
            }));
            var auditBefore = Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"));
            Equal(2, await AppWordingSettingsService.ResetGroupAsync(superAdmin, AppWordingCatalog.BrandGroup),
                "Resetting the login page must return both of the wordings it prints.");
            var quiet = await AppWordingSettingsService.ReadWorkstationAsync();
            Equal(2, quiet.Count, "A section reset took a wording of another section with it.");
            Equal("Malungon", AppWordingCatalog.Effective("login.brandFirst", quiet),
                "A reset section did not fall back to the wording the application was built with.");
            Equal("Bato Town Laboratory", AppWordingCatalog.Effective(AppWordingCatalog.ApplicationNameKey, quiet));
            Equal("Encoding Desk", AppWordingCatalog.Effective("title.entry", quiet));
            Equal(0L, Convert.ToInt64(await ScalarAsync(connection, """
                SELECT COUNT(*) FROM ApplicationSettings
                WHERE SettingKey IN ('application_wording.login.brandFirst', 'application_wording.login.brandSecond');
                """)), "A section reset left a row of its own section behind.");
            Equal(auditBefore + 1, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;")),
                "A section reset is not audited once.");
            Equal(0, await AppWordingSettingsService.ResetGroupAsync(superAdmin, AppWordingCatalog.BrandGroup),
                "Nothing renamed in the section means nothing reset.");
            Equal(auditBefore + 1, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;")),
                "An empty reset is not audited as a change.");
            await RejectAsync<InvalidOperationException>(() => AppWordingSettingsService.ResetGroupAsync(superAdmin, "windows"));
            await RejectAsync<InvalidOperationException>(() => AppWordingSettingsService.ResetGroupAsync(staff, AppWordingCatalog.BrandGroup));
            Equal(2, await AppWordingSettingsService.ResetGroupAsync(superAdmin, AppWordingCatalog.HeaderGroup),
                "This case must leave no renamed wording for the next one.");
        });

        await Case(runner, "App wording: the icon name stands apart from the name in the bars", async () =>
        {
            Equal(2, await AppWordingSettingsService.SaveAsync(superAdmin, new Dictionary<string, string?>
            {
                [AppWordingCatalog.TrayNameKey] = "Clinical Laboratory Tray",
                [AppWordingCatalog.ApplicationNameKey] = "Clinical Laboratory"
            }));
            Equal(1, await AppWordingSettingsService.ResetGroupAsync(superAdmin, AppWordingCatalog.TrayGroup),
                "Resetting the notification area must take its own row and no other.");
            var quiet = await AppWordingSettingsService.ReadWorkstationAsync();
            Equal("MRHUMedLIS", AppWordingCatalog.Effective(AppWordingCatalog.TrayNameKey, quiet),
                "The icon did not fall back to the brand it ships with.");
            Equal("Clinical Laboratory", AppWordingCatalog.Effective(AppWordingCatalog.ApplicationNameKey, quiet),
                "Resetting the icon took the name of the windows with it.");
            Equal(0L, Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey = 'application_wording.tray.name';")),
                "A reset of the notification area left its row standing.");
            Equal(1, await AppWordingSettingsService.ResetGroupAsync(superAdmin, AppWordingCatalog.HeaderGroup),
                "This case must leave no renamed wording for the next one.");
        });

        await Case(runner, "App wording: renaming the face writes settings rows and no schema", async () =>
        {
            var schemaBefore = await ScalarAsync(connection,
                "SELECT group_concat(name, '|') FROM (SELECT name FROM sqlite_master ORDER BY name);");
            var usersBefore = Convert.ToInt32(await ScalarAsync(connection, "SELECT COUNT(*) FROM Users;"));
            Equal(3, await AppWordingSettingsService.SaveAsync(superAdmin, new Dictionary<string, string?>
            {
                ["app.name"] = "Barangay Laboratory",
                ["login.brandFirst"] = "Malungon Town",
                ["title.entry"] = "Report Sheet"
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

        await Case(runner, "App wording: every wording at once stays inside one audit line", async () =>
        {
            var staged = AppWordingCatalog.All.ToDictionary(
                wording => wording.Key, wording => (string?)("Renamed " + new string('x', 40) + " " + wording.Row));
            Equal(AppWordingCatalog.All.Count, await AppWordingSettingsService.SaveAsync(superAdmin, staged));
            var details = Convert.ToString(await ScalarAsync(connection, """
                SELECT Details FROM ActivityLog WHERE Action = 'ApplicationWordingsUpdated' ORDER BY Id DESC LIMIT 1;
                """)) ?? string.Empty;
            Check(details.Length <= 1000, $"One rename of the whole face must fit the activity log column: {details.Length} characters");
            // A face small enough to name whole is named whole; a longer one is counted at the end of the line.
            var parts = details.Split("; ", StringSplitOptions.None);
            var counted = parts[^1].EndsWith(" more", StringComparison.Ordinal);
            Equal(AppWordingCatalog.All.Count, counted ? parts.Length - 1 : parts.Length,
                "The audit line must name every wording it saved, or count the ones it had to leave out.");
            var rows = await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {prefixFilter};");
            Equal(AppWordingCatalog.All.Count, Convert.ToInt32(rows));
            // No pair of the card reaches past its own heading, so the whole face goes back through one reset apiece.
            foreach (var (group, _) in AppWordingCatalog.Groups)
                Equal(AppWordingCatalog.InGroup(group).Count(),
                    await AppWordingSettingsService.ResetGroupAsync(superAdmin, group),
                    $"Resetting the {group} heading must remove the row of each renamed wording printed under it.");
            Equal(0, (await AppWordingSettingsService.ReadWorkstationAsync()).Count);
        });

        var stylePrefixFilter =
            $"substr(SettingKey, 1, {AppWordingCatalog.StyleStoragePrefix.Length}) = '{AppWordingCatalog.StyleStoragePrefix}'";

        await Case(runner, "App wording: a typography round trips and an unreadable one is dropped", () =>
        {
            Check(!AppWordingCatalog.StoragePrefix.StartsWith(AppWordingCatalog.StyleStoragePrefix, StringComparison.Ordinal)
                && !AppWordingCatalog.StyleStoragePrefix.StartsWith(AppWordingCatalog.StoragePrefix, StringComparison.Ordinal),
                "A typography reset must not be able to reach the wording rows, nor a wording reset the typography.");
            Check(AppWordingCatalog.Set.CarriesStyles, "The face of the application offers a chosen typography.");
            Check(!RequestFieldCatalog.Set.CarriesStyles, "The request page ships without a typography of its own.");
            Check(RequestFieldCatalog.Set.ValidateStyleKey("field.firstName")!.Contains("carries no chosen typography", StringComparison.Ordinal),
                "A set without typography says so.");
            var chosen = new ReportFieldStyle
            {
                FontFamily = "Georgia", FontSizePt = 9.5, Bold = true, Italic = true, ColorHex = "#111111"
            };
            var encoded = WordingStyle.Encode(chosen);
            Equal("font=Georgia;size=9.5;bold=1;italic=1;colour=#111111", encoded);
            var read = WordingStyle.Decode(encoded)!;
            Equal("Georgia", read.FontFamily);
            Equal(9.5, read.FontSizePt);
            Equal(true, read.Bold);
            Equal(true, read.Italic);
            Equal("#111111", read.ColorHex);
            Equal("Georgia, 9.5pt, bold, italic, Black", WordingStyle.Describe(chosen));
            Equal("plain weight, upright", WordingStyle.Describe(new ReportFieldStyle { Bold = false, Italic = false }));
            Equal(string.Empty, WordingStyle.Encode(new ReportFieldStyle()), "A wording printed as designed carries no style text.");
            Equal("colour=#D11A1A", WordingStyle.Encode(new ReportFieldStyle { ColorHex = "#d11a1a" }),
                "A stored colour is written the way the palette holds it.");
            Check(WordingStyle.Describe(new ReportFieldStyle()).Length == 0, "The designed typography has nothing to name.");
            var junk = new[]
            {
                null, string.Empty, ";", "font", "=Georgia", "font=", "weight=1", "font=Comic Sans MS", "colour=#FFFFFF",
                "size=40", "size=4", "size=wide", "bold=2", "italic=yes", "font=Georgia;colour=#123456"
            };
            foreach (var row in junk)
                Check(WordingStyle.Decode(row) is null, $"A row the sheet cannot print must be dropped, not guessed at: {row}");
            var forced = WordingStyle.Decode("font=Arial;size=12;bold=0;italic=0")!;
            Equal("Arial", forced.FontFamily);
            Equal(false, forced.Bold);
            Equal(false, forced.Italic);
            Equal(null, forced.ColorHex);
        });

        await Case(runner, "App wording: a chosen typography is stored beside the wording and audited once", async () =>
        {
            await ExecuteAsync(connection, $"DELETE FROM ApplicationSettings WHERE {stylePrefixFilter};");
            Equal(0, AppWordingSettingsService.ReadStylesForWindow().Count);
            var chosen = new ReportFieldStyle { FontFamily = "Georgia", FontSizePt = 9.5, Bold = true, ColorHex = "#111111" };
            var before = Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"));
            Equal(true, await AppWordingSettingsService.SaveStyleAsync(superAdmin, "login.brandFirst", chosen));
            var stored = Convert.ToString(await ScalarAsync(connection, """
                SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;
                """, ("@key", AppWordingSettingsService.StyleSettingKey("login.brandFirst"))));
            Equal("font=Georgia;size=9.5;bold=1;colour=#111111", stored);
            var window = AppWordingSettingsService.ReadStylesForWindow();
            Equal(1, window.Count, "The login page reads the typography chosen for its own wording.");
            Equal("Georgia", window["login.brandFirst"].FontFamily);
            Equal(9.5, window["login.brandFirst"].FontSizePt);
            Equal(true, window["login.brandFirst"].Bold);
            Equal(null, window["login.brandFirst"].Italic);
            Equal("#111111", window["login.brandFirst"].ColorHex);
            Equal(0L, Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {prefixFilter};")),
                "A chosen typography is not a renamed wording.");
            var details = Convert.ToString(await ScalarAsync(connection, """
                SELECT Details FROM ActivityLog WHERE Action = 'ApplicationWordingStyled' ORDER BY Id DESC LIMIT 1;
                """)) ?? string.Empty;
            Check(details.StartsWith("First line of the clinic name: ", StringComparison.Ordinal),
                $"The audit line names the wording it styled: {details}");
            Check(details.Contains("Georgia", StringComparison.Ordinal) && details.Contains("9.5pt", StringComparison.Ordinal),
                $"The audit line says what was chosen: {details}");
            Check(details.Contains("(was the typography the application was built with)", StringComparison.Ordinal),
                $"The audit line says what stood before: {details}");
            Equal(before + 1, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;")),
                "Choosing a typography is one activity.");
            // A window reads the same typography without a signed in account, and a staff read is not an activity.
            Equal(1, (await AppWordingSettingsService.ReadStylesAsync(staff)).Count);
            Equal(before + 1, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;")),
                "Reading the typography is not an activity.");
            Equal(false, await AppWordingSettingsService.SaveStyleAsync(superAdmin, "login.brandFirst", chosen),
                "Applying the typography that already stands changes nothing.");
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {stylePrefixFilter};")));
            Equal(before + 1, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;")),
                "Applying the typography that already stands is not an activity.");
        });

        await Case(runner, "App wording: a typography that cannot print is refused before it is stored", async () =>
        {
            var rows = await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {stylePrefixFilter};");
            var audits = await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;");
            var broken = new (string Why, ReportFieldStyle Style)[]
            {
                ("an unlisted font", new ReportFieldStyle { FontFamily = "Comic Sans MS" }),
                ("a size over the sheet's largest", new ReportFieldStyle { FontSizePt = 40 }),
                ("a size under the sheet's smallest", new ReportFieldStyle { FontSizePt = 4 }),
                ("an unlisted colour", new ReportFieldStyle { ColorHex = "#ABCDEF" })
            };
            foreach (var (why, style) in broken)
            {
                var error = await RejectAsync<InvalidOperationException>(() =>
                    AppWordingSettingsService.SaveStyleAsync(superAdmin, "app.name", style));
                Check(error.Message.Length > 0, $"A refusal must say why {why} cannot print.");
            }
            Check(!AppWordingCatalog.IsStyleable("title.entry"), "title.entry prints where the chosen typography cannot reach.");
            var bar = await RejectAsync<InvalidOperationException>(() =>
                AppWordingSettingsService.SaveStyleAsync(superAdmin, "title.entry", new ReportFieldStyle { FontFamily = "Georgia" }));
            Check(bar.Message.Contains("prints where the typeface", StringComparison.Ordinal),
                    $"A refusal must name the text that cannot be restyled: {bar.Message}");
            foreach (var key in RetiredTitleWordings)
            {
                var retired = await RejectAsync<InvalidOperationException>(() =>
                    AppWordingSettingsService.SaveStyleAsync(superAdmin, key, new ReportFieldStyle { FontFamily = "Georgia" }));
                Check(retired.Message.Contains("application wording", StringComparison.Ordinal),
                        $"A title that left the catalog is refused as a wording the face does not print: {retired.Message}");
            }
            var unknown = await RejectAsync<InvalidOperationException>(() =>
                AppWordingSettingsService.SaveStyleAsync(superAdmin, "login.nope", new ReportFieldStyle { FontFamily = "Georgia" }));
            Check(unknown.Message.Contains("application wording", StringComparison.Ordinal),
                $"A refusal must name what has no typography to choose: {unknown.Message}");
            Equal(rows, await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {stylePrefixFilter};"),
                "A refused typography stores nothing.");
            Equal(audits, await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"), "A refused typography audits nothing.");
        });

        await Case(runner, "App wording: only the vendor super.admin account may restyle the face", async () =>
        {
            var rows = await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {stylePrefixFilter};");
            var audits = await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;");
            foreach (var actor in denied)
            {
                var error = await RejectAsync<InvalidOperationException>(() => AppWordingSettingsService.SaveStyleAsync(actor,
                    "login.brandFirst", new ReportFieldStyle { FontFamily = "Times New Roman" }));
                Check(error.Message.Length > 0, $"A refusal must say why account {actor} was blocked.");
            }
            var vendorGate = await RejectAsync<InvalidOperationException>(() => AppWordingSettingsService.SaveStyleAsync(permanent,
                "login.brandFirst", new ReportFieldStyle { FontFamily = "Times New Roman" }));
            Check(vendorGate.Message.Contains("login page", StringComparison.Ordinal),
                $"A refusal must name what was blocked: {vendorGate.Message}");
            Equal(rows, await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {stylePrefixFilter};"),
                "A refused typography stores nothing.");
            Equal(audits, await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"), "A refused typography audits nothing.");
        });

        await Case(runner, "App wording: a name and its typography are put back apart", async () =>
        {
            Equal(2, await AppWordingSettingsService.SaveAsync(superAdmin, new Dictionary<string, string?>
            {
                ["login.brandFirst"] = "Malungon Town",
                [AppWordingCatalog.ApplicationNameKey] = "RHU Town Laboratory"
            }));
            Equal(true, await AppWordingSettingsService.SaveStyleAsync(superAdmin, "login.brandFirst",
                new ReportFieldStyle { FontFamily = "Verdana", Bold = true }));
            Equal(true, await AppWordingSettingsService.SaveStyleAsync(superAdmin, AppWordingCatalog.ApplicationNameKey,
                new ReportFieldStyle { ColorHex = "#004ED6" }));
            Equal(true, await AppWordingSettingsService.ResetAsync(superAdmin, "login.brandFirst"));
            Equal(2, AppWordingSettingsService.ReadStylesForWindow().Count,
                "Putting a wording back leaves the chosen typography standing.");
            Equal("Verdana", AppWordingSettingsService.ReadStylesForWindow()["login.brandFirst"].FontFamily);
            Equal(2L, Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {stylePrefixFilter};")));
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {prefixFilter};")));
            Equal(true, await AppWordingSettingsService.SaveStyleAsync(superAdmin, "login.brandFirst", new ReportFieldStyle()));
            Equal(1, AppWordingSettingsService.ReadStylesForWindow().Count,
                "Clearing one typography leaves the others chosen.");
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection, """
                SELECT COUNT(*) FROM ActivityLog WHERE Action = 'ApplicationWordingStyleCleared';
                """)));
            var cleared = Convert.ToString(await ScalarAsync(connection, """
                SELECT Details FROM ActivityLog WHERE Action = 'ApplicationWordingStyleCleared' ORDER BY Id DESC LIMIT 1;
                """)) ?? string.Empty;
            Check(cleared.Contains("the typography the application was built with", StringComparison.Ordinal),
                $"The audit line says what the wording went back to: {cleared}");
            Check(cleared.Contains("(was Verdana, bold)", StringComparison.Ordinal),
                $"The audit line says what stood before: {cleared}");
            Equal(1L, Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {prefixFilter};")),
                "Clearing a typography leaves the renamed wording standing.");
            Equal(1, await AppWordingSettingsService.ResetGroupAsync(superAdmin, AppWordingCatalog.HeaderGroup),
                "Resetting the names counts only the names, not the chosen typography.");
            Equal(1, AppWordingSettingsService.ReadStylesForWindow().Count,
                "Resetting the names leaves the chosen typography for the windows to print.");
            await ExecuteAsync(connection, $"DELETE FROM ApplicationSettings WHERE {stylePrefixFilter};");
            await ExecuteAsync(connection, $"DELETE FROM ApplicationSettings WHERE {prefixFilter};");
        });

        await Case(runner, "App wording: a stored typography the face cannot print is ignored", async () =>
        {
            await ExecuteAsync(connection, $"DELETE FROM ApplicationSettings WHERE {stylePrefixFilter};");
            foreach (var (key, value) in new (string, string)[]
                     {
                         ("login.brandFirst", "font=Comic Sans MS"),
                         ("login.nope", "font=Arial"),
                         ("title.entry", "font=Arial"),
                         (AppWordingCatalog.ApplicationNameKey, string.Empty)
                     })
            {
                await ExecuteAsync(connection, """
                    INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES (@key, @value)
                    ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
                    """, ("@key", AppWordingSettingsService.StyleSettingKey(key)), ("@value", value));
            }
            Equal(0, AppWordingSettingsService.ReadStylesForWindow().Count,
                "A typography the application cannot print is dropped rather than guessed at.");
            Equal(0, (await AppWordingSettingsService.ReadStylesAsync(staff)).Count);
            Equal(4L, Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {stylePrefixFilter};")),
                "Ignoring a row is not removing one.");
            await ExecuteAsync(connection, $"DELETE FROM ApplicationSettings WHERE {stylePrefixFilter};");
            var style = new ReportFieldStyle { FontFamily = "Georgia", FontSizePt = 11, Italic = true };
            Equal(true, await AppWordingSettingsService.SaveStyleAsync(superAdmin, "login.brandFirst", style));
            var read = AppWordingSettingsService.ReadStylesForWindow()["login.brandFirst"];
            Equal("Georgia", read.FontFamily);
            Equal(11.0, read.FontSizePt);
            Equal(null, read.Bold, "A typography that was never touched stays the application's own design.");
            Equal(true, read.Italic);
            Equal(0L, Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = 'patient_request_field.';")),
                "Choosing a typography of the face cannot reach the request page.");
            await ExecuteAsync(connection, $"DELETE FROM ApplicationSettings WHERE {stylePrefixFilter};");
        });

        await Case(runner, "App wording: a row for a wording the catalog no longer names is ignored", async () =>
        {
            await ExecuteAsync(connection, $"DELETE FROM ApplicationSettings WHERE {prefixFilter};");
            await ExecuteAsync(connection, $"DELETE FROM ApplicationSettings WHERE {stylePrefixFilter};");
            foreach (var key in new[] { "login.signIn", "button.signOut", "header.administrator", "title.login" })
            {
                await ExecuteAsync(connection, """
                    INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES (@key, @value)
                    ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
                    """, ("@key", AppWordingSettingsService.SettingKey(key)), ("@value", "Renamed control"));
                await ExecuteAsync(connection, """
                    INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES (@key, @value)
                    ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
                    """, ("@key", AppWordingSettingsService.StyleSettingKey(key)), ("@value", "font=Verdana"));
            }
            Equal(0, (await AppWordingSettingsService.ReadWorkstationAsync()).Count,
                "A leftover name for text the manager no longer offers cannot reach a window.");
            Equal(0, (await AppWordingSettingsService.ReadAsync(staff)).Count);
            Equal(0, AppWordingSettingsService.ReadStylesForWindow().Count,
                "A leftover typography for text the manager no longer offers cannot reach a window.");
            Equal(4L, Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {prefixFilter};")),
                "Ignoring a leftover row is not removing one.");
            Equal(4L, Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {stylePrefixFilter};")));
            // The manager cannot stage one of these keys either, so a rename of the face cannot revive a retired row.
            await RejectAsync<InvalidOperationException>(() => AppWordingSettingsService.SaveAsync(superAdmin,
                new Dictionary<string, string?> { ["login.signIn"] = "ENTER" }));
            await RejectAsync<InvalidOperationException>(() => AppWordingSettingsService.SaveAsync(superAdmin,
                new Dictionary<string, string?> { ["title.login"] = "Sign In" }));
            await RejectAsync<InvalidOperationException>(() => AppWordingSettingsService.ResetAsync(superAdmin, "login.signIn"));
            await RejectAsync<InvalidOperationException>(() => AppWordingSettingsService.ResetAsync(superAdmin, "title.login"));
            await RejectAsync<InvalidOperationException>(() => AppWordingSettingsService.SaveStyleAsync(superAdmin,
                "button.signOut", new ReportFieldStyle { FontFamily = "Verdana" }));
            // Nothing on the card names these keys, so no heading can sweep them and the card holds no reset of its own.
            foreach (var (group, _) in AppWordingCatalog.Groups)
                Equal(0, await AppWordingSettingsService.ResetGroupAsync(superAdmin, group),
                    $"A reset of the {group} heading reaches a wording it no longer names.");
            Equal(4L, Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT(*) FROM ApplicationSettings WHERE {prefixFilter};")),
                "A heading reset swept a row the catalog no longer names, though nothing can read it back.");
            await ExecuteAsync(connection, $"DELETE FROM ApplicationSettings WHERE {prefixFilter};");
            await ExecuteAsync(connection, $"DELETE FROM ApplicationSettings WHERE {stylePrefixFilter};");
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
