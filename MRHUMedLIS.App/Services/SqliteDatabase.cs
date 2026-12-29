using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

public static class SqliteDatabase
{
    /// <summary>The schema layout this build expects; larger versions belong to newer builds.</summary>
    private const int SchemaVersion = 10;

    /// <summary>How long a statement waits for a competing writer before it gives up. A locked database is normal on a
    /// workstation with a tray monitor and two open windows, so it is waited out rather than thrown at the operator.</summary>
    private const int BusyWaitMilliseconds = 5000;

    /// <summary>
    /// Opens a connection that waits for a competing writer. Every operation in the application takes one of these
    /// instead of a bare <see cref="SqliteConnection"/>, because the provider leaves the busy handler switched off and
    /// the first locked page would otherwise fail the page that is only trying to show a record.
    /// </summary>
    public static SqliteConnection OpenConnection(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            ApplyBusyWait(connection);
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    /// <summary>The waiting open, for the calls that keep the UI thread free while the database answers.</summary>
    public static async Task<SqliteConnection> OpenConnectionAsync(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            await connection.OpenAsync();
            ApplyBusyWait(connection);
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static void ApplyBusyWait(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA busy_timeout = {BusyWaitMilliseconds};";
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// A database at the expected version is current only once it carries the signatory suggestions index. Without that index
    /// SQLite copies whole signatory records, signature images included, into every sorter and ephemeral table,
    /// which made the report preview decrypt hundreds of megabytes before it could list the names.
    /// </summary>
    private static bool IsUpToDate(SqliteCommand command)
    {
        command.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(command.ExecuteScalar());
        if (version != SchemaVersion) return version > SchemaVersion;
        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'index' AND name = 'IX_LaboratoryRequestSignatoryChoices';";
        return command.ExecuteScalar() is not null;
    }

    public static void Initialize(string connectionString)
    {
        var settings = new SqliteConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(settings.Password))
            throw new InvalidOperationException("An encryption password is required for the laboratory database.");
        using var connection = OpenConnection(connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA cipher_version;";
        if (command.ExecuteScalar() is not string { Length: > 0 })
            throw new InvalidOperationException("The database provider must support SQLCipher encryption.");
        UseWriteAheadLog(command);
        if (IsUpToDate(command)) return;
        command.CommandText = "PRAGMA foreign_keys;";
        var foreignKeys = Convert.ToInt32(command.ExecuteScalar());
        // Disable foreign keys before the transaction so rebuilding the parent cannot cascade into saved children.
        command.CommandText = "PRAGMA foreign_keys = OFF;";
        command.ExecuteNonQuery();
        try
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            command.Transaction = transaction;
            // Another initializer may have upgraded the database while we waited for the writer lock.
            if (IsUpToDate(command)) return;
            command.CommandText = "PRAGMA user_version;";
            var version = Convert.ToInt32(command.ExecuteScalar());
            if (version == 0)
            {
                foreach (var file in new[] { "UserDatabase.sql", "LaboratoryEntryDatabase.sql" })
                {
                    command.CommandText = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Database", file));
                    command.ExecuteNonQuery();
                }
            }
            else
            {
                if (version < 4)
                {
                    var dependencies = SuspendTriggersAndViews(command);
                    if (version == 1)
                    {
                        command.CommandText = "ALTER TABLE Users ADD COLUMN PrcLicenseNumber TEXT NOT NULL DEFAULT '' CHECK (length(PrcLicenseNumber) <= 50);";
                        command.ExecuteNonQuery();
                        command.CommandText = "ALTER TABLE LaboratoryRequestSignatory ADD COLUMN UserId INTEGER REFERENCES Users (Id);";
                        command.ExecuteNonQuery();
                    }
                    if (version < 3) UpgradeLaboratoryCategories(command);
                    UpgradeUserRetention(command);
                    foreach (var sql in dependencies)
                    {
                        command.CommandText = sql;
                        command.ExecuteNonQuery();
                    }
                }
                if (version < 5)
                {
                    command.CommandText = """
                        ALTER TABLE laboratoryrequest ADD COLUMN PregnancyStatus TEXT NOT NULL DEFAULT ''
                            CHECK (PregnancyStatus IN ('', 'Pregnant', 'Not pregnant', 'Unknown')
                                AND (PregnancyStatus = '' OR Sex = 'Female'));
                        """;
                    command.ExecuteNonQuery();
                    // SQLCipher can suppress a later batch error after ADD COLUMN evaluates CHECK constraints.
                    command.CommandText = "ALTER TABLE DeletedUserAttribution ADD COLUMN RoleName TEXT NOT NULL DEFAULT '';";
                    command.ExecuteNonQuery();
                }
                command.CommandText = """
                    CREATE TABLE IF NOT EXISTS AccountEntryDraft
                    (
                        UserId INTEGER PRIMARY KEY REFERENCES Users (Id) ON DELETE CASCADE,
                        Payload TEXT NOT NULL,
                        UpdatedAt TEXT NOT NULL DEFAULT (strftime('%Y-%m-%d %H:%M:%f', 'now'))
                    );
                    """;
                command.ExecuteNonQuery();
            }
            NormalizePatientText(command);
            RenumberLegacyPatientIds(command);
            command.CommandText = """
                CREATE INDEX IF NOT EXISTS IX_ActivityLog_EntryId_Action ON ActivityLog (EntryId, Action);
                CREATE INDEX IF NOT EXISTS IX_LaboratoryRequestSignatoryChoices
                    ON LaboratoryRequestSignatory (Role, UserId, trim(Name), UpdatedAt, EntryId);
                """;
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA foreign_key_check;";
            using (var violations = command.ExecuteReader())
            {
                if (violations.Read())
                    throw new InvalidOperationException("The laboratory database migration would leave invalid foreign keys.");
            }
            command.CommandText = $"PRAGMA user_version = {SchemaVersion};";
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        finally
        {
            // The transaction has committed or rolled back before restoring the connection setting.
            command.Transaction = null;
            command.CommandText = foreignKeys == 0 ? "PRAGMA foreign_keys = OFF;" : "PRAGMA foreign_keys = ON;";
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Keeps the database file in write-ahead log mode, which is what lets one window read while another saves: the
    /// rollback journal takes the whole file away from a reader for the length of every commit, so a page load waited
    /// behind the tray monitor's ledger write and the audit line of the save beside it. The mode belongs to the file, so
    /// one start sets it for every later connection. A database that cannot create its log files — read-only media, or a
    /// location that does not support the locking the mode needs — keeps the journal it already uses instead of failing
    /// a workstation that signed in before.
    /// </summary>
    private static void UseWriteAheadLog(SqliteCommand command)
    {
        try
        {
            command.CommandText = "PRAGMA journal_mode = WAL;";
            command.ExecuteScalar();
        }
        catch (SqliteException ex)
        {
            System.Diagnostics.Trace.WriteLine($"Write-ahead log unavailable: {ex.Message}");
        }
    }

    /// <summary>
    /// Folds the pending write-ahead log back into the database file. Committed work waits in that log until it is
    /// folded in, and pooled connections keep the log open past the last save, so copying the data folder away after
    /// an exit that never checkpointed would carry a database without its newest reports. Best effort: an exit must
    /// not be held up by a database that is already refusing statements.
    /// </summary>
    public static void Checkpoint()
    {
        try
        {
            using var connection = OpenConnection(AppConfig.ConnectionString);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            command.ExecuteScalar();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Database checkpoint skipped: {ex.Message}");
        }
    }

    /// <summary>
    /// Re-prefixes patient ids issued before the laboratory was renamed so one patient carries one identifier
    /// format. The numeric tail comes from the unique entry id, so a rewritten id cannot collide with an existing
    /// one. Released reports and audit lines keep the text they were issued with, which is why this is not a
    /// general find-and-replace over stored strings.
    /// </summary>
    private static void RenumberLegacyPatientIds(SqliteCommand command)
    {
        command.CommandText = """
            UPDATE laboratoryrequest SET PatientId = 'MRHU-' || substr(PatientId, 6)
            WHERE substr(PatientId, 1, 5) = 'MSHC-';
            """;
        command.ExecuteNonQuery();
    }

    private static void NormalizePatientText(SqliteCommand command)
    {
        var changes = new List<(int EntryId, string PatientName, object FirstName, object MiddleName, object LastName, string Suffix, object PatientAddress)>();
        command.CommandText = """
            SELECT EntryId, PatientName, FirstName, MiddleName, LastName, Suffix, PatientAddress
            FROM laboratoryrequest ORDER BY EntryId;
            """;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var firstName = PatientTextField.ProperCase(Read(reader, 2));
                var middleName = PatientTextField.ProperCase(Read(reader, 3));
                var lastName = PatientTextField.ProperCase(Read(reader, 4));
                var suffix = PatientTextField.ProperCase(Read(reader, 5), isSuffix: true);
                var address = PatientTextField.ProperCase(Read(reader, 6));
                var storedName = Read(reader, 1) ?? string.Empty;
                // Rebuild from the split parts so III remains uppercase in the stored full name.
                var patientName = firstName.Length > 0 && lastName.Length > 0
                    ? PatientTextField.ComposeName(firstName, middleName, lastName, suffix)
                    : PatientTextField.ProperCase(storedName);
                if (patientName == storedName && firstName == (Read(reader, 2) ?? string.Empty) &&
                    middleName == (Read(reader, 3) ?? string.Empty) && lastName == (Read(reader, 4) ?? string.Empty) &&
                    suffix == (Read(reader, 5) ?? string.Empty) && address == (Read(reader, 6) ?? string.Empty)) continue;
                changes.Add((Convert.ToInt32(reader.GetInt64(0)), patientName, Bind(reader, 2, firstName),
                    Bind(reader, 3, middleName), Bind(reader, 4, lastName), suffix, Bind(reader, 6, address)));
            }
        }
        if (changes.Count == 0) return;
        command.CommandText = """
            UPDATE laboratoryrequest
            SET PatientName=@name, FirstName=@first, MiddleName=@middle, LastName=@last, Suffix=@suffix, PatientAddress=@address
            WHERE EntryId=@entryId;
            """;
        foreach (var (entryId, patientName, firstName, middleName, lastName, suffix, address) in changes)
        {
            command.Parameters.Clear();
            command.Parameters.Add("@name", SqliteType.Text).Value = patientName;
            command.Parameters.Add("@first", SqliteType.Text).Value = firstName;
            command.Parameters.Add("@middle", SqliteType.Text).Value = middleName;
            command.Parameters.Add("@last", SqliteType.Text).Value = lastName;
            command.Parameters.Add("@suffix", SqliteType.Text).Value = suffix;
            command.Parameters.Add("@address", SqliteType.Text).Value = address;
            command.Parameters.Add("@entryId", SqliteType.Integer).Value = entryId;
            command.ExecuteNonQuery();
        }
    }

    private static string? Read(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    // Legacy records without split names stay unset rather than becoming empty strings.
    private static object Bind(SqliteDataReader reader, int ordinal, string formatted) =>
        reader.IsDBNull(ordinal) && formatted.Length == 0 ? DBNull.Value : formatted;

    private static List<string> SuspendTriggersAndViews(SqliteCommand command)
    {
        // ALTER validates views and triggers even when attached to tables that are not being rebuilt.
        command.CommandText = """
            SELECT type, name, sql FROM main.sqlite_schema
            WHERE type IN ('view', 'trigger') AND sql IS NOT NULL
            ORDER BY type DESC, rowid;
            """;
        var dependencies = new List<(string Type, string Name, string Sql)>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) dependencies.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        // Drop triggers first because dropping a view implicitly drops its INSTEAD OF triggers.
        foreach (var (type, name, _) in dependencies.AsEnumerable().Reverse())
        {
            var quotedName = '"' + name.Replace("\"", "\"\"") + '"';
            command.CommandText = $"DROP {type} main.{quotedName};";
            command.ExecuteNonQuery();
        }
        return dependencies.Select(item => item.Sql).ToList();
    }

    private static void UpgradeUserRetention(SqliteCommand command)
    {
        command.CommandText = """
            SELECT sql FROM sqlite_schema
            WHERE tbl_name = 'LaboratoryRequestSignatory' AND type = 'index' AND sql IS NOT NULL
            ORDER BY name;
            """;
        var indexes = new List<string>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) indexes.Add(reader.GetString(0));
        // Historical UserIds outlive login accounts; only the request relationship still cascades.
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS DeletedUserAttribution
            (
                UserId INTEGER PRIMARY KEY,
                FullName TEXT NOT NULL,
                PrcLicenseNumber TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS ApplicationSettings
            (
                SettingKey TEXT PRIMARY KEY,
                SettingValue TEXT NOT NULL
            );
            CREATE TABLE LaboratoryRequestSignatory_v4
            (
                EntryId INTEGER NOT NULL REFERENCES laboratoryrequest (EntryId) ON DELETE CASCADE,
                Role TEXT NOT NULL CHECK (Role IN ('Pathologist', 'Examiner', 'Verifier')),
                Name TEXT NOT NULL CHECK (length(Name) <= 150 AND length(trim(Name)) > 0),
                Signature BLOB CHECK (Signature IS NULL OR length(Signature) <= 204800),
                UpdatedByUserId INTEGER NOT NULL,
                UpdatedAt TEXT NOT NULL DEFAULT (strftime('%Y-%m-%d %H:%M:%f', 'now')),
                UserId INTEGER,
                PRIMARY KEY (EntryId, Role)
            );
            INSERT INTO LaboratoryRequestSignatory_v4 (rowid, EntryId, Role, Name, Signature, UpdatedByUserId, UpdatedAt, UserId)
            SELECT rowid, EntryId, Role, Name, Signature, UpdatedByUserId, UpdatedAt, UserId FROM LaboratoryRequestSignatory;
            DROP TABLE LaboratoryRequestSignatory;
            ALTER TABLE LaboratoryRequestSignatory_v4 RENAME TO LaboratoryRequestSignatory;
            """;
        command.ExecuteNonQuery();
        foreach (var sql in indexes)
        {
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }

    private static void UpgradeLaboratoryCategories(SqliteCommand command)
    {
        // Preserve every explicit index; triggers and views are handled around all rebuilds.
        command.CommandText = """
            SELECT sql FROM sqlite_schema
            WHERE tbl_name IN ('laboratoryrequest', 'LaboratoryRequestSerial')
                AND type = 'index' AND sql IS NOT NULL
            ORDER BY name;
            """;
        var indexes = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) indexes.Add(reader.GetString(0));
        }
        command.CommandText = "SELECT seq FROM sqlite_sequence WHERE name = 'laboratoryrequest';";
        var sequence = command.ExecuteScalar();
        command.CommandText = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Database", "LaboratoryCategoriesV3.sql"));
        command.ExecuteNonQuery();
        foreach (var sql in indexes)
        {
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        // Copying surviving EntryIds alone would reuse IDs of deleted rows above MAX(EntryId).
        if (sequence is not null and not DBNull)
        {
            command.CommandText = """
                UPDATE sqlite_sequence SET seq = MAX(seq, $sequence) WHERE name = 'laboratoryrequest';
                INSERT INTO sqlite_sequence (name, seq)
                SELECT 'laboratoryrequest', $sequence
                WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = 'laboratoryrequest');
                """;
            command.Parameters.AddWithValue("$sequence", sequence);
            command.ExecuteNonQuery();
            command.Parameters.Clear();
        }
    }
}
