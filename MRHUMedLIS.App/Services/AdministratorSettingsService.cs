using Microsoft.Data.Sqlite;

namespace MRHUMedLIS.App.Services;

public static class AdministratorSettingsService
{
    private const string PdfDirectoryKey = "PdfOutputDirectory";
    private const string MonitoringColumnsKey = "LaboratoryMonitoringColumns";
    private const string OverdueAlertedKey = "LaboratoryOverdueAlertedEntries";

    // Reports file away under the operator's own Documents folder, so a shared machine keeps each profile apart.
    public static string DefaultSaveDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MRHUMedLIS");

    public static string EnsureDefaultSaveDirectory()
    {
        Directory.CreateDirectory(DefaultSaveDirectory);
        return DefaultSaveDirectory;
    }

    public static async Task<bool> CanAccessAsync(int actorId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        return await AuditService.CanAccessSettingsAsync(connection, null, actorId);
    }

    /// <summary>Revoking a workstation license and permanently deleting saved records both stay with the seeded accounts
    /// even though the rest of Settings is shared with administrators.</summary>
    public static async Task<bool> IsPermanentSuperuserAsync(int actorId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        return await AuditService.IsPermanentSuperuserAsync(connection, null, actorId);
    }

    /// <summary>Both vendor tabs carry the license generator and the workstation wordings, so they open for that account alone.</summary>
    public static async Task<bool> IsSuperAdminAsync(int actorId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        return await AuditService.IsSuperAdminAsync(connection, null, actorId);
    }

    public static async Task AuthorizeSuperAdminAsync(int actorId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        await AuditService.AuthorizeSuperAdminAsync(connection, null, actorId);
    }

    public static async Task AuthorizeAsync(int actorId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        await AuditService.AuthorizeSettingsAsync(connection, null, actorId);
    }

    public static async Task<string> GetPdfDirectoryAsync(int actorId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        using var command = new SqliteCommand("SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;", connection, transaction);
        command.Parameters.Add("@key", SqliteType.Text).Value = PdfDirectoryKey;
        var directory = await command.ExecuteScalarAsync() as string;
        await transaction.CommitAsync();
        // The stored folder is an absolute path chosen on the computer that set it, so a database carried to another
        // desktop names a folder that is not there. Reports then file themselves into this account's own folder,
        // which is the one the settings page shows as in use.
        return directory is { Length: > 0 } stored && Directory.Exists(stored) ? stored : DefaultSaveDirectory;
    }

    public static Task SavePdfDirectoryAsync(int actorId, string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("Select an absolute PDF folder path.", nameof(directory));
        var fullPath = Path.GetFullPath(directory);
        if (!Directory.Exists(fullPath)) throw new DirectoryNotFoundException("The selected PDF folder is not available. Select an existing folder.");
        return AccountAdminService.WithAdministratorAsync(actorId, async (connection, transaction, _) =>
        {
            await AuditService.AuthorizeSettingsAsync(connection, transaction, actorId);
            using var command = new SqliteCommand("""
                INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES (@key, @directory)
                ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
                """, connection, transaction);
            command.Parameters.Add("@key", SqliteType.Text).Value = PdfDirectoryKey;
            command.Parameters.Add("@directory", SqliteType.Text).Value = fullPath;
            await command.ExecuteNonQueryAsync();
            await AuditService.RecordAsync(connection, transaction, actorId, "PdfSaveFolderUpdated");
            return true;
        });
    }

    public static Task ResetPdfDirectoryAsync(int actorId) => AccountAdminService.WithAdministratorAsync(actorId, async (connection, transaction, _) =>
    {
        await AuditService.AuthorizeSettingsAsync(connection, transaction, actorId);
        using var command = new SqliteCommand("DELETE FROM ApplicationSettings WHERE SettingKey = @key;", connection, transaction);
        command.Parameters.Add("@key", SqliteType.Text).Value = PdfDirectoryKey;
        await command.ExecuteNonQueryAsync();
        await AuditService.RecordAsync(connection, transaction, actorId, "PdfSaveFolderReset");
        return true;
    });

    // Monitoring columns are a display preference for any laboratory staff member, so they stay outside the
    // administrator-only settings flow and are remembered per machine.
    public static async Task<bool> GetMonitoringColumnsAsync(int actorId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        using var command = new SqliteCommand("SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;", connection, transaction);
        command.Parameters.Add("@key", SqliteType.Text).Value = MonitoringColumnsKey;
        var value = await command.ExecuteScalarAsync() as string;
        await transaction.CommitAsync();
        return value is null || value == "1";
    }

    public static async Task SaveMonitoringColumnsAsync(int actorId, bool visible)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        using var command = new SqliteCommand("""
            INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES (@key, @visible)
            ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
            """, connection, transaction);
        command.Parameters.Add("@key", SqliteType.Text).Value = MonitoringColumnsKey;
        command.Parameters.Add("@visible", SqliteType.Text).Value = visible ? "1" : "0";
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    // The overdue ledger is machine-wide like the column preference: one alert per request per desktop, kept
    // across restarts so relaunching does not repeat notifications the operator has already seen.
    public static async Task<List<int>> GetOverdueAlertedEntriesAsync(int actorId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        using var command = new SqliteCommand("SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;", connection, transaction);
        command.Parameters.Add("@key", SqliteType.Text).Value = OverdueAlertedKey;
        var value = await command.ExecuteScalarAsync() as string;
        await transaction.CommitAsync();
        return OverdueAlerts.Parse(value);
    }

    public static async Task SaveOverdueAlertedEntriesAsync(int actorId, IEnumerable<int> entryIds)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        using var command = new SqliteCommand("""
            INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES (@key, @ids)
            ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
            """, connection, transaction);
        command.Parameters.Add("@key", SqliteType.Text).Value = OverdueAlertedKey;
        command.Parameters.Add("@ids", SqliteType.Text).Value = OverdueAlerts.Serialize(entryIds);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }
}
