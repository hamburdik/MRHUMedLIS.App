using Microsoft.Data.Sqlite;

namespace MSHCMedLIS.App.Services;

public static class AdministratorSettingsService
{
    private const string PdfDirectoryKey = "PdfOutputDirectory";

    // Reports file away under the operator's own Documents folder, so a shared machine keeps each profile apart.
    public static string DefaultSaveDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MSHCMedLIS");

    public static string EnsureDefaultSaveDirectory()
    {
        Directory.CreateDirectory(DefaultSaveDirectory);
        return DefaultSaveDirectory;
    }

    public static async Task<bool> CanAccessAsync(int actorId)
    {
        using var connection = new SqliteConnection(AppConfig.ConnectionString);
        await connection.OpenAsync();
        return await AuditService.CanAccessSettingsAsync(connection, null, actorId);
    }

    public static async Task AuthorizeAsync(int actorId)
    {
        using var connection = new SqliteConnection(AppConfig.ConnectionString);
        await connection.OpenAsync();
        await AuditService.AuthorizeSettingsAsync(connection, null, actorId);
    }

    public static async Task<string> GetPdfDirectoryAsync(int actorId)
    {
        using var connection = new SqliteConnection(AppConfig.ConnectionString);
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        using var command = new SqliteCommand("SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;", connection, transaction);
        command.Parameters.Add("@key", SqliteType.Text).Value = PdfDirectoryKey;
        var directory = await command.ExecuteScalarAsync() as string;
        await transaction.CommitAsync();
        return directory ?? DefaultSaveDirectory;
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
}
