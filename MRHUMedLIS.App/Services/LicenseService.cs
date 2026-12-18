using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace MRHUMedLIS.App.Services;

public enum LicenseStatus { Trial, Active, Expired, Invalid }

/// <summary>Resolved license state for this workstation, ready to display.</summary>
public sealed record WorkstationLicense(
    LicenseStatus Status,
    string DeviceId,
    string ProductId,
    string ComputerName,
    int RemainingDays,
    int Days,
    DateTime? IssuedAt,
    DateTime? ExpiresAt,
    string Detail);

/// <summary>
/// Machine-bound workstation licensing. A license key is the BCrypt hash, at cost 14, of this workstation's
/// Device ID, Product ID and validity period, so an administrator issues it with any BCrypt generator and the
/// same three values re-derive the text the stored key must match. A key issued for another workstation, or for
/// another number of days, never validates — the period is part of the hashed text, so editing it in the stored
/// record invalidates the license rather than extending it.
///
/// The operator's activation window shows the two identifiers and nothing about how a key is built; the text to
/// hash is only ever displayed on the signed-in administrator's Settings page. That deters casual copying and
/// mis-issued keys, but the identifiers themselves are readable on the machine, so this is not a defence against
/// an operator who knows the scheme and generates their own hash.
/// </summary>
public static partial class LicenseService
{
    /// <summary>Product ID used when Windows reports none, so an unprovisioned machine still has a stable identity.</summary>
    public const string FallbackProductId = "MRHU-MEDLIS-1";

    /// <summary>Validity an administrator gets when they do not choose one, counted from the moment the key is entered.</summary>
    public const int LicenseTermDays = 370;

    public const int MinTermDays = 1;
    public const int MaxTermDays = 3650;

    /// <summary>BCrypt cost factor of every license key, matching Rounds (Cost Factor) on the generator.</summary>
    public const int HashRounds = 14;

    private const string SettingKey = "WorkstationLicense";

    // BCrypt stops reading at 72 bytes, so a longer text would silently accept keys for a truncated identity.
    private const int HashTextLimit = 72;

    [GeneratedRegex(@"^(MRHU-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}|[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12})$")]
    private static partial Regex DeviceIdPattern();

    [GeneratedRegex(@"^\$2[aby]\$14\$[./A-Za-z0-9]{53}$")]
    private static partial Regex LicenseKeyPattern();

    /// <summary>The Windows device identity this workstation's keys are hashed from.</summary>
    public static string DeviceId { get; } = ReadWindowsDeviceId() ?? BuildDeviceId();

    /// <summary>The Windows product identifier, which is what Settings shows beside it.</summary>
    public static string ProductId { get; } =
        Normalize(ReadWindowsProductId()) is { Length: > 0 } product ? product : FallbackProductId;

    public static string ComputerName => Environment.MachineName;

    /// <summary>
    /// The text an administrator hashes at cost 14 to issue one key. Kept public so the signed-in administrator's
    /// Settings page can show exactly what the generator must be given, and so a stored key can be re-checked on
    /// every read. Never display it on the operator's activation window.
    /// </summary>
    public static string HashText(string deviceId, string productId, int days)
    {
        var device = Normalize(deviceId);
        var product = Normalize(productId);
        if (!DeviceIdPattern().IsMatch(device))
            throw new ArgumentException("Enter the Device ID shown on the workstation, such as E6C78C82-2CB8-4B4A-A1C9-7A73D54DC4E9.", nameof(deviceId));
        if (product.Length == 0)
            throw new ArgumentException("Enter the Product ID shown on the workstation.", nameof(productId));
        if (days is < MinTermDays or > MaxTermDays)
            throw new ArgumentException($"Validity must be between {MinTermDays} and {MaxTermDays} days.", nameof(days));
        var text = $"{device}|{product}|{days}";
        if (Encoding.UTF8.GetByteCount(text) > HashTextLimit)
            throw new ArgumentException("This Device ID and Product ID are too long to hash together. Shorten the Product ID.");
        return text;
    }

