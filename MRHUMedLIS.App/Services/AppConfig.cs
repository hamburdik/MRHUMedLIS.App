using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MRHUMedLIS.App.Services;

public static class AppConfig
{
    public static string DataDirectory { get; private set; } = string.Empty;

    /// <summary>Scrambles Patient ID serials. Derived from, but never equal to, the database encryption key.</summary>
    public static byte[] PatientIdKey { get; private set; } = [];

    /// <summary>
    /// Why this workstation has no database open yet, or null once it did. The boot is recorded instead of thrown:
    /// an exception that escapes a static constructor reaches the window wrapped, so the operator reads the name of
    /// this type where the instruction to set up the workstation belongs.
    /// </summary>
    public static string? StartupError { get; private set; }

    /// <summary>True when this workstation is missing its database key, or holds one sealed to another account, so the
    /// login page can offer to give it a new one instead of sending the operator looking for a script.</summary>
    public static bool NeedsDatabaseKey { get; private set; }

    /// <summary>True when a key file sits in the data folder. Whether it can be read is a separate question: a key
    /// copied from another computer or another Windows account is there but useless, and the operator needs to be
    /// told to bring the original password rather than simply to create a key.</summary>
    public static bool HasDatabaseKeyFile { get; private set; }

    /// <summary>Where the predecessor program kept its records on this computer. A laboratory that moved to a new
    /// desktop arrives with years of requests under that name, and they are the reason the new folder is empty.</summary>
    public static string LegacyDirectory { get; private set; } = string.Empty;
    public static string LegacyDatabasePath { get; private set; } = string.Empty;

    /// <summary>True when the predecessor database is on this computer and is not the very file this program opens.</summary>
    public static bool HasLegacyDatabase { get; private set; }

    /// <summary>True when the predecessor key cannot be unprotected here, so the operator has to type the database
    /// password the old records were sealed with. The same Windows account on the same machine answers this without
    /// asking, because that key is protected the same way this program protects its own.</summary>
    public static bool LegacyPasswordRequired { get; private set; }

    private static readonly object BootGate = new();
    private static string? _connectionString;
    private static string? _laboratoryEntryConnectionString;
    private static string? _keyPath;
    private static string? _databasePath;
    private static string _keyFileName = "database-key.bin";

    /// <summary>A takeover replaces this workstation's database instead of adding to it, so it is done once. The note
    /// is what stops the offer from returning on the next launch, when the imported records may already have grown.</summary>
    private const string ImportMarkerName = "legacy-records-imported.txt";

    private static string ImportMarkerPath => Path.Combine(DataDirectory, ImportMarkerName);

    public static string ConnectionString => Ready(_connectionString);
    public static string LaboratoryEntryConnectionString => Ready(_laboratoryEntryConnectionString);

    public static string Explain(Exception error)
    {
        // The message an operator can act on is the innermost one, because that is where the cause was raised.
        for (var inner = error.InnerException; inner is not null; inner = inner.InnerException) error = inner;
        return error.Message;
    }

    private static string Ready(string? connectionString) => StartupError is { } failure
        ? throw new InvalidOperationException(failure)
        : connectionString!;

    static AppConfig()
    {
        try { Boot(); }
        catch (Exception error) { StartupError = Explain(error); }
    }

