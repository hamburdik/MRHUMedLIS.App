using Microsoft.Data.Sqlite;

namespace MRHUMedLIS.App.Services;

public static class EntryDraftService
{
    public static Task SaveAsync(int userId, string payload) => RunAsync(userId, async (connection, transaction) =>
    {
        if (string.IsNullOrWhiteSpace(payload)) throw new ArgumentException("A draft payload is required.", nameof(payload));
        using var command = new SqliteCommand("""
            INSERT INTO AccountEntryDraft (UserId, Payload, UpdatedAt)
            VALUES (@userId, @payload, strftime('%Y-%m-%d %H:%M:%f', 'now'))
            ON CONFLICT (UserId) DO UPDATE SET Payload = excluded.Payload, UpdatedAt = excluded.UpdatedAt;
            """, connection, transaction);
        command.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
        command.Parameters.Add("@payload", SqliteType.Text).Value = payload;
        return await command.ExecuteNonQueryAsync();
    });

    public static Task<string?> LoadAsync(int userId) => RunAsync(userId, async (connection, transaction) =>
    {
        using var command = new SqliteCommand("SELECT Payload FROM AccountEntryDraft WHERE UserId = @userId;", connection, transaction);
        command.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
        return await command.ExecuteScalarAsync() as string;
    });

    public static Task DeleteAsync(int userId) => RunAsync(userId, async (connection, transaction) =>
    {
        using var command = new SqliteCommand("DELETE FROM AccountEntryDraft WHERE UserId = @userId;", connection, transaction);
        command.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
        await command.ExecuteNonQueryAsync();
        return (string?)null;
    });

    public static async Task SaveOnSignOutAsync(AccountSession session, string? payload)
    {
        session.VerifyCurrent();
        using var connection = new SqliteConnection(AppConfig.LaboratoryEntryConnectionString);
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        session.VerifyCurrent();
        // A revoked account may preserve existing work while leaving, but still cannot load drafts or submit results.
        using var command = new SqliteCommand(payload is null
            ? "DELETE FROM AccountEntryDraft WHERE UserId = @userId;"
            : """
                INSERT INTO AccountEntryDraft (UserId, Payload, UpdatedAt)
                VALUES (@userId, @payload, strftime('%Y-%m-%d %H:%M:%f', 'now'))
                ON CONFLICT (UserId) DO UPDATE SET Payload = excluded.Payload, UpdatedAt = excluded.UpdatedAt;
                """, connection, transaction);
        command.Parameters.AddWithValue("@userId", session.UserId);
        if (payload is not null)
        {
            if (string.IsNullOrWhiteSpace(payload)) throw new ArgumentException("A draft payload is required.", nameof(payload));
            command.Parameters.AddWithValue("@payload", payload);
        }
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    private static async Task<T> RunAsync<T>(int userId, Func<SqliteConnection, SqliteTransaction, Task<T>> action)
    {
        if (userId <= 0) throw new ArgumentException("A positive account ID is required.", nameof(userId));
        using var connection = new SqliteConnection(AppConfig.LaboratoryEntryConnectionString);
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, userId);
        var result = await action(connection, transaction);
        await transaction.CommitAsync();
        return result;
    }
}