    /// <summary>The hash text for this workstation, for a validity of <paramref name="days"/> days.</summary>
    public static string HashTextForThisDevice(int days = LicenseTermDays) => HashText(DeviceId, ProductId, days);

    /// <summary>True when the text is shaped like a BCrypt hash issued at the policy cost factor.</summary>
    public static bool LicenseKeyAcceptable(string? licenseKey) => LicenseKeyPattern().IsMatch((licenseKey ?? string.Empty).Trim());

    /// <summary>Issues a key exactly as a BCrypt generator does: the hash text at cost 14, with a fresh salt.</summary>
    public static string GenerateKey(string deviceId, string productId, int days) =>
        BCrypt.Net.BCrypt.HashPassword(HashText(deviceId, productId, days), workFactor: HashRounds);

    /// <summary>
    /// Reads and verifies the stored license. Never call on the UI thread: verification runs a cost-14 BCrypt
    /// hash, and an unverified or copied record must not be able to sign a machine in.
    /// </summary>
    public static async Task<WorkstationLicense> ReadAsync()
    {
        var record = await ReadRecordAsync();
        return await ResolveAsync(record);
    }

    /// <summary>Activates this workstation. The key must have been hashed from this machine and this validity.</summary>
    public static async Task ActivateAsync(string licenseKey, int days = LicenseTermDays)
    {
        var entered = (licenseKey ?? string.Empty).Trim();
        if (entered.Length == 0)
            throw new InvalidOperationException("Paste the license key issued for this workstation.");
        // The operator is told what to do, never how a key is built: this window is reachable before sign-in.
        if (!LicenseKeyPattern().IsMatch(entered))
            throw new InvalidOperationException(
                "This is not the license key issued for this workstation. Paste the whole key exactly as your "
                + $"system administrator sent it ({entered.Length} characters entered).");

        var hashText = HashText(DeviceId, ProductId, days);
        var accepted = await Task.Run(() => Verify(entered, hashText));
        if (!accepted)
            throw new InvalidOperationException(
                "This license key was not issued for this workstation, or not for this validity.\n\n"
                + $"Device ID: {DeviceId}\nProduct ID: {ProductId}\nValidity: {days} days\n\n"
                + "Send these three values to your system administrator and ask for a new key.");

        var issued = DateTime.Now;
        var payload = JsonSerializer.Serialize(new LicenseRecord(DeviceId, ProductId, entered, issued, issued.AddDays(days), days));

        using var connection = new SqliteConnection(AppConfig.ConnectionString);
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        using (var command = new SqliteCommand("""
            INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES (@key, @value)
            ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
            """, connection, transaction))
        {
            command.Parameters.Add("@key", SqliteType.Text).Value = SettingKey;
            command.Parameters.Add("@value", SqliteType.Text).Value = payload;
            await command.ExecuteNonQueryAsync();
        }
        await AuditService.RecordAsync(connection, transaction, null, "Workstation license activated",
            details: $"{DeviceId} • {ProductId} • {days} days • valid to {issued.AddDays(days):yyyy-MM-dd}");
        await transaction.CommitAsync();
    }

    /// <summary>Superuser override: clears this workstation's license so it returns to the trial clock.</summary>
    public static async Task DeactivateAsync(int actorId)
    {
        using var connection = new SqliteConnection(AppConfig.ConnectionString);
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizePermanentSuperuserAsync(connection, transaction, actorId);
        using (var command = new SqliteCommand("DELETE FROM ApplicationSettings WHERE SettingKey = @key;", connection, transaction))
        {
            command.Parameters.Add("@key", SqliteType.Text).Value = SettingKey;
            await command.ExecuteNonQueryAsync();
        }
        await AuditService.RecordAsync(connection, transaction, actorId, "Workstation license removed", details: DeviceId);
        await transaction.CommitAsync();
    }