    private static void Boot()
    {
        // A re-boot is judged on its own outcome. The services Boot reaches through read the connection string, and that
        // getter quotes this property to explain an earlier failure, which would otherwise refuse the key it just wrote.
        StartupError = null;
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Database keys are protected by the current Windows account.");
        var configPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        if (!File.Exists(configPath))
            throw new FileNotFoundException(
                "The installation on this computer is incomplete: appsettings.json is missing from "
                + $"{AppContext.BaseDirectory}. Copy the whole release folder, including its Assets and Database subfolders.",
                configPath);
        using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
        var root = doc.RootElement;
        var database = root.GetProperty("Database");
        var directory = Path.GetFullPath(Environment.GetEnvironmentVariable("MRHUMEDLIS_DATA_DIRECTORY")
            ?? Environment.ExpandEnvironmentVariables(database.GetProperty("Directory").GetString()!));
        DataDirectory = directory;
        _keyFileName = database.GetProperty("KeyFile").GetString()!;
        // The database this workstation opens is named before the key is read, because a computer with no key yet is
        // exactly the one that needs to be told whether the previous records can be brought in.
        _databasePath = Path.GetFullPath(Path.Combine(directory,
            new SqliteConnectionStringBuilder(root.GetProperty("ConnectionStrings").GetProperty("Default").GetString()!).DataSource));
        ResolveLegacyRecords(directory);
        // Keep the WebView2 profile out of the installation folder so the release directory stays clean and can be read-only.
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(directory, "WebView2"));
        var keyPath = Path.Combine(directory, _keyFileName);
        _keyPath = keyPath;
        HasDatabaseKeyFile = File.Exists(keyPath);
        NeedsDatabaseKey = !HasDatabaseKeyFile;
        if (NeedsDatabaseKey)
            throw new InvalidOperationException(
                $"This computer has no database key yet, so its records cannot be opened. Use \"Set up this computer\" on the login page, "
                + $"or run Database\\SetupDatabase.ps1 inside {AppContext.BaseDirectory} and answer the database password prompt once.");
        var key = UnprotectKey(keyPath);
        try
        {
            string BuildConnectionString(string name)
            {
                var builder = new SqliteConnectionStringBuilder(root.GetProperty("ConnectionStrings").GetProperty(name).GetString()!)
                {
                    Password = Encoding.UTF8.GetString(key),
                    ForeignKeys = true,
                    Pooling = true
                };
                builder.DataSource = Path.GetFullPath(Path.Combine(directory, builder.DataSource));
                return builder.ConnectionString;
            }
            _connectionString = BuildConnectionString("Default");
            _laboratoryEntryConnectionString = BuildConnectionString("LaboratoryEntry");
            PatientIdKey = PatientIdentifier.DeriveKey(key);
            if (!string.Equals(_databasePath, new SqliteConnectionStringBuilder(_connectionString).DataSource, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(_databasePath, new SqliteConnectionStringBuilder(_laboratoryEntryConnectionString).DataSource, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("User and laboratory connections must use the same encrypted database file.");
            Directory.CreateDirectory(directory);
            SqliteDatabase.Initialize(_connectionString);
            DatabaseService.EnsurePermanentAccounts();
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>
    /// Reads this workstation's key. A key that was copied from another computer or another Windows account cannot be
    /// unprotected here, because DPAPI seals it to the account that made it, and that is a deployment step to redo
    /// rather than a fault to report as a cryptographic error.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static byte[] UnprotectKey(string keyPath)
    {
        try { return ProtectedData.Unprotect(File.ReadAllBytes(keyPath), null, DataProtectionScope.CurrentUser); }
        catch (CryptographicException)
        {
            NeedsDatabaseKey = true;
            throw new InvalidOperationException(
                $"The database key at {keyPath} was protected by another Windows account or computer, so this one cannot read it. "
                + "Use \"Set up this computer\" on the login page with the database password this laboratory data was encrypted with.");
        }
    }

    /// <summary>
    /// Finds the records the predecessor program kept on this computer. Its folder is named after the old laboratory and
    /// its key is sealed the same way, so the same Windows account can read that key and the takeover needs no password
    /// from anybody. The folder is only ever inspected here; nothing writes to it, so the previous program goes on
    /// running from it. A deployment that moved the data folder elsewhere sets MRHUMEDLIS_LEGACY_DATA_DIRECTORY.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void ResolveLegacyRecords(string directory)
    {
        LegacyDirectory = Path.GetFullPath(Environment.GetEnvironmentVariable("MRHUMEDLIS_LEGACY_DATA_DIRECTORY")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MSHCMedLIS"));
        LegacyDatabasePath = Path.Combine(LegacyDirectory, "MSHCMedLIS.db");
        HasLegacyDatabase = !string.Equals(LegacyDirectory, directory, StringComparison.OrdinalIgnoreCase)
            && File.Exists(LegacyDatabasePath);
        LegacyPasswordRequired = true;
        if (!HasLegacyDatabase || !File.Exists(Path.Combine(LegacyDirectory, _keyFileName))) return;
        try
        {
            CryptographicOperations.ZeroMemory(ProtectedData.Unprotect(
                File.ReadAllBytes(Path.Combine(LegacyDirectory, _keyFileName)), null, DataProtectionScope.CurrentUser));
            LegacyPasswordRequired = false;
        }
        catch (Exception) { }
    }

    /// <summary>
    /// Why the previous program's records cannot be taken over here, or null when they can. A workstation that already
    /// holds requests of its own is refused rather than merged: the takeover replaces one database file with another,
    /// and work nobody has backed up would disappear without an explanation.
    /// </summary>
    public static string? LegacyImportBlocker()
    {
        if (!HasLegacyDatabase)
            return "This computer holds no laboratory records from the previous program, so there is nothing to bring in.";
        if (File.Exists(ImportMarkerPath))
            return "The previous laboratory records were already brought into this workstation, and they are the ones this program opens.";
        var databasePath = _databasePath;
        if (string.IsNullOrEmpty(databasePath))
            return StartupError ?? "This computer's data folder is not known, so the previous records cannot be brought in here.";
        if (!File.Exists(databasePath)) return null;
        if (_connectionString is null)
            return $"This computer already has a database of its own at {databasePath} and cannot open it, so its records cannot be "
                 + "checked. Use \"Set up this computer\" with the password that database was encrypted with first.";
        try
        {
            return ReadLaboratoryRequestCount(_connectionString) > 0
                ? "This workstation already has laboratory requests of its own. Bringing the previous records in would replace them "
                  + "rather than add to them, so nothing was changed."
                : null;
        }
        catch (Exception error)
        {
            return "This workstation's own records could not be read, so nothing was changed: " + Explain(error);
        }
    }

    /// <summary>How many laboratory requests the database this workstation opens holds, for the login page to confirm
    /// a takeover in the operator's own terms instead of only saying that it worked.</summary>
    public static int CountLaboratoryRequests() => ReadLaboratoryRequestCount(ConnectionString);

    private static int ReadLaboratoryRequestCount(string connectionString)
    {
        using var connection = SqliteDatabase.OpenConnection(connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM laboratoryrequest;";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    /// <summary>
    /// Gives a workstation the database key it is missing, so a new desktop is set up from the login page instead of a
    /// script the operator has to find. The password is sealed to this Windows account exactly as
    /// Database\SetupDatabase.ps1 seals it. A key that this account cannot read is moved aside rather than deleted, and
    /// a failed attempt puts it back, because the records are encrypted with the password and not with the file that
    /// carries it. Returns null once the login page can continue, or the reason to show the operator.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static string? SetUpWorkstation(string databasePassword)
    {
        lock (BootGate)
        {
            if (!NeedsDatabaseKey)
                return "This computer already reads its own database key, so nothing was changed.";
            var directory = DataDirectory;
            var keyPath = _keyPath;
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(keyPath))
                return "This computer's data folder is not known, so it cannot be set up here. Start MRHUMedLIS again.";
            if (string.IsNullOrWhiteSpace(databasePassword))
                return "Enter a database encryption password, then type the same password again to confirm it.";
            var movedAside = keyPath + ".unusable";
            var secret = Encoding.UTF8.GetBytes(databasePassword);
            try
            {
                Directory.CreateDirectory(directory);
                if (File.Exists(keyPath)) File.Move(keyPath, movedAside, overwrite: true);
                var protectedKey = ProtectedData.Protect(secret, null, DataProtectionScope.CurrentUser);
                try
                {
                    using var stream = File.Open(keyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    stream.Write(protectedKey, 0, protectedKey.Length);
                }
                finally { CryptographicOperations.ZeroMemory(protectedKey); }
                Boot();
                NeedsDatabaseKey = false;
                // The unusable key this attempt replaced is worthless now, and leaving it beside the good one only
                // invites the next operator to copy the wrong file.
                try { if (File.Exists(movedAside)) File.Delete(movedAside); } catch (Exception) { }
                return null;
            }
            catch (Exception error)
            {
                var reason = Explain(error);
                if (reason.Contains("not a database", StringComparison.OrdinalIgnoreCase))
                    reason = "The database already on this computer was encrypted with a different password, so this key cannot open it. "
                        + "Enter the password the records were encrypted with, or set up a new database and restore a backup afterwards.";
                try { File.Delete(keyPath); } catch (Exception) { }
                if (File.Exists(movedAside))
                {
                    try { File.Move(movedAside, keyPath, overwrite: true); }
                    catch (Exception restore) { reason += " The key that was moved aside could not be put back: " + Explain(restore); }
                }
                // The login page keeps explaining the workstation after a refused attempt, so the reason stands and the
                // operator is left the same button to try again with the other password.
                StartupError = reason;
                NeedsDatabaseKey = true;
                HasDatabaseKeyFile = File.Exists(keyPath);
                _connectionString = null;
                _laboratoryEntryConnectionString = null;
                return reason;
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }
    }

    /// <summary>
    /// Brings the previous program's records onto this workstation: the old database file is copied into this folder
    /// under the name this program opens and its password is sealed to this Windows account, so a laboratory that moved
    /// to a new desktop keeps the patients it already has. The predecessor folder is only read, and this workstation's
    /// own file is kept beside the new one rather than deleted. The copy is opened and counted before anything here is
    /// moved, so a password that does not fit the old records costs nothing. Returns null once the login page can sign
    /// in against the imported records, or the reason to show the operator.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static string? ImportLegacyRecords(string? legacyDatabasePassword)
    {
        lock (BootGate)
        {
            var blocker = LegacyImportBlocker();
            if (blocker is not null) return blocker;
            var directory = DataDirectory;
            var keyPath = _keyPath;
            var databasePath = _databasePath;
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(keyPath) || string.IsNullOrEmpty(databasePath))
                return "This computer's data folder is not known, so nothing was changed. Start MRHUMedLIS again.";
            var secret = ReadLegacySecret(legacyDatabasePassword);
            if (secret is null)
                return "The previous program sealed its key to another Windows account or computer, so its password is needed. "
                     + "Enter the database password MSHCMedLIS used on this computer.";
            Directory.CreateDirectory(directory);
            var staging = databasePath + ".importing";
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var replacedDatabase = File.Exists(databasePath) ? databasePath + ".replaced-" + stamp : null;
            var replacedKey = File.Exists(keyPath) ? keyPath + ".replaced-" + stamp : null;
            try
            {
                CopyLegacyDatabase(staging);
                // The copy answers first. A password that fits nothing must not cost this workstation its own file, and
                // the count proves the old records are the laboratory's real database rather than an empty shell.
                using (var probe = SqliteDatabase.OpenConnection(ImportConnectionString(staging, secret)))
                {
                    using (var count = probe.CreateCommand())
                    {
                        count.CommandText = "SELECT COUNT(*) FROM laboratoryrequest;";
                        Convert.ToInt32(count.ExecuteScalar());
                    }
                    // Fold the journal into the file being carried so only one file has to move into place.
                    using (var fold = probe.CreateCommand())
                    {
                        fold.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                        fold.ExecuteScalar();
                    }
                }
                SqliteDatabase.Checkpoint();
                // The provider keeps pooled connections open behind the scenes, and Windows will not rename a file one
                // of them holds, so this workstation has to let go of its own database before it is moved aside.
                SqliteConnection.ClearAllPools();
                if (replacedDatabase is not null) MoveAside(databasePath, replacedDatabase);
                if (replacedKey is not null) MoveAside(keyPath, replacedKey);
                File.Move(staging, databasePath);
                SealKey(keyPath, secret);
                Boot();
                File.WriteAllText(ImportMarkerPath,
                    $"The laboratory records of {LegacyDatabasePath} were brought into this workstation on "
                    + $"{DateTime.Now:yyyy-MM-dd HH:mm}. The previous program's own file is untouched there." + Environment.NewLine);
                if (replacedKey is not null)
                {
                    // A key sealed to somebody else is worthless here and only invites the next operator to copy it.
                    try { DeleteAside(replacedKey); } catch (Exception) { }
                }
                NeedsDatabaseKey = false;
                HasDatabaseKeyFile = true;
                return null;
            }
            catch (Exception error)
            {
                var reason = Explain(error);
                if (reason.Contains("not a database", StringComparison.OrdinalIgnoreCase))
                    reason = $"The records at {LegacyDatabasePath} are encrypted with a different password, so they could not be opened. "
                           + "Enter the database password the previous program used.";
                if (RestoreAfterFailedImport(staging, databasePath, replacedDatabase, keyPath, replacedKey) is { } repair)
                    reason += " Restoring this workstation's own files also failed: " + repair;
                if (_connectionString is not null) return reason;
                // A takeover that failed before this computer had anything to lose leaves a keyless folder behind, and
                // the login page has to keep explaining it. A takeover that failed after the restore did not, so the
                // database this workstation already had stays sign-in-able and only the reason is reported.
                StartupError = reason;
                HasDatabaseKeyFile = File.Exists(keyPath);
                NeedsDatabaseKey = !HasDatabaseKeyFile;
                _laboratoryEntryConnectionString = null;
                return reason;
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }
    }

    /// <summary>
    /// The password the previous records are sealed with: this Windows account reads the old key file itself when it can
    /// protect it, which is the case for the usual move to a new desktop on the same login. Otherwise the operator types
    /// it, and a typed password is only ever used to open a copy — it is written to this folder, never to the old one.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static byte[]? ReadLegacySecret(string? typed)
    {
        var legacyKey = Path.Combine(LegacyDirectory, _keyFileName);
        if (File.Exists(legacyKey))
        {
            try
            {
                return ProtectedData.Unprotect(File.ReadAllBytes(legacyKey), null, DataProtectionScope.CurrentUser);
            }
            catch (CryptographicException) { }
        }
        return string.IsNullOrWhiteSpace(typed) ? null : Encoding.UTF8.GetBytes(typed);
    }

    /// <summary>Copies the old database and its journal into this folder. The shared-memory map is left behind on
    /// purpose: it belongs to whichever process wrote it, and SQLite builds a fresh one from the journal.</summary>
    private static void CopyLegacyDatabase(string staging)
    {
        foreach (var suffix in new[] { "", "-wal" })
        {
            var source = LegacyDatabasePath + suffix;
            if (File.Exists(source)) File.Copy(source, staging + suffix, overwrite: true);
        }
    }

    /// <summary>Unpooled, for the copy that is opened once to prove the password before anything is moved.</summary>
    private static string ImportConnectionString(string path, byte[] secret) => new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Password = Encoding.UTF8.GetString(secret),
        ForeignKeys = true,
        Pooling = false,
    }.ConnectionString;

    [SupportedOSPlatform("windows")]
    private static void SealKey(string keyPath, byte[] secret)
    {
        var protectedKey = ProtectedData.Protect(secret, null, DataProtectionScope.CurrentUser);
        try
        {
            using var stream = File.Open(keyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(protectedKey, 0, protectedKey.Length);
        }
        finally { CryptographicOperations.ZeroMemory(protectedKey); }
    }

    private static void MoveAside(string path, string destination)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            if (File.Exists(path + suffix)) File.Move(path + suffix, destination + suffix, overwrite: true);
        }
    }

    private static void DeleteAside(string destination)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            if (File.Exists(destination + suffix)) File.Delete(destination + suffix);
        }
    }

    /// <summary>
    /// Puts this workstation back exactly as it was found when a takeover fails part way through: the copy is thrown
    /// away, the database and key that were moved aside come back, and the boot is tried again so the login page
    /// describes the computer as it now is. Returns the reason the restore itself failed, or null.
    /// </summary>
    private static string? RestoreAfterFailedImport(string staging, string databasePath, string? replacedDatabase,
        string keyPath, string? replacedKey)
    {
        var damage = new List<string>();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { if (File.Exists(staging + suffix)) File.Delete(staging + suffix); }
            catch (Exception error) { damage.Add(Explain(error)); }
        }
        foreach (var (kept, original) in new[] { (replacedDatabase, databasePath), (replacedKey, keyPath) })
        {
            if (kept is null) continue;
            try
            {
                // Whichever half of the pair is in place when the failure lands belongs to the abandoned attempt.
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                {
                    if (File.Exists(original + suffix) && !File.Exists(kept + suffix)) File.Delete(original + suffix);
                    if (File.Exists(kept + suffix)) File.Move(kept + suffix, original + suffix, overwrite: true);
                }
            }
            catch (Exception error) { damage.Add($"{Path.GetFileName(kept)}: {Explain(error)}"); }
        }
        try { Boot(); }
        // A folder that never had a database or key to lose has nothing to boot against, and that is the state the
        // login page was already describing. Only a pair this attempt did move aside owes the operator a complaint.
        catch (Exception error) when (replacedDatabase is not null || replacedKey is not null) { damage.Add(Explain(error)); }
        catch (Exception) { }
        return damage.Count > 0 ? string.Join("; ", damage) : null;
    }
}
