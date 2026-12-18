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
    DateTime? IssuedAt,
    DateTime? ExpiresAt,
    string Detail);

/// <summary>
/// Machine-bound workstation licensing. A license key is derived from the workstation's Device ID and the
/// Product ID, so a key handed to another computer never validates. The accepted key is sealed into the
/// database as a BCrypt hash at cost 16 rather than stored in clear text, and re-deriving the key on every
/// read is what proves the stored record still belongs to this machine.
///
/// The derivation secret travels inside the executable, so this binds a license to a workstation and deters
/// casual copying; it is not a defence against someone who disassembles the program.
/// </summary>
public static partial class LicenseService
{
    public const string ProductId = "MRHU-MEDLIS-1";

    /// <summary>Days an activated license stays valid, counted from the moment it is entered.</summary>
    public const int LicenseTermDays = 365;

    /// <summary>BCrypt cost factor for the stored license seal, matching the vendor key generator.</summary>
    public const int HashRounds = 16;

    private const string SettingKey = "WorkstationLicense";
    private const string KeyPepper = "mRhu-medl1s/0f2b9c4ad7e13685b2c9d04af71e63b8";

    // Crockford base32: no I, L, O or U so a transcribed key cannot be misread.
    private const string KeyAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    [GeneratedRegex(@"^MRHU-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}$")]
    private static partial Regex DeviceIdPattern();

    public static string DeviceId { get; } = BuildDeviceId();

    public static string ComputerName => Environment.MachineName;

    /// <summary>Derives the license key an administrator issues for one workstation.</summary>
    public static string GenerateKey(string deviceId, string productId)
    {
        var device = (deviceId ?? string.Empty).Trim().ToUpperInvariant();
        var product = (productId ?? string.Empty).Trim().ToUpperInvariant();
        if (!DeviceIdPattern().IsMatch(device))
            throw new ArgumentException("Enter a Device ID shaped like MRHU-8F2A-91BC-7D30.", nameof(deviceId));
        if (product.Length == 0)
            throw new ArgumentException("A Product ID is required.", nameof(productId));
        return DeriveKey(device, product);
    }

    /// <summary>The key that activates this workstation right now, shown with its separators.</summary>
    public static string ExpectedKeyForThisDevice() => DeriveKey(DeviceId, ProductId);

    // Operators paste keys with or without dashes, so the seal is always taken over the compact form.
    private static string SealedKey() => NormalizeKey(ExpectedKeyForThisDevice());

    /// <summary>
    /// Reads and verifies the stored license. Never call on the UI thread: verification runs a cost-16 BCrypt
    /// hash, and an unverified or copied record must not be able to sign a machine in.
    /// </summary>
    public static async Task<WorkstationLicense> ReadAsync()
    {
        var record = await ReadRecordAsync();
        return await ResolveAsync(record);
    }

    /// <summary>Activates this workstation. The key must have been issued for this exact Device ID.</summary>
    public static async Task ActivateAsync(string licenseKey)
    {
        var entered = NormalizeKey(licenseKey);
        if (entered.Length == 0)
            throw new InvalidOperationException("Enter the 16-character license key issued for this workstation.");
        if (entered.Length != 16)
            throw new InvalidOperationException("A license key has 16 characters, shown as four groups of four.");

        var expected = SealedKey();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(entered), Encoding.UTF8.GetBytes(expected)))
            throw new InvalidOperationException(
                $"This license key was not issued for this workstation.\n\nDevice ID: {DeviceId}\nProduct ID: {ProductId}");

        var seal = await Task.Run(() => BCrypt.Net.BCrypt.HashPassword(expected, workFactor: HashRounds));
        var issued = DateTime.Now;
        var payload = JsonSerializer.Serialize(new LicenseRecord(DeviceId, ProductId, seal, issued, issued.AddDays(LicenseTermDays)));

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
            details: $"{DeviceId} • {ProductId} • valid to {issued.AddDays(LicenseTermDays):yyyy-MM-dd}");
        await transaction.CommitAsync();
    }

    /// <summary>Superuser override: clears this workstation's license so it returns to the trial clock.</summary>
    public static async Task DeactivateAsync(int actorId)
    {
        using var connection = new SqliteConnection(AppConfig.ConnectionString);
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizeSettingsAsync(connection, transaction, actorId);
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
                DeviceId, ProductId, ComputerName, trialDays, null, null,
                trialDays > 0 ? "Trial Period" : "The trial period ended.");

        if (record.DeviceId != DeviceId || record.ProductId != ProductId)
            return Invalid(record, $"This license was issued for {record.DeviceId}, not {DeviceId}.");

        var verified = await Task.Run(() =>
        {
            try { return BCrypt.Net.BCrypt.Verify(SealedKey(), record.LicenseHash); }
            catch (BCrypt.Net.SaltParseException) { return false; }
        });
        if (!verified)
            return Invalid(record, "The stored license record does not match this workstation.");

        var remaining = Math.Max(0, (record.ExpiresAt.Date - DateTime.Today).Days);
        return remaining > 0
            ? new WorkstationLicense(LicenseStatus.Active, DeviceId, ProductId, ComputerName, remaining,
                record.IssuedAt, record.ExpiresAt, "Active")
            : new WorkstationLicense(LicenseStatus.Expired, DeviceId, ProductId, ComputerName, 0,
                record.IssuedAt, record.ExpiresAt, $"The license expired on {record.ExpiresAt:yyyy-MM-dd}.");
    }

    private static WorkstationLicense Invalid(LicenseRecord record, string detail) =>
        new(LicenseStatus.Invalid, DeviceId, ProductId, ComputerName, 0, record.IssuedAt, record.ExpiresAt, detail);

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

    private static string DeriveKey(string deviceId, string productId)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(KeyPepper));
        var digest = hmac.ComputeHash(Encoding.UTF8.GetBytes(deviceId + "|" + productId));
        return FormatGroups(digest.AsSpan(0, 10));
    }

    private static string FormatGroups(ReadOnlySpan<byte> source)
    {
        var builder = new StringBuilder(19);
        for (var group = 0; group < 4; group++)
        {
            if (group > 0) builder.Append('-');
            for (var index = 0; index < 4; index++)
            {
                var bit = (group * 4 + index) * 5;
                var value = 0;
                for (var offset = 0; offset < 5; offset++)
                {
                    var position = bit + offset;
                    value = (value << 1) | ((source[position / 8] >> (7 - position % 8)) & 1);
                }
                builder.Append(KeyAlphabet[value]);
            }
        }
        return builder.ToString();
    }

    private static string NormalizeKey(string? key) =>
        string.Concat((key ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant));

    private static string BuildDeviceId()
    {
        var hex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(MachineSeed())), 0, 6);
        return $"MRHU-{hex[..4]}-{hex[4..8]}-{hex[8..12]}";
    }

    // The Windows machine GUID survives a rename, so the identifier follows the computer rather than its name.
    private static string MachineSeed()
    {
        var guid = ReadMachineGuid();
        return guid is null ? Environment.MachineName : Environment.MachineName + "|" + guid;
    }

    private static string? ReadMachineGuid()
    {
        // Linked into the platform-neutral test project, where the registry APIs are not available at all.
        if (!OperatingSystem.IsWindows()) { return null; }
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            return key?.GetValue("MachineGuid") as string;
        }
        catch (Exception) { return null; }
    }

    private sealed record LicenseRecord(string DeviceId, string ProductId, string LicenseHash,
        DateTime IssuedAt, DateTime ExpiresAt);
}
