using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

public static class BackupWorkflowTests
{
    private const string PasswordSentinel = "NEVER_EXPORT_PASSWORD_HASH_abc123";
    private static readonly byte[] ResetSentinel = Encoding.ASCII.GetBytes("NEVER_EXPORT_RESET_HASH_12345678");
    private const string UnicodeText = "=雪 José Ελληνικά \U0001D11E";
    private const string PreciseNumber = "9007199254740993";
    private static readonly XNamespace Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace OfficeRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    public static async Task<int> RunAsync()
    {
        var runner = new TestRunner();
        await runner.RunAsync("Backup: isolated SQLite workflow", () => IntegrationAsync(runner));
        Console.WriteLine($"Backup results: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
    }

    private static async Task IntegrationAsync(TestRunner runner)
    {
        // This MUST precede touching AppConfig: direct invocation must never fall back to a live database.
        var configured = typeof(SqliteTestDatabase).GetField("_directory", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as string;
        Check(!string.IsNullOrEmpty(configured) && string.Equals(configured,
            Environment.GetEnvironmentVariable("MRHUMEDLIS_DATA_DIRECTORY"), StringComparison.OrdinalIgnoreCase),
            "Run --backups through Program's SqliteTestDatabase wrapper; no live database access is allowed.");
        using var connection = new SqliteConnection(AppConfig.ConnectionString);
        Check(string.Equals(Path.GetDirectoryName(new SqliteConnectionStringBuilder(connection.ConnectionString).DataSource),
            configured, StringComparison.OrdinalIgnoreCase), "Only the wrapper's disposable SQLite database may be used.");
        await connection.OpenAsync();
        Equal(10L, await ScalarAsync(connection, "PRAGMA user_version;"), "Schema 10 pregnancy, role attribution, entry draft, proper-case patient text and re-prefixed patient ids prerequisite");
        Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='DeletedUserAttribution';"), "Attribution table prerequisite");
        var root = Path.Combine(configured!, "backup-output-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var admin = await UserAsync(connection, "backup_admin", AccountRoles.Administrator);
            var superuser = await UserAsync(connection, "backup_super", AccountRoles.Superuser);
            var permanent = Convert.ToInt32(await ScalarAsync(connection, "SELECT Id FROM Users WHERE Username COLLATE BINARY = 'mrhu.superuser';"));
            // The raw exports and the setup copy belong to the vendor identity, which the application creates on start.
            DatabaseService.EnsurePermanentAccounts();
            var vendor = Convert.ToInt32(await ScalarAsync(connection, "SELECT Id FROM Users WHERE Username COLLATE BINARY = 'super.admin';"));
            var inactive = await UserAsync(connection, "backup_inactive", AccountRoles.Administrator, "Inactive");
            var pending = await UserAsync(connection, "backup_pending", AccountRoles.Superuser, "Pending");
            var staff = new List<int>();
            for (var index = 0; index < 205; index++)
                staff.Add(await UserAsync(connection, "backup_staff_" + index, AccountRoles.Mls));
            var creator = staff[0];
            var signature = Enumerable.Range(0, 204800).Select(index => (byte)(index % 251)).ToArray();
            await SeedLaboratoryAsync(connection, creator, staff[1], signature);
            await ExecuteAsync(connection, """
                INSERT INTO PasswordResetRequests (UserId, Status, ApprovedByUserId, ExpiresAt, CodeHash)
                VALUES (@user, 'Approved', @admin, '2099-01-01 00:00:00', @hash);
                INSERT INTO DeletedUserAttribution (UserId, FullName, PrcLicenseNumber)
                VALUES (@deleted, @name, '00007654');
                DELETE FROM Users WHERE Id = @deleted;
                """, ("@user", staff[1]), ("@admin", admin), ("@hash", ResetSentinel),
                ("@deleted", creator), ("@name", "Historical 雪 Technologist"));

            await runner.RunAsync("Backup: every actor but the vendor account produces no files or audits", async () =>
            {
                var before = await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;");
                foreach (var actor in new[] { inactive, pending, staff[1], 0, -1, int.MaxValue, creator })
                {
                    await RejectAsync(() => BackupService.ExportLaboratoryAsync(actor, Path.Combine(root, "denied-lab.xlsx")), typeof(InvalidOperationException), "active super.admin");
                    await RejectAsync(() => BackupService.ExportUsersAsync(actor, Path.Combine(root, "denied-users.xlsx")), typeof(InvalidOperationException), "active super.admin");
                    await RejectAsync(() => BackupService.CopySetupFilesAsync(actor, root), typeof(InvalidOperationException), "active super.admin");
                    await RejectAsync(() => GeneratedReportService.ExportAsync(actor, 2026, Path.Combine(root, "denied-report.xlsx")), typeof(InvalidOperationException), "Administrator or Superuser");
                }
                // Settings is open to any administrator, but only the vendor account may take the workstation's raw data.
                foreach (var actor in new[] { admin, superuser, permanent })
                {
                    await RejectAsync(() => BackupService.ExportLaboratoryAsync(actor, Path.Combine(root, "vendor-lab.xlsx")), typeof(InvalidOperationException), "active super.admin");
                    await RejectAsync(() => BackupService.ExportUsersAsync(actor, Path.Combine(root, "vendor-users.xlsx")), typeof(InvalidOperationException), "active super.admin");
                    await RejectAsync(() => BackupService.CopySetupFilesAsync(actor, root), typeof(InvalidOperationException), "active super.admin");
                }
                Equal(0, Directory.GetFileSystemEntries(root).Length, "Denied calls leave no temporary files or directories");
                Equal(before, await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"), "Denied audit count");
            });

            await runner.RunAsync("Generated report: permanent superuser export preserves the template and aggregates released entries", async () =>
            {
                async Task InsertEntry(int id, string code, string birth, string sex, string pregnancy, string received, bool released, params (string Test, string Result)[] results)
                {
                    await ExecuteAsync(connection, """
                        INSERT INTO laboratoryrequest (EntryId, PatientId, PatientName, PatientAddress, DateOfBirth, Sex, PregnancyStatus,
                            CivilStatus, PhysicianId, DateTimeReceived, DateTimeReleased, Specimen, CreatedByUserId,
                            FirstName, LastName, Suffix, LaboratoryCode, SerialNumber, SubmissionId)
                        VALUES (@id, @patient, 'Report Fixture', 'Address', @birth, @sex, @pregnancy, 'Single', 'MD-1',
                            @received, @released, 'Blood', @creator, 'Report', 'Fixture', '', @code, @id, @submission);
                        """, ("@id", id), ("@patient", "generated-" + id), ("@birth", birth), ("@sex", sex),
                        ("@pregnancy", pregnancy), ("@received", received), ("@released", released ? received : DBNull.Value),
                        ("@creator", staff[2]), ("@code", code), ("@submission", Guid.NewGuid().ToString()));
                    for (var index = 0; index < results.Length; index++)
                        await ExecuteAsync(connection, """
                            INSERT INTO LaboratoryRequestResult (EntryId, RowNumber, Section, Test, Result, Unit,
                                ReferenceRange, LowerLimit, UpperLimit, Description, AfbField)
                            VALUES (@id, @row, '', @test, @result, '', '', '', '', '', '');
                            """, ("@id", id), ("@row", index + 1), ("@test", results[index].Test), ("@result", results[index].Result));
                }
                await InsertEntry(10001, "LABHEMA", "2010-01-15", "Male", "", "2026-01-15 09:00:00", true,
                    ("Leukocyte count", "5.0"), ("Hemoglobin", "12.0"), ("Blood Type", "O"));
                await InsertEntry(10002, "LABIMSER", "2000-01-01", "Female", "Pregnant", "2026-01-20 09:00:00", true,
                    ("HBsAG", "REACTIVE"), ("HIV 1/2", "REACTIVE"), ("Dengue NS! Antigen", "REACTIVE"),
                    ("Dengue IgM", "NON-REACTIVE"), ("Typhidot", "REACTIVE"), ("Rapid Malaria Test", "NON-REACTIVE"),
                    ("Rapid Syphilisis Test", "REACTIVE"));
                await InsertEntry(10003, "LABMAHP", "2016-01-01", "Female", "Pregnant", "2026-02-01 09:00:00", true,
                    ("Hemoglobin", "11.0"), ("HBsAg (Hepatitis B Surface Antigen)", "NON-REACTIVE"), ("Blood Type", "A"),
                    ("Rapid Syphilis Test", "REACTIVE"), ("Random Blood Glucose", "5.0"), ("Color", "Yellow"));
                await InsertEntry(10004, "LABSTOE", "1980-01-01", "Male", "", "2026-03-01 09:00:00", true,
                    ("DIRECT FECAL SMEAR", "NONE"));
                await InsertEntry(10005, "LABCLCH", "1980-01-01", "Male", "", "2025-12-31 09:00:00", true,
                    ("Random Blood Glucose", "5.0"));
                await InsertEntry(10006, "LABCLCH", "1980-01-01", "Male", "", "2026-04-01 09:00:00", false,
                    ("Random Blood Glucose", "5.0"));
                // One unusable date must not cost the laboratory its whole annual filing, so this row is
                // skipped and reported while every other cell keeps its value.
                await InsertEntry(10007, "LABIMSER", "31st of Never", "Male", "", "2026-05-01 09:00:00", true,
                    ("HBsAG", "REACTIVE"));

                var path = Path.Combine(root, "generated-2026.xlsx");
                var skipped = await GeneratedReportService.ExportAsync(permanent, 2026, path);
                Equal(1, skipped.Count, "Unusable date row is skipped instead of aborting the year");
                Equal(10007L, skipped[0], "Skipped entry is identified by id");
                using var archive = ZipFile.OpenRead(path);
                using var template = ZipFile.OpenRead(Path.Combine(AppContext.BaseDirectory, "Assets", "GENERATED REPORTS.xlsx"));
                static byte[] Part(ZipArchive book, string name)
                {
                    using var stream = book.GetEntry(name)!.Open();
                    using var memory = new MemoryStream();
                    stream.CopyTo(memory);
                    return memory.ToArray();
                }
                Check(Part(archive, "xl/styles.xml").SequenceEqual(Part(template, "xl/styles.xml")), "Template styles are copied exactly");
                Check(Part(archive, "xl/theme/theme1.xml").SequenceEqual(Part(template, "xl/theme/theme1.xml")), "Template theme is copied exactly");
                Check(Part(archive, "xl/calcChain.xml").SequenceEqual(Part(template, "xl/calcChain.xml")), "Template formula chain is retained");
                using var sheetStream = archive.GetEntry("xl/worksheets/sheet1.xml")!.Open();
                var sheet = XDocument.Load(sheetStream);
                var cells = sheet.Descendants(Spreadsheet + "c").ToDictionary(cell => (string)cell.Attribute("r")!);
                XElement Cell(string address) => cells[address];
                string Value(string address) => Cell(address).Element(Spreadsheet + "v")!.Value;
                Equal("1", Value("C7"), "January CBC age 12-17");
                Equal("1", Value("C8"), "CBC male disaggregation");
                Equal("1", Value("C11"), "Hemoglobin from hematology");
                Equal("1", Value("E11"), "Hemoglobin from maternal panel");
                Equal("1", Value("C15"), "Blood typing from hematology");
                Equal("1", Value("E15"), "Blood typing from maternal panel");
                Equal("2", Value("AL19"), "HBsAg annual formula cached total");
                Equal("1", Value("D23"), "HBsAg repeated tested total");
                Equal("1", Value("D24"), "HBsAg reactive total");
                Equal("1", Value("D26"), "HBsAg reactive female");
                Equal("1", Value("D27"), "HBsAg reactive pregnant");
                Equal("1", Value("D41"), "HIV tested total");
                Equal("1", Value("D42"), "HIV reactive total");
                Equal("1", Value("D53"), "Dengue counted once despite two performed tests");
                Equal("1", Value("D57"), "Dengue reactive total");
                Equal("1", Value("D63"), "Typhidot tested total");
                Equal("1", Value("D64"), "Typhidot reactive total");
                Equal("1", Value("D70"), "Malaria tested total");
                Equal("0", Value("D71"), "Non-reactive malaria is not counted as reactive");
                Equal("1", Value("D28"), "Historical serology spelling contributes to syphilis tested total");
                Equal("1", Value("D33"), "Historical serology spelling contributes to reactive total");
                Equal("1", Value("D36"), "Historical serology spelling contributes to pregnant total");
                Equal("1", Value("E28"), "Maternal syphilis tested total");
                Equal("1", Value("E33"), "Maternal syphilis reactive total");
                Equal("1", Value("E36"), "Maternal syphilis reactive pregnant");
                Equal("1", Value("E46"), "Maternal urinalysis total");
                Equal("1", Value("E74"), "Maternal blood chemistry total");
                Equal("1", Value("J50"), "March fecalysis age 18-up");
                Equal("0", Value("G74"), "Other-year and unreleased chemistry entries are excluded");
                Equal("SUM(B7:AK7)", Cell("AL7").Element(Spreadsheet + "f")!.Value, "Original annual formula text");
                Equal("0", (string?)Cell("AL19").Element(Spreadsheet + "f")!.Attribute("si"), "Shared formula remains shared");
                Equal("shared", (string?)Cell("AL19").Element(Spreadsheet + "f")!.Attribute("t"), "Shared formula type remains intact");
                var audited = await RowsAsync(connection, "SELECT Details FROM ActivityLog WHERE Action = 'GeneratedReportExported' ORDER BY Id;");
                Check(audited[^1]["Details"]!.Contains("1 entries skipped for an invalid birth"), "Skipped entry is named in the audit trail");
                Equal(1L, await AuditCountAsync(connection, permanent, "GeneratedReportExported"), "Generated report success audit");
                await RejectAsync(() => GeneratedReportService.ExportAsync(permanent, 2026, path), typeof(IOException), "already exists");
                Equal(1L, await AuditCountAsync(connection, permanent, "GeneratedReportExported"), "No duplicate audit for rejected overwrite");
            });

            await runner.RunAsync("Backup: complete laboratory XLSX preserves every table, deleted attribution and chunked signature", async () =>
            {
                var path = Path.Combine(root, "laboratory.xlsx");
                var beforeActivity = await RowsAsync(connection, "SELECT * FROM ActivityLog WHERE EntryId IS NOT NULL ORDER BY Id;");
                await BackupService.ExportLaboratoryAsync(vendor, path);
                var book = ReadWorkbook(path);
                EqualNames(["LaboratoryRequests", "LaboratoryResults", "Signatories", "SignatureData", "LaboratoryRequestSerial", "LaboratoryActivity"], book.Keys, "Laboratory sheet names");
                Check(book["LaboratoryRequests"].Count > 200 && book["LaboratoryResults"].Count > 200, "Exports must not use the 200-row listing.");
                CompareRows(await RowsAsync(connection, "SELECT * FROM laboratoryrequest ORDER BY EntryId;"), book["LaboratoryRequests"]);
                CompareRows(await RowsAsync(connection, "SELECT * FROM LaboratoryRequestResult ORDER BY EntryId, RowNumber;"), book["LaboratoryResults"]);
                CompareRows(await RowsAsync(connection, "SELECT * FROM LaboratoryRequestSerial ORDER BY LaboratoryCode, CreatedByUserId;"), book["LaboratoryRequestSerial"]);
                CompareRows(beforeActivity, book["LaboratoryActivity"]);
                var request = book["LaboratoryRequests"].Single(row => row["EntryId"] == PreciseNumber);
                Equal(PreciseNumber, request["SerialNumber"], "Integer precision beyond Excel's numeric precision");
                Equal("Historical 雪 Technologist", request["CreatedByName"], "Deleted creator name fallback");
                Equal("00007654", request["CreatedByPrcLicenseNumber"], "Deleted creator license fallback");
                Equal("2026-10-22 12:34:56.1234567", request["DateTimeReceived"], "Timestamp precision");
                Check(book["LaboratoryActivity"].Any(row => row["EntryId"] == "999999" && row["ActorUserId"] == creator.ToString(CultureInfo.InvariantCulture)), "Activity of deleted actors and deleted entries survives.");
                Equal(3, book["Signatories"].Count, "All saved signatories");
                var examiner = book["Signatories"].Single(row => row["Role"] == "Examiner");
                Equal("=Saved signed name 雪", examiner["Name"], "Saved signatory name, not today's account name");
                Equal(creator.ToString(CultureInfo.InvariantCulture), examiner["UserId"], "Deleted signatory user ID");
                Equal("00007654", examiner["PrcLicenseNumber"], "Deleted signatory license");
                Equal("Historical 雪 Technologist", examiner["LinkedUserName"], "Deleted signatory attribution");
                Equal("204800", examiner["SignatureByteLength"], "Signature metadata");
                Equal("10", examiner["SignatureChunkCount"], "Signature chunk metadata");
                var chunks = book["SignatureData"];
                Equal(10, chunks.Count, "Maximum-sized signature chunk count");
                Check(chunks.Select(row => row["ChunkNumber"]).SequenceEqual(Enumerable.Range(1, 10).Select(index => index.ToString(CultureInfo.InvariantCulture))), "Chunks use deterministic one-based ordering.");
                Check(chunks.All(row => row["EntryId"] == PreciseNumber && row["Role"] == "Examiner" && row["Base64"]!.Length <= 30000), "Chunk identity and cell size");
                Check(signature.SequenceEqual(Convert.FromBase64String(string.Concat(chunks.Select(row => row["Base64"])))), "Signature bytes round-trip losslessly.");
                var empty = book["Signatories"].Single(row => row["Role"] == "Verifier");
                var absent = book["Signatories"].Single(row => row["Role"] == "Pathologist");
                Equal("0", empty["SignatureIsNull"], "Empty BLOB remains distinct from NULL");
                Equal("0", empty["SignatureByteLength"], "Empty BLOB length");
                Equal("1", absent["SignatureIsNull"], "NULL signature metadata");
                Equal<string?>(null, absent["SignatureByteLength"], "NULL signature length");
                Equal(1L, await AuditCountAsync(connection, vendor, "LaboratoryDataExported"), "Laboratory success audit");
                CheckNoSecrets(path);
            });

            await runner.RunAsync("Backup: all users, roles, full activity and deleted attribution export without any credentials", async () =>
            {
                var path = Path.Combine(root, "users.XLSX");
                var activity = await RowsAsync(connection, "SELECT * FROM ActivityLog ORDER BY Id;");
                await BackupService.ExportUsersAsync(vendor, path);
                var book = ReadWorkbook(path);
                EqualNames(["Users", "Roles", "ActivityLog", "DeletedUserAttribution"], book.Keys, "User workbook sheets");
                Check(book["Users"].Count > 200 && book["ActivityLog"].Count > 200, "Every account/activity is exported.");
                var users = await RowsAsync(connection, "SELECT * FROM Users ORDER BY Id;");
                foreach (var row in users) row.Remove("PasswordHash");
                CompareRows(users, book["Users"]);
                EqualNames(users[0].Keys.Append("RoleName"), book["Users"][0].Keys, "Only noncredential user columns and role name");
                Check(book["Users"].Any(row => row["AccountStatus"] == "Pending") && book["Users"].Any(row => row["AccountStatus"] == "Inactive"), "Includes all account statuses.");
                Check(book["Users"].Any(row => row["RoleName"] == AccountRoles.Superuser), "Role display name included.");
                CompareRows(await RowsAsync(connection, "SELECT * FROM Roles ORDER BY RoleId;"), book["Roles"]);
                CompareRows(activity, book["ActivityLog"]);
                CompareRows(await RowsAsync(connection, "SELECT * FROM DeletedUserAttribution ORDER BY UserId;"), book["DeletedUserAttribution"]);
                Check(book["ActivityLog"].Any(row => row["Id"] == PreciseNumber), "Activity ID retains all 16 digits.");
                Check(book["ActivityLog"].Any(row => row["ActorUserId"] is null), "Includes system activity.");
                Equal(1L, await AuditCountAsync(connection, vendor, "UserDataExported"), "Vendor success audit");
                CheckNoSecrets(path);
            });

            await runner.RunAsync("Backup: formula-like values, Unicode, literal escapes, controls and cell boundary round-trip", async () =>
            {
                var longText = new string('界', 32767);
                await ExecuteAsync(connection, "UPDATE laboratoryrequest SET Specimen = @text WHERE EntryId = 1;", ("@text", longText));
                try
                {
                    var path = Path.Combine(root, "literal-cells.xlsx");
                    await BackupService.ExportLaboratoryAsync(vendor, path);
                    var book = ReadWorkbook(path);
                    Equal(longText, book["LaboratoryRequests"].Single(row => row["EntryId"] == "1")["Specimen"], "32,767-character boundary");
                    Equal(UnicodeText, book["LaboratoryRequests"][0]["PatientName"], "Unicode and formula-looking string");
                    var result = book["LaboratoryResults"][0];
                    Equal("=1+1", result["Test"], "Equals formula remains text");
                    Equal("+SUM(1,2)", result["Result"], "Plus formula remains text");
                    Equal("-2+3", result["Unit"], "Minus formula remains text");
                    Equal("@SUM(A1:A2)", result["ReferenceRange"], "At-sign formula remains text");
                    Equal("  _x0041_x0042_ _x005F_ & <xml> \u0001\r\n雪  ", result["Description"], "Whitespace, XML and SpreadsheetML escapes");
                }
                finally { await ExecuteAsync(connection, "UPDATE laboratoryrequest SET Specimen = 'Blood' WHERE EntryId = 1;"); }
            });

            await runner.RunAsync("Backup: oversized cells fail clearly without output, leftovers or success audit", async () =>
            {
                var before = Directory.GetFileSystemEntries(root).Order().ToArray();
                var audits = await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;");
                await ExecuteAsync(connection, "UPDATE laboratoryrequest SET Specimen = @text WHERE EntryId = 1;", ("@text", new string('X', 32768)));
                try
                {
                    await RejectAsync(() => BackupService.ExportLaboratoryAsync(vendor, Path.Combine(root, "oversize.xlsx")), typeof(InvalidOperationException), "32,767");
                    EqualNames(before, Directory.GetFileSystemEntries(root), "No incomplete destination or own temporary file");
                    Equal(audits, await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"), "No audit for oversized cell");
                }
                finally { await ExecuteAsync(connection, "UPDATE laboratoryrequest SET Specimen = 'Blood' WHERE EntryId = 1;"); }
            });

            await runner.RunAsync("Backup: Excel row limit fails prepublication rather than silently truncating", async () =>
            {
                // A disposable view supplies 1,048,576 activity rows without a 100MB fixture file.
                // The real activity table is restored in finally; no schema/source file is changed.
                await ExecuteAsync(connection, """
                    ALTER TABLE ActivityLog RENAME TO BackupActivityFixture;
                    CREATE VIEW ActivityLog AS
                    WITH RECURSIVE rows(Id) AS (SELECT 1 UNION ALL SELECT Id + 1 FROM rows WHERE Id < 1048576)
                    SELECT Id, NULL AS ActorUserId, '' AS ActorUsername, 'Fixture' AS Action,
                        NULL AS TargetUserId, NULL AS EntryId, '' AS Details, '2026-01-01' AS CreatedAt FROM rows;
                    """);
                var before = Directory.GetFileSystemEntries(root);
                try
                {
                    await RejectAsync(() => BackupService.ExportUsersAsync(vendor, Path.Combine(root, "too-many-rows.xlsx")), typeof(InvalidOperationException), "row limit");
                    EqualNames(before, Directory.GetFileSystemEntries(root), "Row-limit failure leaves no destination or temporary file");
                }
                finally
                {
                    await ExecuteAsync(connection, "DROP VIEW ActivityLog; ALTER TABLE BackupActivityFixture RENAME TO ActivityLog;");
                }
                var limit = typeof(BackupService).GetMethod("ValidateRowCount", BindingFlags.NonPublic | BindingFlags.Static)!;
                limit.Invoke(null, ["Boundary", 1_048_575L]);
            });

            await runner.RunAsync("Backup: existing destinations and invalid paths are untouched", async () =>
            {
                var existing = Path.Combine(root, "existing.xlsx");
                await File.WriteAllTextAsync(existing, "existing destination sentinel");
                var before = Directory.GetFileSystemEntries(root);
                foreach (var export in new Func<int, string, Task>[] { BackupService.ExportUsersAsync, BackupService.ExportLaboratoryAsync })
                {
                    await RejectAsync(() => export(vendor, existing), typeof(IOException), "already exists");
                    await RejectAsync(() => export(vendor, Path.Combine(root, "wrong.csv")), typeof(ArgumentException), ".xlsx");
                    await RejectAsync(() => export(vendor, Path.Combine(root, "missing", "data.xlsx")), typeof(DirectoryNotFoundException), "already exist");
                }
                await RejectAsync(() => BackupService.CopySetupFilesAsync(vendor, Path.Combine(root, "missing")), typeof(DirectoryNotFoundException), "already exist");
                Equal("existing destination sentinel", await File.ReadAllTextAsync(existing), "Existing bytes preserved");
                EqualNames(before, Directory.GetFileSystemEntries(root), "Rejected paths do not create directories or files");
            });

            await runner.RunAsync("Backup: setup copy uses the expected relative layout and no live database or key", async () =>
            {
                var source = Path.Combine(AppContext.BaseDirectory, "Database", "SetupDatabase.ps1");
                Check(File.Exists(source), "The test output must deploy Database/SetupDatabase.ps1 (main project owner adds the copy include).");
                var original = await File.ReadAllBytesAsync(source);
                var keyPath = Path.Combine(configured!, "database-key.bin");
                var key = await File.ReadAllBytesAsync(keyPath);
                var first = await BackupService.CopySetupFilesAsync(vendor, root);
                var second = await BackupService.CopySetupFilesAsync(vendor, root);
                Check(first != second && Path.GetDirectoryName(first) == root && Path.GetDirectoryName(second) == root, "Each copy uses a unique child folder.");
                foreach (var directory in new[] { first, second })
                {
                    EqualNames(["appsettings.json", "Database/SetupDatabase.ps1"], Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
                        .Select(file => Path.GetRelativePath(directory, file).Replace('\\', '/')), "Only approved setup files");
                    var copiedScript = await File.ReadAllBytesAsync(Path.Combine(directory, "Database", "SetupDatabase.ps1"));
                    Check(original.SequenceEqual(copiedScript), "Script is copied losslessly, never moved or executed.");
                    using var config = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "appsettings.json")));
                    var database = config.RootElement.GetProperty("Database");
                    Equal("%LOCALAPPDATA%/MRHUMedLIS", database.GetProperty("Directory").GetString(), "Portable database directory");
                    Equal("database-key.bin", database.GetProperty("KeyFile").GetString(), "Required key filename, not key contents");
                    foreach (var name in new[] { "Default", "LaboratoryEntry" })
                    {
                        var settings = new SqliteConnectionStringBuilder(config.RootElement.GetProperty("ConnectionStrings").GetProperty(name).GetString());
                        Equal("", settings.Password, "No connection password");
                        Equal("MRHUMedLIS.db", settings.DataSource, "Safe database filename");
                    }
                    Check(Encoding.UTF8.GetString(original).Contains("../appsettings.json", StringComparison.Ordinal), "Script's relative configuration path resolves inside its exported folder.");
                }
                var remainingScript = await File.ReadAllBytesAsync(source);
                var remainingKey = await File.ReadAllBytesAsync(keyPath);
                Check(original.SequenceEqual(remainingScript), "Deployed script remains intact");
                Check(key.SequenceEqual(remainingKey), "Protected active key stays intact and is not moved");
                Check(File.Exists(new SqliteConnectionStringBuilder(connection.ConnectionString).DataSource), "Active database was not moved");
                Equal(2L, await AuditCountAsync(connection, vendor, "SetupFilesExported"), "One audit per setup copy");
            });

            await runner.RunAsync("Backup: audit insertion failure removes only newly published output and rolls back", async () =>
            {
                var before = Directory.GetFileSystemEntries(root);
                var audits = await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;");
                await ExecuteAsync(connection, """
                    CREATE TRIGGER BackupRejectAudit BEFORE INSERT ON ActivityLog
                    WHEN NEW.Action IN ('LaboratoryDataExported', 'UserDataExported', 'SetupFilesExported')
                    BEGIN SELECT RAISE(ABORT, 'backup audit fixture rejection'); END;
                    """);
                try
                {
                    await RejectAsync(() => BackupService.ExportUsersAsync(vendor, Path.Combine(root, "failed-audit-users.xlsx")), typeof(SqliteException), "backup audit fixture rejection");
                    await RejectAsync(() => BackupService.ExportLaboratoryAsync(vendor, Path.Combine(root, "failed-audit-lab.xlsx")), typeof(SqliteException), "backup audit fixture rejection");
                    await RejectAsync(() => BackupService.CopySetupFilesAsync(vendor, root), typeof(SqliteException), "backup audit fixture rejection");
                    EqualNames(before, Directory.GetFileSystemEntries(root), "Audit failure removes newly published files/folders only");
                    Equal(audits, await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"), "Audit insert is rolled back");
                }
                finally { await ExecuteAsync(connection, "DROP TRIGGER BackupRejectAudit;"); }
            });

            await runner.RunAsync("Backup: commit failure removes published output and rolls back audit", async () =>
            {
                var before = Directory.GetFileSystemEntries(root);
                var audits = await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;");
                await ExecuteAsync(connection, """
                    CREATE TABLE BackupCommitParent (Id INTEGER PRIMARY KEY);
                    CREATE TABLE BackupCommitChild (Id INTEGER REFERENCES BackupCommitParent(Id) DEFERRABLE INITIALLY DEFERRED);
                    CREATE TRIGGER BackupRejectCommit AFTER INSERT ON ActivityLog
                    WHEN NEW.Action IN ('LaboratoryDataExported', 'UserDataExported', 'SetupFilesExported')
                    BEGIN INSERT INTO BackupCommitChild VALUES (1); END;
                    """);
                try
                {
                    await RejectAsync(() => BackupService.ExportUsersAsync(vendor, Path.Combine(root, "failed-commit-users.xlsx")), typeof(SqliteException), "FOREIGN KEY");
                    await RejectAsync(() => BackupService.ExportLaboratoryAsync(vendor, Path.Combine(root, "failed-commit-lab.xlsx")), typeof(SqliteException), "FOREIGN KEY");
                    await RejectAsync(() => BackupService.CopySetupFilesAsync(vendor, root), typeof(SqliteException), "FOREIGN KEY");
                    EqualNames(before, Directory.GetFileSystemEntries(root), "Commit failure removes only its newly created outputs");
                    Equal(audits, await ScalarAsync(connection, "SELECT COUNT(*) FROM ActivityLog;"), "Failed commit's audit was not recorded");
                    Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM BackupCommitChild;"), "Deferred constraint fixture insert rolled back");
                }
                finally { await ExecuteAsync(connection, "DROP TRIGGER BackupRejectCommit; DROP TABLE BackupCommitChild; DROP TABLE BackupCommitParent;"); }
            });
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task SeedLaboratoryAsync(SqliteConnection connection, int creator, int verifier, byte[] signature)
    {
        using var transaction = connection.BeginTransaction();
        using var command = new SqliteCommand("""
            INSERT INTO laboratoryrequest (EntryId, PatientId, PatientName, PatientAddress, DateOfBirth, Sex, CivilStatus,
                PhysicianId, DateTimeReceived, DateTimeReleased, Specimen, CreatedByUserId, FirstName, MiddleName, LastName,
                Suffix, LaboratoryCode, SerialNumber, SubmissionId, PayloadHash)
            VALUES (@id, @patient, @name, 'Address 雪', '2000-01-02', 'Female', 'Single', '=doctor',
                '2026-10-22 12:34:56.1234567', NULL, 'Blood', @creator, 'José', '雪', 'Fixture', 'Jr.',
                'LABHEMA', @id, @submission, @payload);
            INSERT INTO LaboratoryRequestResult (EntryId, RowNumber, Section, Test, Result, Unit, ReferenceRange,
                LowerLimit, UpperLimit, Description, AfbField)
            VALUES (@id, 1, 'Section', '=1+1', '+SUM(1,2)', '-2+3', '@SUM(A1:A2)', '0.000000000000000001',
                '999999999999999.999', @description, '=AFB'),
                (@id, 9, '', 'Second row', '000000000000001.234567890', '', '', '', '', '', '');
            INSERT INTO ActivityLog (ActorUserId, ActorUsername, Action, TargetUserId, EntryId, Details)
            VALUES (@creator, 'historical_deleted_username', 'LaboratoryFixture', @verifier, @id, @name);
            """, connection, transaction);
        command.Parameters.Add("@id", SqliteType.Integer);
        command.Parameters.Add("@patient", SqliteType.Text);
        command.Parameters.Add("@name", SqliteType.Text).Value = UnicodeText;
        command.Parameters.Add("@creator", SqliteType.Integer).Value = creator;
        command.Parameters.Add("@verifier", SqliteType.Integer).Value = verifier;
        command.Parameters.Add("@submission", SqliteType.Text);
        command.Parameters.Add("@payload", SqliteType.Text).Value = new string('A', 64);
        command.Parameters.Add("@description", SqliteType.Text).Value = "  _x0041_x0042_ _x005F_ & <xml> \u0001\r\n雪  ";
        for (var index = 1; index <= 205; index++)
        {
            command.Parameters["@id"].Value = index == 205 ? long.Parse(PreciseNumber, CultureInfo.InvariantCulture) : index;
            command.Parameters["@patient"].Value = "fixture-" + index;
            command.Parameters["@submission"].Value = Guid.NewGuid().ToString();
            await command.ExecuteNonQueryAsync();
        }
        command.Parameters.Clear();
        command.CommandText = """
            INSERT INTO LaboratoryRequestSerial (LaboratoryCode, CreatedByUserId, LastSerial) VALUES ('LABHEMA', @creator, @id)
            ON CONFLICT (LaboratoryCode, CreatedByUserId) DO UPDATE SET LastSerial = excluded.LastSerial;
            INSERT INTO LaboratoryRequestSignatory (EntryId, Role, Name, Signature, UpdatedByUserId, UserId)
            VALUES (@id, 'Examiner', '=Saved signed name 雪', @signature, @verifier, @creator),
                   (@id, 'Verifier', 'Empty signature', X'', @verifier, @verifier),
                   (@id, 'Pathologist', 'Saved pathologist', NULL, @verifier, NULL);
            INSERT INTO ActivityLog (Id, ActorUserId, ActorUsername, Action, TargetUserId, EntryId, Details, CreatedAt)
            VALUES (@id, @creator, 'historical_deleted_username', 'DeletedEntryFixture', @creator, 999999,
                '=historical details', '2026-10-22 15:16:17.1234567');
            INSERT INTO ActivityLog (ActorUserId, ActorUsername, Action, Details) VALUES (NULL, '', 'SystemFixture', '+system');
            """;
        command.Parameters.Add("@id", SqliteType.Integer).Value = long.Parse(PreciseNumber, CultureInfo.InvariantCulture);
        command.Parameters.Add("@creator", SqliteType.Integer).Value = creator;
        command.Parameters.Add("@verifier", SqliteType.Integer).Value = verifier;
        command.Parameters.Add("@signature", SqliteType.Blob).Value = signature;
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    private static async Task<int> UserAsync(SqliteConnection connection, string username, string role, string status = "Active")
    {
        using var command = new SqliteCommand("""
            INSERT INTO Users (Username, FirstName, MiddleName, LastName, EmailAddress, PasswordHash, RoleId, AccountStatus, PrcLicenseNumber)
            SELECT @username, @name, '雪', 'Fixture', @email, @hash, RoleId, @status, '00012345'
            FROM Roles WHERE RoleName = @role RETURNING Id;
            """, connection);
        command.Parameters.AddWithValue("@username", username);
        command.Parameters.AddWithValue("@name", UnicodeText);
        command.Parameters.AddWithValue("@email", username + "@example.invalid");
        command.Parameters.AddWithValue("@hash", PasswordSentinel);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@role", role);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static Dictionary<string, List<Dictionary<string, string?>>> ReadWorkbook(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var documents = archive.Entries.ToDictionary(entry => entry.FullName, entry =>
        {
            using var stream = entry.Open();
            return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
        });
        Check(!documents.ContainsKey("xl/sharedStrings.xml"), "Writer must stream inline strings, not build a shared-string table.");
        foreach (var document in documents.Values)
            Check(!document.Descendants(Spreadsheet + "f").Any(), "Arbitrary data never creates a formula element.");
        var contentTypes = documents["[Content_Types].xml"];
        var overrides = contentTypes.Root!.Elements().Where(element => element.Name.LocalName == "Override")
            .ToDictionary(element => (string)element.Attribute("PartName")!, element => (string)element.Attribute("ContentType")!);
        Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml", overrides["/xl/workbook.xml"], "Workbook content type");
        var rootRelationship = documents["_rels/.rels"].Root!.Element(Relationships + "Relationship")!;
        Equal("xl/workbook.xml", (string?)rootRelationship.Attribute("Target"), "Root workbook relationship");
        var links = documents["xl/_rels/workbook.xml.rels"].Root!.Elements(Relationships + "Relationship")
            .ToDictionary(element => (string)element.Attribute("Id")!, element => (string)element.Attribute("Target")!);
        var result = new Dictionary<string, List<Dictionary<string, string?>>>();
        foreach (var sheet in documents["xl/workbook.xml"].Descendants(Spreadsheet + "sheet"))
        {
            var part = "xl/" + links[(string)sheet.Attribute(OfficeRelationships + "id")!];
            Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml", overrides["/" + part], "Worksheet content type");
            var xml = documents[part];
            Equal("frozen", (string?)xml.Descendants(Spreadsheet + "pane").Single().Attribute("state"), "Frozen header");
            Check(xml.Descendants(Spreadsheet + "autoFilter").Any(), "Worksheet filter present.");
            var rows = xml.Descendants(Spreadsheet + "row").ToList();
            Check(rows.Count is > 0 and <= 1_048_576, "Header and legal Excel row count.");
            string? Cell(XElement cell)
            {
                var value = cell.Element(Spreadsheet + "is")?.Element(Spreadsheet + "t");
                if (value is null) return null;
                Equal("inlineStr", (string?)cell.Attribute("t"), "Every arbitrary value (including numbers) is literal text");
                var decoded = Regex.Replace(value.Value, "_x([0-9a-fA-F]{4})_", match =>
                    ((char)int.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());
                Check(decoded.Length <= 32767, "Excel cell limit is respected.");
                return decoded;
            }
            var headers = rows[0].Elements(Spreadsheet + "c").Select(cell => Cell(cell)!).ToArray();
            Check(headers.Length > 0 && headers.Distinct().Count() == headers.Length, "Unique headers.");
            var values = rows.Skip(1).Select(row =>
            {
                var cells = row.Elements(Spreadsheet + "c").ToArray();
                Equal(headers.Length, cells.Length, "Complete row includes empty/null cells");
                return headers.Select((header, index) => (header, value: Cell(cells[index]))).ToDictionary(pair => pair.header, pair => pair.value);
            }).ToList();
            result.Add((string)sheet.Attribute("name")!, values);
        }
        return result;
    }

    private static void CheckNoSecrets(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            var xml = reader.ReadToEnd();
            foreach (var secret in new[] { "PasswordHash", "CodeHash", "PasswordResetRequests", PasswordSentinel,
                         Encoding.ASCII.GetString(ResetSentinel), Convert.ToHexString(ResetSentinel), Convert.ToBase64String(ResetSentinel),
                         new SqliteConnectionStringBuilder(AppConfig.ConnectionString).Password })
                Check(!xml.Contains(secret, StringComparison.Ordinal), "Credential field/value must never appear in exported XML.");
        }
    }

    private static void CompareRows(List<Dictionary<string, string?>> expected, List<Dictionary<string, string?>> actual)
    {
        Equal(expected.Count, actual.Count, "Full table row count");
        for (var row = 0; row < expected.Count; row++)
            foreach (var (column, value) in expected[row])
            {
                Check(actual[row].TryGetValue(column, out var found), "Missing stored field " + column);
                Equal(value, found, "Stored value " + column + " at row " + row);
            }
    }

    private static async Task<List<Dictionary<string, string?>>> RowsAsync(SqliteConnection connection, string sql)
    {
        using var command = new SqliteCommand(sql, connection);
        using var reader = await command.ExecuteReaderAsync();
        var rows = new List<Dictionary<string, string?>>();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, string?>();
            for (var index = 0; index < reader.FieldCount; index++)
                row.Add(reader.GetName(index), reader.IsDBNull(index) ? null : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture));
            rows.Add(row);
        }
        return rows;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, params (string Name, object Value)[] values)
    {
        using var command = new SqliteCommand(sql, connection);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        using var command = new SqliteCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<long> AuditCountAsync(SqliteConnection connection, int actorId, string action)
    {
        using var command = new SqliteCommand("SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId = @actor AND Action = @action;", connection);
        command.Parameters.AddWithValue("@actor", actorId);
        command.Parameters.AddWithValue("@action", action);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task RejectAsync(Func<Task> operation, Type type, string message)
    {
        try { await operation(); }
        catch (Exception error)
        {
            Check(type.IsInstanceOfType(error), $"Expected {type.Name}, got {error.GetType().Name}: {error.Message}");
            Check(error.Message.Contains(message, StringComparison.OrdinalIgnoreCase), "Failure must clearly explain " + message + ": " + error.Message);
            return;
        }
        throw new TestFailure("Operation should have failed without publishing output.");
    }

    private static void EqualNames(IEnumerable<string> expected, IEnumerable<string> actual, string message) =>
        Check(expected.Order(StringComparer.Ordinal).SequenceEqual(actual.Order(StringComparer.Ordinal)), message);
    private static void Equal<T>(T expected, T actual, string message) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), message + " does not match.");
    private static void Check(bool condition, string message) { if (!condition) throw new TestFailure(message); }
}
