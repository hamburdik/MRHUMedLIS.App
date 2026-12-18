using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

internal static class SqliteMigrationTests
{
    public static async Task<int> RunAsync()
    {
        var runner = new TestRunner();
        await runner.RunAsync("SQLite: both schemas execute together and seed an active database administrator", async () =>
        {
            using var connection = new SqliteConnection("Data Source=:memory:;Password=migration-test-key;Foreign Keys=True");
            await connection.OpenAsync();
            foreach (var file in new[] { "UserDatabase.sql", "LaboratoryEntryDatabase.sql" })
            {
                var path = Path.Combine(AppContext.BaseDirectory, "Database", file);
                using var schema = connection.CreateCommand();
                schema.CommandText = await File.ReadAllTextAsync(path);
                await schema.ExecuteNonQueryAsync();
            }
            AssertRetentionSchema(connection);
            AssertVersion5Columns(connection);
            AssertVersion5Constraints(connection);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT u.AccountStatus, r.RoleName, u.PasswordHash FROM Users u JOIN Roles r ON r.RoleId=u.RoleId WHERE u.Username='mrhu_db';";
            using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync() || reader.GetString(0) != "Active" || reader.GetString(1) != AccountRoles.Administrator
                || !reader.GetString(2).StartsWith("$2a$12$", StringComparison.Ordinal))
                throw new TestFailure("The requested account must be active, use the administrator role, and store a BCrypt hash.");
        });
        var directory = Path.Combine(Path.GetTempPath(), "MRHUCipher_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "encrypted.db");
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var settings = new SqliteConnectionStringBuilder { DataSource = path, Password = password, ForeignKeys = true, Pooling = false };
        try
        {
            await runner.RunAsync("Encryption: initialized database has no plaintext SQLite header and remains readable with its key", () =>
            {
                SqliteDatabase.Initialize(settings.ConnectionString);
                SqliteDatabase.Initialize(settings.ConnectionString);
                if (File.ReadAllBytes(path).AsSpan(0, 16).SequenceEqual(Encoding.ASCII.GetBytes("SQLite format 3\0")))
                    throw new TestFailure("Database was created without encryption.");
                using var connection = new SqliteConnection(settings.ConnectionString);
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA integrity_check;";
                if (!Equals(command.ExecuteScalar(), "ok")) throw new TestFailure("Database integrity failed.");
                command.CommandText = "PRAGMA foreign_key_check;";
                using var reader = command.ExecuteReader();
                if (reader.Read()) throw new TestFailure("Database contains broken foreign keys.");
            });
            await runner.RunAsync("Migration: fresh encrypted database starts at version 5 and enforces pregnancy and archive defaults", () =>
            {
                using var connection = new SqliteConnection(settings.ConnectionString);
                connection.Open();
                AssertVersion5Schema(connection);
                AssertScalar(connection, "SELECT COUNT(*) FROM Users WHERE PrcLicenseNumber <> '';", 0);
                AssertScalar(connection, "SELECT COUNT(*) FROM pragma_table_info('LaboratoryRequestSignatory') WHERE name='UserId' AND [notnull]=0;", 1);
                AssertCategoryConstraints(connection);
            });
            await runner.RunAsync("Migration: version 1 upgrades preserve accounts and signatory snapshots, defaults and constraints", () =>
                UpgradeVersion1Async(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, "version1.db") }.ConnectionString));
            await runner.RunAsync("Migration: version 2 preserves all rows, indexes, triggers, serials and deleted-ID high-water mark", () =>
                UpgradeVersion2Async(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, "version2.db") }.ConnectionString));
            await runner.RunAsync("Migration: version 3 preserves signatures, custom schema objects and sequences without rebuilding categories", () =>
                UpgradeVersion3Async(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, "version3.db") }.ConnectionString));
            await runner.RunAsync("Migration: version 4 adds only pregnancy and archive role columns, preserving all data and dependencies", () =>
                UpgradeVersion4Async(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, "version4.db") }.ConnectionString));
            await runner.RunAsync("Migration: patient text and version 7 suffixes normalize once with uppercase III", () =>
                PatientTextNormalizationAsync(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, "proper-case.db") }.ConnectionString));
            await runner.RunAsync("Migration: a migrated database without the signatory suggestions index is repaired once", () =>
                SignatoryChoicesIndexRepairAsync(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, "signatory-index.db") }.ConnectionString));
            foreach (var invalidForeignKey in new[] { false, true })
                await runner.RunAsync($"Migration: version 4 {(invalidForeignKey ? "foreign-key validation" : "second ALTER")} failure rolls back both new columns", () =>
                    FailedVersion4UpgradeAsync(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, $"failed-v4-{invalidForeignKey}.db") }.ConnectionString, invalidForeignKey));
            foreach (var version in new[] { 1, 2, 3 })
                await runner.RunAsync($"Migration: version {version} preserves cross-table triggers, nested views and INSTEAD OF triggers", () =>
                    UpgradeDependenciesAsync(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, $"dependencies-v{version}.db") }.ConnectionString, version));
            await runner.RunAsync("Migration: future versions remain completely untouched", () =>
                FutureVersionAsync(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, "future.db") }.ConnectionString));
            await runner.RunAsync("Migration: dependency restoration failure rolls back the complete schema and data", () =>
                FailedDependencyRestoreAsync(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, "failed-dependencies.db") }.ConnectionString));
            await runner.RunAsync("Migration: version 3 signatory-copy failure rolls back archive/settings schema and data", () =>
                FailedSignatoryRebuildAsync(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, "failed-signatory.db") }.ConnectionString));
            await runner.RunAsync("Migration: failure adding signatory link rolls back account column and schema version", () =>
                FailedUpgradeAsync(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, "failed-upgrade.db") }.ConnectionString));
            await runner.RunAsync("Migration: version 2 table-copy failure rolls back all schema and data changes", () =>
                FailedRebuildAsync(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, "failed-copy.db") }.ConnectionString, 2, invalidSerial: true));
            foreach (var version in new[] { 1, 2, 3 })
                await runner.RunAsync($"Migration: version {version} foreign-key validation failure rolls back the completed rebuild", () =>
                    FailedRebuildAsync(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, $"failed-fk-v{version}.db") }.ConnectionString, version, invalidSerial: false));
            await runner.RunAsync("Migration: simultaneous initializers upgrade once under the writer lock", () =>
                ConcurrentUpgradeAsync(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, "concurrent.db") }.ConnectionString));
            await runner.RunAsync("Migration: empty request table retains its deleted-ID AUTOINCREMENT sequence", () =>
                EmptyRequestUpgradeAsync(new SqliteConnectionStringBuilder(settings.ConnectionString) { DataSource = Path.Combine(directory, "empty.db") }.ConnectionString));
            foreach (var foreignKeys in new[] { 0, 1 })
                foreach (var fail in new[] { false, true })
                    await runner.RunAsync($"Migration: pooled foreign_keys={foreignKeys} is restored after {(fail ? "rollback" : "commit")}", () =>
                        ForeignKeySettingAsync(new SqliteConnectionStringBuilder(settings.ConnectionString)
                        {
                            DataSource = Path.Combine(directory, $"pooled-fk-{foreignKeys}-{fail}.db"), Pooling = true, ForeignKeys = null
                        }.ConnectionString, foreignKeys, fail));
            foreach (var key in new[] { "", "incorrect-key" })
                await runner.RunAsync("Encryption: missing or incorrect password cannot read database tables", () =>
                {
                    var wrong = new SqliteConnectionStringBuilder(settings.ConnectionString) { Password = key, Mode = SqliteOpenMode.ReadOnly };
                    try
                    {
                        using var connection = new SqliteConnection(wrong.ConnectionString);
                        connection.Open();
                        using var command = connection.CreateCommand();
                        command.CommandText = "SELECT COUNT(*) FROM Users;";
                        command.ExecuteScalar();
                    }
                    catch (SqliteException error) when (error.SqliteErrorCode == 26) { return; }
                    throw new TestFailure("Database was readable without the correct encryption key.");
                });
            await runner.RunAsync("Migration: patient ids issued under the old laboratory prefix are renumbered", () =>
            {
                var legacy = new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(directory, "legacy-prefix.db"), Password = password,
                    ForeignKeys = true, Pooling = false,
                };
                CreateLegacyFixtureAsync(legacy.ConnectionString, 9).GetAwaiter().GetResult();
                using var connection = new SqliteConnection(legacy.ConnectionString);
                connection.Open();
                using (var seed = connection.CreateCommand())
                {
                    seed.CommandText = "UPDATE laboratoryrequest SET PatientId = 'MSHC-LABCLCH-00023-00003' WHERE EntryId = 321;";
                    seed.ExecuteNonQuery();
                }
                SqliteDatabase.Initialize(legacy.ConnectionString);
                AssertScalar(connection, "SELECT COUNT(*) FROM laboratoryrequest WHERE substr(PatientId, 1, 5) = 'MSHC-';", 0);
                AssertScalar(connection, "SELECT COUNT(*) FROM laboratoryrequest WHERE EntryId = 321 AND PatientId = 'MRHU-LABCLCH-00023-00003';", 1);
                AssertScalar(connection, "PRAGMA user_version;", 10);
            });
            await runner.RunAsync("DB Browser: installed SQLCipher engine opens the app database with SQLCipher 4 defaults", () =>
                CheckDbBrowserCompatibility(path, password));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, recursive: true); }
        Console.WriteLine($"SQLite migration: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
    }

    private static readonly string[] OriginalCodes =
        ["LABCLCH", "LABIMSER", "LABMAHP", "LABCODP", "LABHEMA", "LABASSS", "LABSTOE", "LABURIA"];
    private const long LegacySequence = 9_000_000_000;

    private static async Task CreateLegacyFixtureAsync(string connectionString, int version = 1)
    {
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        foreach (var file in new[] { "UserDatabase.sql", "LaboratoryEntryDatabase.sql" })
        {
            var schema = (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Database", file))).Replace("\r\n", "\n");
            // Execute actual pre-v5 definitions, not current tables with a downgraded version stamp.
            schema = schema.Replace("    PregnancyStatus TEXT NOT NULL DEFAULT '' CHECK (PregnancyStatus IN ('', 'Pregnant', 'Not pregnant', 'Unknown') AND (PregnancyStatus = '' OR Sex = 'Female')),\n", "")
                .Replace("    PrcLicenseNumber TEXT NOT NULL,\n    RoleName TEXT NOT NULL DEFAULT ''", "    PrcLicenseNumber TEXT NOT NULL");
            if (file == "UserDatabase.sql")
                schema = schema[..schema.IndexOf("CREATE TABLE IF NOT EXISTS AccountEntryDraft", StringComparison.Ordinal)];
            if (version < 4)
            {
                schema = schema.Replace("    UserId INTEGER,\n", "    UserId INTEGER REFERENCES Users (Id),\n");
                if (file == "UserDatabase.sql") schema = schema[..schema.IndexOf("CREATE TABLE IF NOT EXISTS DeletedUserAttribution", StringComparison.Ordinal)];
            }
            if (version < 3) schema = schema.Replace(", 'LABGRAM', 'LABHGB'", "");
            if (version == 1)
                schema = schema.Replace(",\n    PrcLicenseNumber TEXT NOT NULL DEFAULT '' CHECK (length(PrcLicenseNumber) <= 50)", "")
                    .Replace("    UserId INTEGER REFERENCES Users (Id),\n", "");
            command.CommandText = schema;
            await command.ExecuteNonQueryAsync();
        }
        command.CommandText = """
            INSERT INTO Users (Id, Username, FirstName, LastName, EmailAddress, PasswordHash, RoleId, AccountStatus, CreatedAt, UpdatedAt)
            SELECT 123, 'legacy_mls', 'Legacy', 'Technologist', 'legacy@example.invalid', 'legacy-hash', RoleId, 'Inactive',
                '2026-01-01 00:00:00', '2026-01-02 00:00:00' FROM Roles WHERE RoleName = 'Medical Laboratory Scientist(MLS)/Medical Technologist(MT)';
            INSERT INTO laboratoryrequest (EntryId, PatientId, PatientName, PatientAddress, DateOfBirth, Sex, CivilStatus, PhysicianId,
                DateTimeReceived, Specimen, CreatedByUserId)
            VALUES (321, 'legacy-patient', 'Legacy Patient', 'Test Address', '2000-01-01', 'Female', 'Single', 'doctor',
                '2026-01-01 00:00:00', 'Blood', 123);
            INSERT INTO LaboratoryRequestSignatory (EntryId, Role, Name, Signature, UpdatedByUserId, UpdatedAt)
            VALUES (321, 'Examiner', 'Legacy Technologist', X'010203', 123, '2026-01-02 00:00:00');
            INSERT INTO LaboratoryRequestSerial (LaboratoryCode, CreatedByUserId, LastSerial) VALUES
                ('LABCLCH', 123, 10), ('LABIMSER', 123, 20), ('LABMAHP', 123, 30), ('LABCODP', 123, 40),
                ('LABHEMA', 123, 50), ('LABASSS', 123, 60), ('LABSTOE', 123, 70), ('LABURIA', 123, 80),
                ('LABHEMA', 124, 90);
            INSERT INTO laboratoryrequest (EntryId, PatientId, PatientName, PatientAddress, DateOfBirth, Sex, CivilStatus, PhysicianId,
                DateTimeReceived, DateTimeReleased, Specimen, CreatedByUserId, CreatedAt, FirstName, MiddleName, LastName, Suffix,
                LaboratoryCode, SerialNumber, SubmissionId, PayloadHash)
            SELECT 321 + ROW_NUMBER() OVER (ORDER BY LaboratoryCode, CreatedByUserId), 'fixture-' || LaboratoryCode || '-' || CreatedByUserId,
                'Fixture Middle Patient Jr.', 'Isolated Test Address', '2000-02-03', 'Male', 'Married', 'fixture-doctor',
                '2026-01-01 12:00:00', '2026-01-02 13:14:15', 'Test specimen', CreatedByUserId, '2026-01-01 12:01:02',
                'Fixture', 'Middle', 'Patient', 'Jr.', LaboratoryCode, LastSerial,
                printf('%036d', LastSerial), printf('%064d', LastSerial)
            FROM LaboratoryRequestSerial;
            INSERT INTO LaboratoryRequestResult
                (EntryId, RowNumber, Section, Test, Result, Unit, ReferenceRange, LowerLimit, UpperLimit, Description, AfbField)
            SELECT EntryId, 1, 'Fixture section', 'Fixture test', '1.25', 'g/dL', '1-2', '1', '2', 'Fixture description', 'Fixture AFB'
            FROM laboratoryrequest;
            INSERT INTO LaboratoryRequestSignatory (EntryId, Role, Name, Signature, UpdatedByUserId, UpdatedAt)
            SELECT EntryId, 'Verifier', 'Fixture Verifier', X'040506', 123, '2026-01-02 14:15:16' FROM laboratoryrequest;
            INSERT INTO ActivityLog (ActorUserId, ActorUsername, Action, TargetUserId, EntryId, Details, CreatedAt)
            SELECT 123, 'legacy_mls', 'Fixture audit', 124, EntryId, 'Preserved audit snapshot', '2026-01-02 15:16:17' FROM laboratoryrequest;
            INSERT INTO laboratoryrequest (EntryId, PatientId, PatientName, PatientAddress, DateOfBirth, Sex, CivilStatus, PhysicianId,
                DateTimeReceived, Specimen, CreatedByUserId)
            VALUES (9000000000, 'deleted-fixture', 'Deleted Fixture', '', '2000-01-01', 'Female', 'Single', '',
                '2026-01-01 00:00:00', '', 123);
            DELETE FROM laboratoryrequest WHERE EntryId=9000000000;
            CREATE INDEX IX_Fixture_RequestReleased ON laboratoryrequest (DateTimeReleased DESC);
            CREATE INDEX IX_Fixture_SerialValue ON LaboratoryRequestSerial (LastSerial);
            CREATE TRIGGER TR_Fixture_RequestAudit AFTER UPDATE OF DateTimeReleased ON laboratoryrequest
            BEGIN
                INSERT INTO ActivityLog (ActorUsername, Action, EntryId) VALUES ('fixture', 'Fixture release', NEW.EntryId);
            END;
            CREATE TRIGGER TR_Fixture_SerialAudit AFTER UPDATE ON LaboratoryRequestSerial
            BEGIN
                INSERT INTO ActivityLog (ActorUsername, Action) VALUES ('fixture', 'Fixture serial');
            END;
            CREATE INDEX IX_Fixture_Signature ON LaboratoryRequestSignatory (length(Signature)) WHERE Signature IS NOT NULL;
            CREATE TRIGGER TR_Fixture_SignatoryAudit AFTER UPDATE OF Name ON LaboratoryRequestSignatory
            BEGIN
                INSERT INTO ActivityLog (ActorUsername, Action, EntryId) VALUES ('fixture', 'Fixture signatory', NEW.EntryId);
            END;
            """;
        await command.ExecuteNonQueryAsync();
        if (version >= 2)
        {
            command.CommandText = "UPDATE Users SET PrcLicenseNumber='0001234' WHERE Id=123; UPDATE LaboratoryRequestSignatory SET UserId=123;";
            await command.ExecuteNonQueryAsync();
        }
        command.CommandText = $"PRAGMA user_version = {version};";
        await command.ExecuteNonQueryAsync();
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_table_info('laboratoryrequest') WHERE name='PregnancyStatus';", 0);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_table_info('DeletedUserAttribution') WHERE name='RoleName';", 0);
        AssertScalar(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE name='AccountEntryDraft';", 0);
        AssertScalar(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE name IN ('DeletedUserAttribution','ApplicationSettings');", version < 4 ? 0 : 2);
        if (version == 4) AssertRetentionSchema(connection);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_table_info('Users') WHERE name='PrcLicenseNumber';", version == 1 ? 0 : 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_table_info('LaboratoryRequestSignatory') WHERE name='UserId';", version == 1 ? 0 : 1);
        AssertScalar(connection, "SELECT seq FROM sqlite_sequence WHERE name='laboratoryrequest';", LegacySequence);
        if (version < 3) AssertNewCodesRejected(connection);
        else AssertCategoryConstraints(connection);
        Execute(connection, """
            CREATE TRIGGER "TR Fixture ""cross-table""; audit" AFTER UPDATE OF FirstName ON Users
            BEGIN
                -- This trigger belongs to a table that is never rebuilt.
                UPDATE LaboratoryRequestSignatory SET Name=NEW.FirstName || ' cross-table'
                WHERE UpdatedByUserId=NEW.Id AND Role='Examiner';
            END;
            CREATE VIEW "Z Fixture ""signatories""; view" AS
            SELECT s.EntryId, s.Role, s.Name, r.PatientId,
                (SELECT COUNT(*) FROM LaboratoryRequestSerial) AS SerialCount
            FROM LaboratoryRequestSignatory AS s JOIN laboratoryrequest AS r ON r.EntryId=s.EntryId;
            CREATE VIEW "A Fixture dependent" AS
            SELECT EntryId, Role, Name, PatientId, SerialCount FROM "Z Fixture ""signatories""; view"
            WHERE Role='Examiner';
            CREATE TRIGGER "TR Fixture ""view""; edit" INSTEAD OF UPDATE OF Name ON "A Fixture dependent"
            BEGIN
                UPDATE LaboratoryRequestSignatory SET Name=NEW.Name WHERE EntryId=OLD.EntryId AND Role=OLD.Role;
            END;
            """);
    }

    private static async Task UpgradeDependenciesAsync(string connectionString, int version)
    {
        await CreateLegacyFixtureAsync(connectionString, version);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        var data = Snapshot(connection, excludeMigratedColumns: version == 1, excludeVersion5Columns: true);
        var objects = SchemaObjects(connection);
        AssertDependenciesWork(connection);
        SqliteDatabase.Initialize(connectionString);
        AssertVersion5Schema(connection);
        AssertSnapshot(data, Snapshot(connection, excludeMigratedColumns: version == 1, excludeVersion5Columns: true));
        AssertSnapshot(objects, SchemaObjects(connection));
        AssertDependenciesWork(connection);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;", 0);
        using var command = new SqliteCommand("PRAGMA integrity_check;", connection);
        if (!Equals(command.ExecuteScalar(), "ok")) throw new TestFailure("Dependent-schema migration integrity failed.");
        var schema = QuerySnapshot(connection, "SELECT * FROM sqlite_schema ORDER BY name;");
        SqliteDatabase.Initialize(connectionString);
        AssertSnapshot(schema, QuerySnapshot(connection, "SELECT * FROM sqlite_schema ORDER BY name;"));
        AssertSnapshot(data, Snapshot(connection, excludeMigratedColumns: version == 1, excludeVersion5Columns: true));
    }

    private static void AssertDependenciesWork(SqliteConnection connection)
    {
        Execute(connection, "SAVEPOINT dependency_checks;");
        try
        {
            AssertScalar(connection, """
                SELECT COUNT(*) FROM "A Fixture dependent"
                WHERE EntryId=321 AND Name='Legacy Technologist' AND PatientId='legacy-patient' AND SerialCount=9;
                """, 1);
            Execute(connection, "UPDATE Users SET FirstName='Updated' WHERE Id=123;");
            AssertScalar(connection, """
                SELECT COUNT(*) FROM "A Fixture dependent" WHERE EntryId=321 AND Name='Updated cross-table';
                """, 1);
            Execute(connection, """
                UPDATE "A Fixture dependent" SET Name='Updated through view' WHERE EntryId=321;
                """);
            AssertScalar(connection, "SELECT COUNT(*) FROM LaboratoryRequestSignatory WHERE EntryId=321 AND Role='Examiner' AND Name='Updated through view';", 1);
            AssertScalar(connection, """
                SELECT COUNT(*) FROM "Z Fixture ""signatories""; view" WHERE EntryId=321 AND Name='Updated through view';
                """, 1);
        }
        finally { Execute(connection, "ROLLBACK TO dependency_checks; RELEASE dependency_checks;"); }
    }

    private static async Task FailedDependencyRestoreAsync(string connectionString)
    {
        await CreateLegacyFixtureAsync(connectionString, 3);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        // The legacy view conflicts with a new v4 table only when saved definitions are restored.
        Execute(connection, "CREATE VIEW ApplicationSettings AS SELECT Name FROM LaboratoryRequestSignatory;");
        var data = Snapshot(connection);
        var schema = QuerySnapshot(connection, "SELECT * FROM sqlite_schema ORDER BY name;");
        var failed = false;
        try { SqliteDatabase.Initialize(connectionString); }
        catch (SqliteException error) when (error.SqliteErrorCode == 1 && error.Message.Contains("already exists", StringComparison.Ordinal)) { failed = true; }
        if (!failed) throw new TestFailure("Conflicting dependency restoration must fail the migration.");
        AssertScalar(connection, "PRAGMA user_version;", 3);
        AssertSnapshot(data, Snapshot(connection));
        AssertSnapshot(schema, QuerySnapshot(connection, "SELECT * FROM sqlite_schema ORDER BY name;"));
        AssertDependenciesWork(connection);
        Execute(connection, "DROP VIEW ApplicationSettings;");
        SqliteDatabase.Initialize(connectionString);
        AssertVersion5Schema(connection);
        AssertDependenciesWork(connection);
    }

    private static async Task UpgradeVersion1Async(string connectionString)
    {
        await CreateLegacyFixtureAsync(connectionString);
        using var before = new SqliteConnection(connectionString);
        await before.OpenAsync();
        var preservedData = Snapshot(before, excludeMigratedColumns: true);
        var preservedObjects = SchemaObjects(before);
        SqliteDatabase.Initialize(connectionString);
        SqliteDatabase.Initialize(connectionString);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        AssertVersion5Schema(connection);
        AssertSnapshot(preservedData, Snapshot(connection, excludeMigratedColumns: true, excludeVersion5Columns: true));
        AssertSnapshot(preservedObjects, SchemaObjects(connection));
        AssertCategoryConstraints(connection);
        AssertScalar(connection, """
            SELECT COUNT(*) FROM Users u JOIN Roles r ON r.RoleId = u.RoleId
            WHERE u.Id=123 AND u.Username='legacy_mls' AND u.FirstName='Legacy' AND u.LastName='Technologist'
                AND u.EmailAddress='legacy@example.invalid' AND u.PasswordHash='legacy-hash' AND u.AccountStatus='Inactive'
                AND u.CreatedAt='2026-01-01 00:00:00' AND u.UpdatedAt='2026-01-02 00:00:00'
                AND r.RoleName='Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' AND u.PrcLicenseNumber='';
            """, 1);
        AssertScalar(connection, """
            SELECT COUNT(*) FROM LaboratoryRequestSignatory WHERE EntryId=321 AND Role='Examiner'
                AND Name='Legacy Technologist' AND Signature=X'010203' AND UpdatedByUserId=123
                AND UpdatedAt='2026-01-02 00:00:00' AND UserId IS NULL;
            """, 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM laboratoryrequest WHERE EntryId=321 AND PatientId='legacy-patient' AND CreatedByUserId=123;", 1);
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Users SET PrcLicenseNumber=@license WHERE Id=123;";
        command.Parameters.Add("@license", SqliteType.Text).Value = new string('9', 50);
        await command.ExecuteNonQueryAsync();
        AssertScalar(connection, "SELECT length(PrcLicenseNumber) FROM Users WHERE Id=123;", 50);
        command.Parameters["@license"].Value = new string('9', 51);
        ExpectConstraint(() => command.ExecuteNonQuery());
        command.Parameters["@license"].Value = DBNull.Value;
        ExpectConstraint(() => command.ExecuteNonQuery());
        command.Parameters["@license"].Value = "0001234";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "UPDATE LaboratoryRequestSignatory SET UserId=123 WHERE EntryId=321;";
        await command.ExecuteNonQueryAsync();
        AssertScalar(connection, "SELECT UserId FROM LaboratoryRequestSignatory WHERE EntryId=321;", 123);
        command.CommandText = "UPDATE LaboratoryRequestSignatory SET UserId=999999 WHERE EntryId=321;";
        await command.ExecuteNonQueryAsync();
        AssertScalar(connection, "SELECT UserId FROM LaboratoryRequestSignatory WHERE EntryId=321;", 999999);
        command.CommandText = "UPDATE LaboratoryRequestSignatory SET UserId=NULL WHERE EntryId=321;";
        await command.ExecuteNonQueryAsync();
        SqliteDatabase.Initialize(connectionString);
        AssertScalar(connection, "SELECT COUNT(*) FROM Users WHERE Id=123 AND PrcLicenseNumber='0001234';", 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;", 0);
        command.CommandText = "PRAGMA integrity_check;";
        if (!Equals(await command.ExecuteScalarAsync(), "ok")) throw new TestFailure("Migrated database integrity failed.");
    }

    private static async Task FailedUpgradeAsync(string connectionString)
    {
        await CreateLegacyFixtureAsync(connectionString);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "DROP TABLE LaboratoryRequestSignatory;";
        await command.ExecuteNonQueryAsync();
        AssertScalar(connection, "PRAGMA user_version;", 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name='LaboratoryRequestSignatory';", 0);
        var schema = QuerySnapshot(connection, "SELECT * FROM sqlite_schema ORDER BY name;");
        try { SqliteDatabase.Initialize(connectionString); }
        catch (SqliteException error) when (error.SqliteErrorCode == 1)
        {
            AssertScalar(connection, "PRAGMA user_version;", 1);
            AssertScalar(connection, "SELECT COUNT(*) FROM pragma_table_info('Users') WHERE name='PrcLicenseNumber';", 0);
            AssertScalar(connection, "SELECT COUNT(*) FROM Users WHERE Id=123 AND PasswordHash='legacy-hash';", 1);
            AssertSnapshot(schema, QuerySnapshot(connection, "SELECT * FROM sqlite_schema ORDER BY name;"));
            return;
        }
        throw new TestFailure("An incomplete migration must fail and roll back both DDL and user_version.");
    }

    private static async Task UpgradeVersion2Async(string connectionString)
    {
        await CreateLegacyFixtureAsync(connectionString, 2);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        var data = Snapshot(connection);
        var objects = SchemaObjects(connection);
        SqliteDatabase.Initialize(connectionString);
        SqliteDatabase.Initialize(connectionString);
        AssertVersion5Schema(connection);
        AssertSnapshot(data, Snapshot(connection, excludeVersion5Columns: true));
        AssertSnapshot(objects, SchemaObjects(connection));
        AssertCategoryConstraints(connection);
        AssertScalar(connection, "PRAGMA foreign_keys;", 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;", 0);
        Execute(connection, "UPDATE laboratoryrequest SET DateTimeReleased='2026-01-03 00:00:00' WHERE EntryId=321;");
        Execute(connection, "UPDATE LaboratoryRequestSerial SET LastSerial=LastSerial+1 WHERE LaboratoryCode='LABHEMA' AND CreatedByUserId=123;");
        AssertScalar(connection, "SELECT COUNT(*) FROM ActivityLog WHERE Action IN ('Fixture release', 'Fixture serial');", 2);
    }

    private static async Task UpgradeVersion3Async(string connectionString)
    {
        await CreateLegacyFixtureAsync(connectionString, 3);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        var data = Snapshot(connection);
        var objects = SchemaObjects(connection);
        const string parents = "SELECT name, rootpage, CASE WHEN name='laboratoryrequest' THEN NULL ELSE sql END FROM sqlite_schema WHERE name IN ('laboratoryrequest','LaboratoryRequestSerial','Users') ORDER BY name;";
        var parentSchema = QuerySnapshot(connection, parents);
        var requestDefinition = TableDefinition(connection, "laboratoryrequest");
        var requestColumns = LegacyColumnSnapshot(connection, "laboratoryrequest", "PregnancyStatus");
        var rowIds = QuerySnapshot(connection, "SELECT rowid, EntryId, Role FROM LaboratoryRequestSignatory ORDER BY rowid;");
        SqliteDatabase.Initialize(connectionString);
        AssertVersion5Schema(connection);
        AssertSnapshot(data, Snapshot(connection, excludeVersion5Columns: true));
        AssertSnapshot(objects, SchemaObjects(connection));
        AssertSnapshot(parentSchema, QuerySnapshot(connection, parents));
        AssertOnlyVersion5ColumnAdded(connection, "laboratoryrequest", requestDefinition);
        AssertSnapshot(requestColumns, LegacyColumnSnapshot(connection, "laboratoryrequest", "PregnancyStatus"));
        AssertSnapshot(rowIds, QuerySnapshot(connection, "SELECT rowid, EntryId, Role FROM LaboratoryRequestSignatory ORDER BY rowid;"));
        AssertCategoryConstraints(connection);
        Execute(connection, "UPDATE LaboratoryRequestSignatory SET Name=Name WHERE EntryId=321 AND Role='Examiner';");
        AssertScalar(connection, "SELECT COUNT(*) FROM ActivityLog WHERE Action='Fixture signatory';", 1);
        var lab = QuerySnapshot(connection, "SELECT * FROM LaboratoryRequestSignatory ORDER BY EntryId, Role;");
        var logs = QuerySnapshot(connection, "SELECT * FROM ActivityLog ORDER BY Id;");
        Execute(connection, """
            INSERT INTO DeletedUserAttribution (UserId, FullName, PrcLicenseNumber)
            SELECT Id, 'Legacy Technologist', PrcLicenseNumber FROM Users WHERE Id=123;
            INSERT INTO ApplicationSettings VALUES ('PdfDestination', 'C:/isolated/report-output');
            DELETE FROM Users WHERE Id=123;
            """);
        AssertSnapshot(lab, QuerySnapshot(connection, "SELECT * FROM LaboratoryRequestSignatory ORDER BY EntryId, Role;"));
        AssertSnapshot(logs, QuerySnapshot(connection, "SELECT * FROM ActivityLog ORDER BY Id;"));
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;", 0);
        var currentSchema = QuerySnapshot(connection, "SELECT type, name, rootpage, sql FROM sqlite_schema ORDER BY name;");
        SqliteDatabase.Initialize(connectionString);
        AssertSnapshot(currentSchema, QuerySnapshot(connection, "SELECT type, name, rootpage, sql FROM sqlite_schema ORDER BY name;"));
        AssertScalar(connection, "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey='PdfDestination' AND SettingValue='C:/isolated/report-output';", 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM DeletedUserAttribution WHERE UserId=123 AND PrcLicenseNumber='0001234';", 1);
        Execute(connection, """
            INSERT INTO Users (Username, FirstName, LastName, EmailAddress, PasswordHash, RoleId)
            SELECT 'after-delete', 'After', 'Delete', 'after@example.invalid', 'hash', RoleId FROM Roles WHERE RoleName='Laboratory Administrator';
            """);
        AssertScalar(connection, "SELECT Id FROM Users WHERE Username='after-delete';", 124);
    }

    private static async Task CreateVersion4FixtureAsync(string connectionString)
    {
        await CreateLegacyFixtureAsync(connectionString, 4);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        Execute(connection, """
            INSERT INTO Users (Id, Username, FirstName, LastName, EmailAddress, PasswordHash, RoleId, PrcLicenseNumber)
            SELECT 124, 'archived-mls', 'Archived', 'Scientist', 'archived-mls@example.invalid', 'archived-hash', RoleId, '0000987'
            FROM Roles WHERE RoleName='Medical Laboratory Scientist(MLS)/Medical Technologist(MT)';
            INSERT INTO Users (Id, Username, FirstName, LastName, EmailAddress, PasswordHash, RoleId)
            SELECT 125, 'archived-admin', 'Archived', 'Administrator', 'archived-admin@example.invalid', 'archived-admin-hash', RoleId
            FROM Roles WHERE RoleName='Laboratory Administrator';
            INSERT INTO DeletedUserAttribution (UserId, FullName, PrcLicenseNumber)
            VALUES (124, 'Archived M. Scientist', '0000987'), (125, 'Archived Administrator', '');
            UPDATE LaboratoryRequestSignatory SET UserId=124 WHERE EntryId=321 AND Role='Verifier';
            DELETE FROM Users WHERE Id IN (124, 125);
            INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES ('PdfDestination', 'C:/isolated/v4-reports');
            INSERT INTO PasswordResetRequests (UserId, Status, ApprovedByUserId, ApprovedAt, ExpiresAt, CodeHash)
            VALUES (123, 'Approved', 1, '2026-01-02 00:00:00', '2026-01-03 00:00:00', zeroblob(32));
            CREATE INDEX IX_Fixture_ArchiveLicense ON DeletedUserAttribution (PrcLicenseNumber);
            """);
        AssertScalar(connection, "PRAGMA user_version;", 4);
        AssertScalar(connection, "SELECT seq FROM sqlite_sequence WHERE name='Users';", 125);
        AssertScalar(connection, "SELECT COUNT(*) FROM laboratoryrequest WHERE SubmissionId IS NOT NULL AND PayloadHash IS NOT NULL;", 9);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;", 0);
    }

    private static async Task UpgradeVersion4Async(string connectionString)
    {
        await CreateVersion4FixtureAsync(connectionString);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        var data = Snapshot(connection, includeRetentionTables: true);
        // Include schema rowids and root pages: only the two ADD COLUMN statements, the new draft table and the
        // app-owned indexes may change the schema.
        const string unchangedSchema = """
            SELECT rowid, type, name, tbl_name, rootpage, CASE WHEN name IN ('laboratoryrequest','DeletedUserAttribution') THEN NULL ELSE sql END FROM sqlite_schema
            WHERE name NOT IN ('AccountEntryDraft', 'IX_ActivityLog_EntryId_Action', 'IX_LaboratoryRequestSignatoryChoices') ORDER BY name;
            """;
        var schema = QuerySnapshot(connection, unchangedSchema);
        var schemaVersion = SchemaVersion(connection);
        var requestDefinition = TableDefinition(connection, "laboratoryrequest");
        var archiveDefinition = TableDefinition(connection, "DeletedUserAttribution");
        var requestColumns = LegacyColumnSnapshot(connection, "laboratoryrequest", "PregnancyStatus");
        var archiveColumns = LegacyColumnSnapshot(connection, "DeletedUserAttribution", "RoleName");
        const string signatures = "SELECT rowid, * FROM LaboratoryRequestSignatory ORDER BY rowid;";
        var signatories = QuerySnapshot(connection, signatures);
        AssertDependenciesWork(connection);

        SqliteDatabase.Initialize(connectionString);

        AssertVersion5Schema(connection);
        AssertSnapshot(data, Snapshot(connection, excludeVersion5Columns: true, includeRetentionTables: true));
        AssertSnapshot(schema, QuerySnapshot(connection, unchangedSchema));
        // Two ADD COLUMN statements, both app-owned indexes and the version write; AccountEntryDraft already exists.
        AssertScalar(connection, "PRAGMA schema_version;", schemaVersion + 5);
        AssertOnlyVersion5ColumnAdded(connection, "laboratoryrequest", requestDefinition);
        AssertOnlyVersion5ColumnAdded(connection, "DeletedUserAttribution", archiveDefinition);
        AssertSnapshot(requestColumns, LegacyColumnSnapshot(connection, "laboratoryrequest", "PregnancyStatus"));
        AssertSnapshot(archiveColumns, LegacyColumnSnapshot(connection, "DeletedUserAttribution", "RoleName"));
        AssertSnapshot(signatories, QuerySnapshot(connection, signatures));
        AssertScalar(connection, "SELECT COUNT(*) FROM DeletedUserAttribution WHERE UserId=124 AND FullName='Archived M. Scientist' AND PrcLicenseNumber='0000987' AND RoleName='';", 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM DeletedUserAttribution WHERE UserId=125 AND FullName='Archived Administrator' AND PrcLicenseNumber='' AND RoleName='';", 1);
        AssertScalar(connection, "SELECT seq FROM sqlite_sequence WHERE name='laboratoryrequest';", LegacySequence);
        AssertScalar(connection, "SELECT seq FROM sqlite_sequence WHERE name='Users';", 125);
        AssertDependenciesWork(connection);
        AssertCategoryConstraints(connection);
        Execute(connection, "SAVEPOINT v4_preservation_checks;");
        try
        {
            Execute(connection, "UPDATE laboratoryrequest SET DateTimeReleased='2026-01-03 00:00:00' WHERE EntryId=321;");
            Execute(connection, "UPDATE LaboratoryRequestSerial SET LastSerial=LastSerial+1 WHERE LaboratoryCode='LABHEMA' AND CreatedByUserId=123;");
            AssertScalar(connection, "SELECT COUNT(*) FROM ActivityLog WHERE Action IN ('Fixture release', 'Fixture serial');", 2);
            Execute(connection, """
                INSERT INTO Users (Username, FirstName, LastName, EmailAddress, PasswordHash, RoleId)
                SELECT 'after-v4', 'After', 'Migration', 'after-v4@example.invalid', 'test-hash', RoleId FROM Roles WHERE RoleName='Laboratory Administrator';
                """);
            AssertScalar(connection, "SELECT Id FROM Users WHERE Username='after-v4';", 126);
        }
        finally { Execute(connection, "ROLLBACK TO v4_preservation_checks; RELEASE v4_preservation_checks;"); }
        AssertScalar(connection, "PRAGMA foreign_keys;", 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;", 0);
        using var integrity = new SqliteCommand("PRAGMA integrity_check;", connection);
        if (!Equals(integrity.ExecuteScalar(), "ok")) throw new TestFailure("Version 4 additive migration integrity failed.");

        // A current-version no-op must preserve real, non-default v5 values as well as legacy data.
        Execute(connection, "UPDATE laboratoryrequest SET PregnancyStatus='Pregnant' WHERE EntryId=321;");
        Execute(connection, "UPDATE DeletedUserAttribution SET RoleName='Laboratory Administrator' WHERE UserId=125;");
        var currentData = Snapshot(connection, includeRetentionTables: true);
        var currentSchema = QuerySnapshot(connection, "SELECT rowid, * FROM sqlite_schema ORDER BY name;");
        SqliteDatabase.Initialize(connectionString);
        SqliteDatabase.Initialize(connectionString);
        AssertScalar(connection, "PRAGMA user_version;", 10);
        // The same value as after the migration: a current database with the index writes no schema at all.
        AssertScalar(connection, "PRAGMA schema_version;", schemaVersion + 5);
        AssertSnapshot(currentData, Snapshot(connection, includeRetentionTables: true));
        AssertSnapshot(currentSchema, QuerySnapshot(connection, "SELECT rowid, * FROM sqlite_schema ORDER BY name;"));
    }

    private static async Task PatientTextNormalizationAsync(string connectionString)
    {
        await CreateLegacyFixtureAsync(connectionString, 4);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        Execute(connection, """
            UPDATE laboratoryrequest SET FirstName='MARIA LUISA', MiddleName='del  cruz', LastName='DELA CRUZ',
                PatientName='MARIA LUISA DEL CRUZ DELA CRUZ III', Suffix='III',
                PatientAddress='PUROK 2, BARANGAY SAN ISIDRO, malungon , SOUTH COTABATO' WHERE EntryId=322;
            UPDATE laboratoryrequest SET PatientName='LEGACY PATIENT' WHERE EntryId=321;
            """);
        SqliteDatabase.Initialize(connectionString);
        AssertScalar(connection, "PRAGMA user_version;", 10);
        AssertText(connection, "SELECT PatientName FROM laboratoryrequest WHERE EntryId=322;", "Maria Luisa Del Cruz Dela Cruz III");
        AssertText(connection, "SELECT FirstName FROM laboratoryrequest WHERE EntryId=322;", "Maria Luisa");
        AssertText(connection, "SELECT MiddleName FROM laboratoryrequest WHERE EntryId=322;", "Del Cruz");
        AssertText(connection, "SELECT LastName FROM laboratoryrequest WHERE EntryId=322;", "Dela Cruz");
        AssertText(connection, "SELECT Suffix FROM laboratoryrequest WHERE EntryId=322;", "III");
        AssertText(connection, "SELECT PatientAddress FROM laboratoryrequest WHERE EntryId=322;",
            "Purok 2, Barangay San Isidro, Malungon, South Cotabato");
        // A record without split names keeps its own full name formatted and its unset parts unset.
        AssertText(connection, "SELECT PatientName FROM laboratoryrequest WHERE EntryId=321;", "Legacy Patient");
        AssertScalar(connection, "SELECT COUNT(*) FROM laboratoryrequest WHERE EntryId=321 AND FirstName IS NULL AND MiddleName='' AND LastName IS NULL AND Suffix='';", 1);
        var normalized = Snapshot(connection, includeRetentionTables: true);
        SqliteDatabase.Initialize(connectionString);
        AssertSnapshot(normalized, Snapshot(connection, includeRetentionTables: true));
        foreach (var (suffix, expected) in new[] { ("JR.", "Jr."), ("iii", "III"), ("Iii", "III") })
        {
            Execute(connection, $"""
                UPDATE laboratoryrequest SET Suffix='{suffix}', PatientName='Maria Luisa Del Cruz Dela Cruz {suffix}' WHERE EntryId=322;
                PRAGMA user_version=7;
                """);
            SqliteDatabase.Initialize(connectionString);
            AssertText(connection, "SELECT Suffix FROM laboratoryrequest WHERE EntryId=322;", expected);
            AssertText(connection, "SELECT PatientName FROM laboratoryrequest WHERE EntryId=322;", "Maria Luisa Del Cruz Dela Cruz " + expected);
            var migrated = Snapshot(connection, includeRetentionTables: true);
            SqliteDatabase.Initialize(connectionString);
            AssertSnapshot(migrated, Snapshot(connection, includeRetentionTables: true));
        }
    }

    // Only a current-version database that carries the signatory suggestions index counts as migrated: without it SQLite
    // copies signature images into the suggestions sorter, so the upgrade must be able to add the index alone.
    private static async Task SignatoryChoicesIndexRepairAsync(string connectionString)
    {
        SqliteDatabase.Initialize(connectionString);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        AssertScalar(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE type='index' AND name='IX_LaboratoryRequestSignatoryChoices';", 1);
        Execute(connection, """
            INSERT INTO laboratoryrequest (PatientId, PatientName, PatientAddress, DateOfBirth, Sex, CivilStatus,
                PhysicianId, DateTimeReceived, Specimen, CreatedByUserId, FirstName, LastName, LaboratoryCode, SerialNumber)
            VALUES ('index-fixture', 'UPPER CASE', '', '2000-01-01', 'Female', 'Single', '',
                '2001-01-01 00:00:00', '', 1, 'UPPER', 'CASE', 'LABCLCH', 1);
            """);
        SqliteDatabase.Initialize(connectionString);
        AssertText(connection, "SELECT PatientName FROM laboratoryrequest WHERE PatientId='index-fixture';", "UPPER CASE");
        Execute(connection, "DROP INDEX IX_LaboratoryRequestSignatoryChoices;");
        SqliteDatabase.Initialize(connectionString);
        AssertScalar(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE type='index' AND name='IX_LaboratoryRequestSignatoryChoices';", 1);
        AssertText(connection, "SELECT PatientName FROM laboratoryrequest WHERE PatientId='index-fixture';", "Upper Case");
        AssertScalar(connection, "PRAGMA user_version;", 10);
        using var integrity = new SqliteCommand("PRAGMA integrity_check;", connection);
        if (!Equals(integrity.ExecuteScalar(), "ok")) throw new TestFailure("Signatory index repair left a damaged database.");
    }

    private static async Task FailedVersion4UpgradeAsync(string connectionString, bool invalidForeignKey)
    {
        await CreateVersion4FixtureAsync(connectionString);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        Execute(connection, invalidForeignKey
            ? "PRAGMA foreign_keys=OFF; INSERT INTO LaboratoryRequestSignatory (EntryId, Role, Name, UpdatedByUserId) VALUES (999999, 'Examiner', 'Orphan fixture', 123); PRAGMA foreign_keys=ON;"
            : "ALTER TABLE DeletedUserAttribution ADD COLUMN RoleName TEXT NOT NULL DEFAULT ''; UPDATE DeletedUserAttribution SET RoleName='Preserved role';");
        var data = Snapshot(connection, includeRetentionTables: true);
        var schema = QuerySnapshot(connection, "SELECT rowid, * FROM sqlite_schema ORDER BY name;");
        var schemaVersion = SchemaVersion(connection);
        AssertScalar(connection, "PRAGMA user_version;", 4);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_table_info('DeletedUserAttribution') WHERE name='RoleName';", invalidForeignKey ? 0 : 1);
        var failed = false;
        try { SqliteDatabase.Initialize(connectionString); }
        catch (SqliteException error) when (!invalidForeignKey && error.SqliteErrorCode == 1 && error.Message.Contains("duplicate column name", StringComparison.Ordinal)) { failed = true; }
        catch (InvalidOperationException error) when (invalidForeignKey && error.Message.Contains("foreign keys", StringComparison.Ordinal)) { failed = true; }
        if (!failed) throw new TestFailure("The version 4 fixture must fail after adding PregnancyStatus and roll back atomically.");
        AssertScalar(connection, "PRAGMA user_version;", 4);
        AssertScalar(connection, "PRAGMA schema_version;", schemaVersion);
        AssertScalar(connection, "PRAGMA foreign_keys;", 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_table_info('laboratoryrequest') WHERE name='PregnancyStatus';", 0);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_table_info('DeletedUserAttribution') WHERE name='RoleName';", invalidForeignKey ? 0 : 1);
        AssertSnapshot(data, Snapshot(connection, includeRetentionTables: true));
        AssertSnapshot(schema, QuerySnapshot(connection, "SELECT rowid, * FROM sqlite_schema ORDER BY name;"));
        AssertDependenciesWork(connection);
        // Repair only this disposable fixture, then prove a clean retry preserves its retained data.
        Execute(connection, invalidForeignKey
            ? "DELETE FROM LaboratoryRequestSignatory WHERE EntryId=999999;"
            : "ALTER TABLE DeletedUserAttribution DROP COLUMN RoleName;");
        var repairedData = Snapshot(connection, includeRetentionTables: true);
        SqliteDatabase.Initialize(connectionString);
        AssertVersion5Schema(connection);
        AssertSnapshot(repairedData, Snapshot(connection, excludeVersion5Columns: true, includeRetentionTables: true));
        AssertDependenciesWork(connection);
    }

    private static async Task FutureVersionAsync(string connectionString)
    {
        await CreateLegacyFixtureAsync(connectionString, 3);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        Execute(connection, "PRAGMA user_version=11;");
        var data = Snapshot(connection);
        var schema = QuerySnapshot(connection, "SELECT * FROM sqlite_schema ORDER BY name;");
        SqliteDatabase.Initialize(connectionString);
        AssertScalar(connection, "PRAGMA user_version;", 11);
        AssertSnapshot(data, Snapshot(connection));
        AssertSnapshot(schema, QuerySnapshot(connection, "SELECT * FROM sqlite_schema ORDER BY name;"));
    }

    private static async Task FailedSignatoryRebuildAsync(string connectionString)
    {
        await CreateLegacyFixtureAsync(connectionString, 3);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        Execute(connection, "PRAGMA ignore_check_constraints=ON; UPDATE LaboratoryRequestSignatory SET Signature=zeroblob(204801) WHERE EntryId=321 AND Role='Examiner'; PRAGMA ignore_check_constraints=OFF;");
        var data = Snapshot(connection);
        var schema = QuerySnapshot(connection, "SELECT * FROM sqlite_schema ORDER BY name;");
        ExpectConstraint(() => SqliteDatabase.Initialize(connectionString));
        AssertScalar(connection, "PRAGMA user_version;", 3);
        AssertSnapshot(data, Snapshot(connection));
        AssertSnapshot(schema, QuerySnapshot(connection, "SELECT * FROM sqlite_schema ORDER BY name;"));
        AssertScalar(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE name IN ('DeletedUserAttribution','ApplicationSettings','LaboratoryRequestSignatory_v4','AccountEntryDraft');", 0);
        Execute(connection, "UPDATE LaboratoryRequestSignatory SET Signature=X'010203' WHERE EntryId=321 AND Role='Examiner';");
        SqliteDatabase.Initialize(connectionString);
        AssertVersion5Schema(connection);
    }

    private static async Task FailedRebuildAsync(string connectionString, int version, bool invalidSerial)
    {
        await CreateLegacyFixtureAsync(connectionString, version);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        Execute(connection, invalidSerial
            ? "PRAGMA ignore_check_constraints=ON; UPDATE LaboratoryRequestSerial SET LastSerial=0 WHERE LaboratoryCode='LABCLCH'; PRAGMA ignore_check_constraints=OFF;"
            : "PRAGMA foreign_keys=OFF; INSERT INTO LaboratoryRequestSignatory (EntryId, Role, Name, UpdatedByUserId) VALUES (999999, 'Examiner', 'Orphan fixture', 123); PRAGMA foreign_keys=ON;");
        var data = Snapshot(connection);
        var schema = QuerySnapshot(connection, "SELECT * FROM sqlite_schema ORDER BY name;");
        var failed = false;
        try { SqliteDatabase.Initialize(connectionString); }
        catch (SqliteException error) when (invalidSerial && error.SqliteErrorCode == 19) { failed = true; }
        catch (InvalidOperationException error) when (!invalidSerial && error.Message.Contains("foreign keys", StringComparison.Ordinal)) { failed = true; }
        if (!failed) throw new TestFailure("The invalid fixture must cause a transactional migration failure.");
        AssertScalar(connection, "PRAGMA user_version;", version);
        AssertScalar(connection, "PRAGMA foreign_keys;", 1);
        AssertSnapshot(data, Snapshot(connection));
        AssertSnapshot(schema, QuerySnapshot(connection, "SELECT * FROM sqlite_schema ORDER BY name;"));
        AssertDependenciesWork(connection);
        AssertScalar(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE name IN ('laboratoryrequest_v3', 'LaboratoryRequestSerial_v3', 'LaboratoryRequestSignatory_v4', 'DeletedUserAttribution', 'ApplicationSettings', 'AccountEntryDraft');", 0);
        if (version < 3) AssertNewCodesRejected(connection);
        // Repair only the isolated fixture and prove the rolled-back database can upgrade on retry.
        Execute(connection, invalidSerial
            ? "UPDATE LaboratoryRequestSerial SET LastSerial=10 WHERE LaboratoryCode='LABCLCH';"
            : "DELETE FROM LaboratoryRequestSignatory WHERE EntryId=999999;");
        SqliteDatabase.Initialize(connectionString);
        AssertVersion5Schema(connection);
        AssertDependenciesWork(connection);
        AssertCategoryConstraints(connection);
    }

    private static async Task ConcurrentUpgradeAsync(string connectionString)
    {
        await CreateLegacyFixtureAsync(connectionString, 2);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        var data = Snapshot(connection);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => SqliteDatabase.Initialize(connectionString))));
        AssertVersion5Schema(connection);
        AssertSnapshot(data, Snapshot(connection, excludeVersion5Columns: true));
        AssertCategoryConstraints(connection);
    }

    private static async Task EmptyRequestUpgradeAsync(string connectionString)
    {
        await CreateLegacyFixtureAsync(connectionString, 2);
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        Execute(connection, "DELETE FROM laboratoryrequest;");
        var data = Snapshot(connection);
        SqliteDatabase.Initialize(connectionString);
        AssertSnapshot(data, Snapshot(connection, excludeVersion5Columns: true));
        AssertVersion5Schema(connection);
        AssertCategoryConstraints(connection);
    }

    private static string NumberedRequestInsert(string code, string patientId) => $"""
        INSERT INTO laboratoryrequest (PatientId, PatientName, PatientAddress, DateOfBirth, Sex, CivilStatus,
            PhysicianId, DateTimeReceived, Specimen, CreatedByUserId, FirstName, LastName, LaboratoryCode, SerialNumber)
        VALUES ('{patientId}', 'Isolated Fixture', '', '2000-01-01', 'Female', 'Single', '',
            '2026-01-01 00:00:00', '', 1, 'Isolated', 'Fixture', '{code}', 1);
        """;

    private static void AssertNewCodesRejected(SqliteConnection connection)
    {
        foreach (var code in new[] { "LABGRAM", "LABHGB" })
        {
            ExpectConstraint(() => Execute(connection, NumberedRequestInsert(code, "new-" + code)));
            ExpectConstraint(() => Execute(connection, $"INSERT INTO LaboratoryRequestSerial VALUES ('{code}', 1, 1);"));
        }
    }

    private static void AssertCategoryConstraints(SqliteConnection connection)
    {
        Execute(connection, "SAVEPOINT category_checks;");
        try
        {
            using var sequenceCommand = new SqliteCommand("SELECT COALESCE((SELECT seq FROM sqlite_sequence WHERE name='laboratoryrequest'), 0);", connection);
            var sequence = Convert.ToInt64(sequenceCommand.ExecuteScalar());
            foreach (var code in OriginalCodes.Concat(["LABGRAM", "LABHGB"]))
            {
                Execute(connection, NumberedRequestInsert(code, "new-" + code));
                Execute(connection, $"INSERT INTO LaboratoryRequestSerial VALUES ('{code}', 1, 1);");
            }
            AssertScalar(connection, "SELECT EntryId FROM laboratoryrequest WHERE PatientId='new-LABCLCH';", sequence + 1);
            const string target = " WHERE PatientId='new-LABGRAM';";
            foreach (var assignment in new[]
            {
                "LaboratoryCode='UNKNOWN'", "LaboratoryCode='labgram'", "LaboratoryCode=NULL", "SerialNumber=NULL", "SerialNumber=0",
                "CreatedByUserId=0", "FirstName=NULL", "LastName=NULL", "Sex='Other'", "CivilStatus='Other'",
                "DateTimeReleased='2025-01-01'", "PatientId=NULL", "PatientName=NULL", "PatientAddress=NULL", "DateOfBirth=NULL",
                "PhysicianId=NULL", "DateTimeReceived=NULL", "Specimen=NULL", "MiddleName=NULL", "Suffix=NULL", "CreatedAt=NULL",
                "SubmissionId='short'", "PayloadHash='short'", "PatientId='new-LABHGB'",
                "LaboratoryCode='LABHGB'", "SerialNumber=-1"
            })
                ExpectConstraint(() => Execute(connection, "UPDATE laboratoryrequest SET " + assignment + target));
            foreach (var (column, limit) in new[]
            {
                ("PatientId", 50), ("PatientName", 200), ("PatientAddress", 500), ("PhysicianId", 50),
                ("FirstName", 50), ("MiddleName", 50), ("LastName", 50), ("Suffix", 20), ("LaboratoryCode", 10)
            })
                ExpectConstraint(() => Execute(connection, $"UPDATE laboratoryrequest SET {column}='{new string('x', limit + 1)}'" + target));
            Execute(connection, "UPDATE laboratoryrequest SET SubmissionId='00000000-0000-0000-0000-000000000001' WHERE PatientId='new-LABGRAM';");
            ExpectConstraint(() => Execute(connection, "UPDATE laboratoryrequest SET SubmissionId='00000000-0000-0000-0000-000000000001' WHERE PatientId='new-LABHGB';"));
            foreach (var assignment in new[] { "LaboratoryCode='UNKNOWN'", "LaboratoryCode='labhgb'", "LastSerial=0", "LastSerial=-1", "CreatedByUserId=0", "LaboratoryCode=NULL", "LastSerial=NULL", "CreatedByUserId=NULL" })
                ExpectConstraint(() => Execute(connection, "UPDATE LaboratoryRequestSerial SET " + assignment + " WHERE LaboratoryCode='LABGRAM' AND CreatedByUserId=1;"));
            ExpectConstraint(() => Execute(connection, "INSERT INTO LaboratoryRequestSerial VALUES ('LABGRAM', 1, 2);"));
            // Parent rebuild must leave both cascading child foreign keys pointing to the original table name.
            Execute(connection, """
                INSERT INTO LaboratoryRequestResult (EntryId, RowNumber, Section, Test, Result, Unit, ReferenceRange, LowerLimit, UpperLimit, Description, AfbField)
                SELECT EntryId, 1, '', 'Fixture', '', '', '', '', '', '', '' FROM laboratoryrequest WHERE PatientId='new-LABGRAM';
                INSERT INTO LaboratoryRequestSignatory (EntryId, Role, Name, UpdatedByUserId, UserId)
                SELECT EntryId, 'Examiner', 'Fixture', 1, (SELECT MIN(Id) FROM Users) FROM laboratoryrequest WHERE PatientId='new-LABGRAM';
                DELETE FROM laboratoryrequest WHERE PatientId='new-LABGRAM';
                """);
            AssertScalar(connection, "SELECT COUNT(*) FROM LaboratoryRequestResult WHERE EntryId > " + sequence + ";", 0);
            AssertScalar(connection, "SELECT COUNT(*) FROM LaboratoryRequestSignatory WHERE EntryId > " + sequence + ";", 0);
            AssertScalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;", 0);
        }
        finally { Execute(connection, "ROLLBACK TO category_checks; RELEASE category_checks;"); }
    }

    private static string Snapshot(SqliteConnection connection, bool excludeMigratedColumns = false,
        bool excludeVersion5Columns = false, bool includeRetentionTables = false)
    {
        var snapshots = new List<string>();
        var tables = new[] { "Roles", "Users", "PasswordResetRequests", "laboratoryrequest", "LaboratoryRequestSerial", "LaboratoryRequestResult", "LaboratoryRequestSignatory", "ActivityLog", "sqlite_sequence" };
        foreach (var table in includeRetentionTables ? tables.Concat(["DeletedUserAttribution", "ApplicationSettings"]) : tables)
        {
            using var columns = new SqliteCommand($"SELECT name FROM pragma_table_info('{table}') ORDER BY cid;", connection);
            var names = new List<string>();
            using (var reader = columns.ExecuteReader())
            {
                while (reader.Read())
                {
                    var name = reader.GetString(0);
                    if (excludeMigratedColumns && ((table == "Users" && name == "PrcLicenseNumber") || (table == "LaboratoryRequestSignatory" && name == "UserId"))) continue;
                    if (excludeVersion5Columns && ((table == "laboratoryrequest" && name == "PregnancyStatus") || (table == "DeletedUserAttribution" && name == "RoleName"))) continue;
                    names.Add('"' + name + '"');
                }
            }
            snapshots.Add(QuerySnapshot(connection, $"SELECT {string.Join(",", names)} FROM {table} ORDER BY 1, 2;"));
        }
        return string.Join("\n", snapshots);
    }

    private static async Task ForeignKeySettingAsync(string connectionString, int foreignKeys, bool fail)
    {
        await CreateLegacyFixtureAsync(connectionString, 2);
        using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync();
            if (fail)
                Execute(connection, "PRAGMA foreign_keys=OFF; INSERT INTO LaboratoryRequestSignatory (EntryId, Role, Name, UpdatedByUserId) VALUES (999999, 'Examiner', 'Orphan fixture', 123);");
            Execute(connection, $"PRAGMA foreign_keys={foreignKeys};");
        }
        var failed = false;
        try { SqliteDatabase.Initialize(connectionString); }
        catch (InvalidOperationException error) when (fail && error.Message.Contains("foreign keys", StringComparison.Ordinal)) { failed = true; }
        if (failed != fail) throw new TestFailure("The pooled initializer did not take the expected commit/rollback path.");
        // With ForeignKeys unspecified, Open does not reset the pooled connection's setting.
        using var restored = new SqliteConnection(connectionString);
        await restored.OpenAsync();
        AssertScalar(restored, "PRAGMA foreign_keys;", foreignKeys);
        AssertScalar(restored, "PRAGMA user_version;", fail ? 2 : 10);
    }

    private static string SchemaObjects(SqliteConnection connection) =>
        // The activity-log lookup and signatory-suggestion indexes are expected app-owned additions,
        // not preserved fixture objects.
        QuerySnapshot(connection, """
            SELECT type, name, tbl_name, sql FROM sqlite_schema
            WHERE type IN ('index', 'trigger', 'view') AND sql IS NOT NULL
                AND name NOT IN ('IX_ActivityLog_EntryId_Action', 'IX_LaboratoryRequestSignatoryChoices')
            ORDER BY name;
            """);

    private static long SchemaVersion(SqliteConnection connection)
    {
        using var command = new SqliteCommand("PRAGMA schema_version;", connection);
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static string TableDefinition(SqliteConnection connection, string table)
    {
        using var command = new SqliteCommand("SELECT sql FROM sqlite_schema WHERE type='table' AND name=@table;", connection);
        command.Parameters.AddWithValue("@table", table);
        return command.ExecuteScalar() as string ?? throw new TestFailure("Missing table definition: " + table);
    }

    private static string LegacyColumnSnapshot(SqliteConnection connection, string table, string addedColumn) =>
        QuerySnapshot(connection, $"SELECT * FROM pragma_table_info('{table.Replace("'", "''")}') WHERE name <> '{addedColumn.Replace("'", "''")}' ORDER BY cid;");

    private static void AssertOnlyVersion5ColumnAdded(SqliteConnection connection, string table, string previousDefinition)
    {
        // SQLite inserts ADD COLUMN before any table-level constraints. Remove only the exact
        // expected addition, then compare the complete remaining definition, including constraints.
        var addition = table switch
        {
            "laboratoryrequest" => ", PregnancyStatus TEXT NOT NULL DEFAULT '' CHECK (PregnancyStatus IN ('', 'Pregnant', 'Not pregnant', 'Unknown') AND (PregnancyStatus = '' OR Sex = 'Female'))",
            "DeletedUserAttribution" => ", RoleName TEXT NOT NULL DEFAULT ''",
            _ => throw new TestFailure("Unexpected v5 migration table: " + table)
        };
        static string Normalize(string sql) => System.Text.RegularExpressions.Regex.Replace(sql, @"\s+", " ").Trim();
        var current = Normalize(TableDefinition(connection, table));
        var position = current.IndexOf(addition, StringComparison.Ordinal);
        if (position < 0 || current.IndexOf(addition, position + addition.Length, StringComparison.Ordinal) >= 0)
            throw new TestFailure("Expected exactly one v5 column addition in " + table);
        AssertSnapshot(Normalize(previousDefinition), current.Remove(position, addition.Length));
    }

    private static string QuerySnapshot(SqliteConnection connection, string sql)
    {
        using var command = new SqliteCommand(sql, connection);
        using var reader = command.ExecuteReader();
        var rows = new List<object[]>();
        while (reader.Read())
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(values);
        }
        return System.Text.Json.JsonSerializer.Serialize(rows);
    }

    private static void AssertSnapshot(string expected, string actual)
    {
        if (expected != actual) throw new TestFailure("Migration changed a preserved data or schema snapshot.");
    }

    private static int Execute(SqliteConnection connection, string sql)
    {
        using var command = new SqliteCommand(sql, connection);
        return command.ExecuteNonQuery();
    }

    private static void AssertVersion5Columns(SqliteConnection connection)
    {
        foreach (var (table, column) in new[] { ("laboratoryrequest", "PregnancyStatus"), ("DeletedUserAttribution", "RoleName") })
            AssertScalar(connection, $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name='{column}' AND type='TEXT' AND [notnull]=1 AND dflt_value='''''' AND pk=0;", 1);
    }

    private static void AssertVersion5Constraints(SqliteConnection connection)
    {
        Execute(connection, "SAVEPOINT version5_checks;");
        try
        {
            Execute(connection, NumberedRequestInsert("LABCLCH", "v5-pregnancy-fixture"));
            const string target = " WHERE PatientId='v5-pregnancy-fixture';";
            AssertScalar(connection, "SELECT COUNT(*) FROM laboratoryrequest WHERE PatientId='v5-pregnancy-fixture' AND Sex='Female' AND PregnancyStatus='';", 1);
            foreach (var status in new[] { "", "Pregnant", "Not pregnant", "Unknown" })
            {
                Execute(connection, $"UPDATE laboratoryrequest SET PregnancyStatus='{status}'" + target);
                AssertScalar(connection, $"SELECT COUNT(*) FROM laboratoryrequest WHERE PatientId='v5-pregnancy-fixture' AND PregnancyStatus='{status}';", 1);
                if (status.Length > 0)
                    ExpectConstraint(() => Execute(connection, "UPDATE laboratoryrequest SET Sex='Male'" + target));
            }
            foreach (var value in new[] { "NULL", "'pregnant'", "'Not Pregnant'", "'unknown'", "'Pregnant '", "' Pregnant'", "' '", "'Unsupported'" })
                ExpectConstraint(() => Execute(connection, "UPDATE laboratoryrequest SET PregnancyStatus=" + value + target));
            Execute(connection, "UPDATE laboratoryrequest SET Sex='Male', PregnancyStatus=''" + target);
            AssertScalar(connection, "SELECT COUNT(*) FROM laboratoryrequest WHERE PatientId='v5-pregnancy-fixture' AND Sex='Male' AND PregnancyStatus='';", 1);
            foreach (var status in new[] { "Pregnant", "Not pregnant", "Unknown" })
                ExpectConstraint(() => Execute(connection, $"UPDATE laboratoryrequest SET PregnancyStatus='{status}'" + target));

            // Historical accounts may have no known role; new archives must retain their exact role.
            Execute(connection, "INSERT INTO DeletedUserAttribution (UserId, FullName, PrcLicenseNumber) VALUES (-500, 'Version 5 fixture', '000500');");
            AssertScalar(connection, "SELECT COUNT(*) FROM DeletedUserAttribution WHERE UserId=-500 AND RoleName='';", 1);
            foreach (var role in new[] { AccountRoles.Administrator, AccountRoles.Mls, AccountRoles.Superuser, "Unknown historical role", "" })
            {
                using var command = new SqliteCommand("UPDATE DeletedUserAttribution SET RoleName=@role WHERE UserId=-500;", connection);
                command.Parameters.AddWithValue("@role", role);
                command.ExecuteNonQuery();
                command.CommandText = "SELECT RoleName FROM DeletedUserAttribution WHERE UserId=-500;";
                if (!Equals(role, command.ExecuteScalar())) throw new TestFailure("Archive role was not preserved exactly.");
            }
            ExpectConstraint(() => Execute(connection, "UPDATE DeletedUserAttribution SET RoleName=NULL WHERE UserId=-500;"));
        }
        finally { Execute(connection, "ROLLBACK TO version5_checks; RELEASE version5_checks;"); }
    }

    private static void AssertVersion5Schema(SqliteConnection connection)
    {
        AssertScalar(connection, "PRAGMA user_version;", 10);
        AssertRetentionSchema(connection);
        AssertVersion5Columns(connection);
        AssertVersion5Constraints(connection);
        AssertScalar(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE name='AccountEntryDraft' AND type='table';", 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_table_info('AccountEntryDraft') WHERE name='UserId' AND type='INTEGER' AND pk=1;", 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_list('AccountEntryDraft') WHERE [from]='UserId' AND [table]='Users' AND on_delete='CASCADE';", 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_table_info('Users') WHERE name='PrcLicenseNumber' AND [notnull]=1 AND dflt_value='''''';", 1);
        foreach (var table in new[] { "LaboratoryRequestResult", "LaboratoryRequestSignatory" })
            AssertScalar(connection, $"SELECT COUNT(*) FROM pragma_foreign_key_list('{table}') WHERE [from]='EntryId' AND [table]='laboratoryrequest' AND [to]='EntryId' AND on_delete='CASCADE';", 1);
    }

    private static void AssertRetentionSchema(SqliteConnection connection)
    {
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_list('LaboratoryRequestSignatory');", 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_list('LaboratoryRequestSignatory') WHERE [from]='UserId';", 0);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_table_info('DeletedUserAttribution') WHERE name='UserId' AND type='INTEGER' AND pk=1;", 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_table_info('DeletedUserAttribution') WHERE name IN ('FullName','PrcLicenseNumber') AND type='TEXT' AND [notnull]=1;", 2);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_table_info('ApplicationSettings') WHERE name='SettingKey' AND type='TEXT' AND pk=1;", 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_table_info('ApplicationSettings') WHERE name='SettingValue' AND type='TEXT' AND [notnull]=1;", 1);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_list('DeletedUserAttribution');", 0);
        AssertScalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_list('ActivityLog');", 0);
        AssertScalar(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE name='Users' AND sql LIKE '%AUTOINCREMENT%';", 1);
    }

    private static void AssertScalar(SqliteConnection connection, string sql, long expected)
    {
        using var command = new SqliteCommand(sql, connection);
        if (Convert.ToInt64(command.ExecuteScalar()) != expected) throw new TestFailure("Migration assertion failed: " + sql);
    }

    private static void AssertText(SqliteConnection connection, string sql, string expected)
    {
        using var command = new SqliteCommand(sql, connection);
        if (!Equals(command.ExecuteScalar(), expected)) throw new TestFailure($"Migration rewrote text differently than documented: {sql}");
    }

    private static void ExpectConstraint(Action action)
    {
        try { action(); }
        catch (SqliteException error) when (error.SqliteErrorCode == 19) { return; }
        throw new TestFailure("Expected SQLite to enforce the existing schema constraint.");
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int OpenDatabase([MarshalAs(UnmanagedType.LPUTF8Str)] string file, out IntPtr database, int flags, IntPtr vfs);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetKey(IntPtr database, byte[] key, int length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ExecuteSql(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr argument, out IntPtr error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CloseDatabase(IntPtr database);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FreeMemory(IntPtr pointer);

    private static void CheckDbBrowserCompatibility(string path, string password)
    {
        var libraryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DB Browser for SQLite", "sqlcipher.dll");
        if (!File.Exists(libraryPath)) throw new TestSkipped("DB Browser for SQLCipher is not installed.");
        var library = NativeLibrary.Load(libraryPath);
        var database = IntPtr.Zero;
        try
        {
            var open = Marshal.GetDelegateForFunctionPointer<OpenDatabase>(NativeLibrary.GetExport(library, "sqlite3_open_v2"));
            var key = Marshal.GetDelegateForFunctionPointer<SetKey>(NativeLibrary.GetExport(library, "sqlite3_key"));
            var execute = Marshal.GetDelegateForFunctionPointer<ExecuteSql>(NativeLibrary.GetExport(library, "sqlite3_exec"));
            var free = Marshal.GetDelegateForFunctionPointer<FreeMemory>(NativeLibrary.GetExport(library, "sqlite3_free"));
            if (open(path, out database, 1, IntPtr.Zero) != 0) throw new TestFailure("DB Browser's engine could not open the database.");
            var bytes = Encoding.UTF8.GetBytes(password);
            try { if (key(database, bytes, bytes.Length) != 0) throw new TestFailure("DB Browser could not set the database key."); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            var result = execute(database, "SELECT COUNT(*) FROM Users; SELECT COUNT(*) FROM laboratoryrequest;", IntPtr.Zero, IntPtr.Zero, out var error);
            var message = error == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(error);
            if (error != IntPtr.Zero) free(error);
            if (result != 0) throw new TestFailure("DB Browser's SQLCipher engine could not read both schemas: " + message);
        }
        finally
        {
            if (database != IntPtr.Zero)
                Marshal.GetDelegateForFunctionPointer<CloseDatabase>(NativeLibrary.GetExport(library, "sqlite3_close"))(database);
            NativeLibrary.Free(library);
        }
    }
}

internal static class SqliteTestDatabase
{
    private static string? _directory;
    private static string? _previousDirectory;

    public static void Configure()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Database key tests require Windows.");
        _previousDirectory = Environment.GetEnvironmentVariable("MRHUMEDLIS_DATA_DIRECTORY");
        _directory = Path.Combine(Path.GetTempPath(), "MRHUWorkflow_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        var key = Encoding.UTF8.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        try { File.WriteAllBytes(Path.Combine(_directory, "database-key.bin"), ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(key); }
        Environment.SetEnvironmentVariable("MRHUMEDLIS_DATA_DIRECTORY", _directory);
    }

    public static void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        Environment.SetEnvironmentVariable("MRHUMEDLIS_DATA_DIRECTORY", _previousDirectory);
        if (_directory is not null) Directory.Delete(_directory, recursive: true);
    }
}
