using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MRHUMedLIS.App.Services;

public static class AppConfig
{
    public static string ConnectionString { get; }
    public static string LaboratoryEntryConnectionString { get; }
    public static string DataDirectory { get; private set; } = string.Empty;

    /// <summary>Scrambles Patient ID serials. Derived from, but never equal to, the database encryption key.</summary>
    public static byte[] PatientIdKey { get; private set; } = [];

    static AppConfig()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Database keys are protected by the current Windows account.");
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        var database = root.GetProperty("Database");
        var directory = Path.GetFullPath(Environment.GetEnvironmentVariable("MRHUMEDLIS_DATA_DIRECTORY")
            ?? Environment.ExpandEnvironmentVariables(database.GetProperty("Directory").GetString()!));
        DataDirectory = directory;
        // Keep the WebView2 profile out of the installation folder so the release directory stays clean and can be read-only.
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(directory, "WebView2"));
        var keyPath = Path.Combine(directory, database.GetProperty("KeyFile").GetString()!);
        if (!File.Exists(keyPath))
            throw new InvalidOperationException("Run Database/SetupDatabase.ps1 with the database encryption password before signing in.");
        var key = ProtectedData.Unprotect(File.ReadAllBytes(keyPath), null, DataProtectionScope.CurrentUser);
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
            ConnectionString = BuildConnectionString("Default");
            LaboratoryEntryConnectionString = BuildConnectionString("LaboratoryEntry");
            PatientIdKey = PatientIdentifier.DeriveKey(key);
            if (!string.Equals(new SqliteConnectionStringBuilder(ConnectionString).DataSource,
                new SqliteConnectionStringBuilder(LaboratoryEntryConnectionString).DataSource, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("User and laboratory connections must use the same encrypted database file.");
            Directory.CreateDirectory(directory);
            SqliteDatabase.Initialize(ConnectionString);
            DatabaseService.EnsurePermanentAccounts();
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
