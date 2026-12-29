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

    private static readonly object BootGate = new();
    private static string? _connectionString;
    private static string? _laboratoryEntryConnectionString;
    private static string? _keyPath;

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
        // Keep the WebView2 profile out of the installation folder so the release directory stays clean and can be read-only.
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(directory, "WebView2"));
        var keyPath = Path.Combine(directory, database.GetProperty("KeyFile").GetString()!);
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
            if (!string.Equals(new SqliteConnectionStringBuilder(_connectionString).DataSource,
                new SqliteConnectionStringBuilder(_laboratoryEntryConnectionString).DataSource, StringComparison.OrdinalIgnoreCase))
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
}