    private static async Task<WorkstationLicense> ResolveAsync(LicenseRecord? record)
    {
        var trialDays = DemoLicense.DaysRemaining();
        if (record is null)
            return new WorkstationLicense(trialDays > 0 ? LicenseStatus.Trial : LicenseStatus.Expired,
                DeviceId, ProductId, ComputerName, trialDays, 0, null, null,
                trialDays > 0 ? "Trial Period" : "The trial period ended.");

        if (record.DeviceId != DeviceId || record.ProductId != ProductId)
            return Invalid(record, $"This license was issued for {record.DeviceId}, not {DeviceId}.");

        // Read back with the same rule the key is entered with: an edited cost factor or a missing hash is a
        // tampered record, never a cheaper key that still proves the identity.
        if (!LicenseKeyAcceptable(record.LicenseHash))
            return Invalid(record, "The stored license record is not a valid key for this workstation.");

        var verified = await Task.Run(() =>
        {
            try { return Verify(record.LicenseHash, HashText(record.DeviceId, record.ProductId, record.Days)); }
            catch (ArgumentException) { return false; }
        });
        if (!verified)
            return Invalid(record, "The stored license record does not match this workstation, its Product ID or its validity period.");

        var remaining = Math.Max(0, (record.ExpiresAt.Date - DateTime.Today).Days);
        return remaining > 0
            ? new WorkstationLicense(LicenseStatus.Active, DeviceId, ProductId, ComputerName, remaining, record.Days,
                record.IssuedAt, record.ExpiresAt, "Active")
            : new WorkstationLicense(LicenseStatus.Expired, DeviceId, ProductId, ComputerName, 0, record.Days,
                record.IssuedAt, record.ExpiresAt, $"The license expired on {record.ExpiresAt:yyyy-MM-dd}.");
    }

    private static WorkstationLicense Invalid(LicenseRecord record, string detail) =>
        new(LicenseStatus.Invalid, DeviceId, ProductId, ComputerName, 0, record.Days, record.IssuedAt, record.ExpiresAt, detail);

    // The stored key is already a BCrypt hash, so it doubles as the seal: only the hashed text is ever compared.
    private static bool Verify(string licenseKey, string hashText)
    {
        try { return BCrypt.Net.BCrypt.Verify(hashText, licenseKey); }
        catch (BCrypt.Net.SaltParseException) { return false; }
    }

    private static async Task<LicenseRecord?> ReadRecordAsync()
    {
        using var connection = new SqliteConnection(AppConfig.ConnectionString);
        await connection.OpenAsync();
        using var command = new SqliteCommand("SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;", connection);
        command.Parameters.Add("@key", SqliteType.Text).Value = SettingKey;
        var stored = await command.ExecuteScalarAsync() as string;
        if (string.IsNullOrWhiteSpace(stored)) return null;
        try { return JsonSerializer.Deserialize<LicenseRecord>(stored); }
        catch (JsonException) { return null; }
    }

    private static string Normalize(string? value) => (value ?? string.Empty).Trim().ToUpperInvariant();

    private static string BuildDeviceId()
    {
        var seed = Environment.MachineName + "|" + (ReadMachineGuid() ?? string.Empty);
        var hex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)), 0, 6);
        return $"MRHU-{hex[..4]}-{hex[4..8]}-{hex[8..12]}";
    }

    private static string? ReadWindowsDeviceId()
    {
        var guid = ReadMachineGuid()?.Trim().ToUpperInvariant();
        return guid is not null && DeviceIdPattern().IsMatch(guid) ? guid : null;
    }

    private static string? ReadMachineGuid() => ReadLocalMachineValue(@"SOFTWARE\Microsoft\Cryptography", "MachineGuid");

    private static string? ReadWindowsProductId() => ReadLocalMachineValue(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "ProductId");

    private static string? ReadLocalMachineValue(string path, string name)
    {
        // Linked into the platform-neutral test project, where the registry APIs are not available at all.
        if (!OperatingSystem.IsWindows()) { return null; }
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(path);
            return key?.GetValue(name) as string;
        }
        catch (Exception) { return null; }
    }

    private sealed record LicenseRecord(string DeviceId, string ProductId, string LicenseHash,
        DateTime IssuedAt, DateTime ExpiresAt, int Days);
}
