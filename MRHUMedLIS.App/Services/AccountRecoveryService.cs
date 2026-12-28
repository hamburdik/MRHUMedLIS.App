using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

public static class AccountRecoveryService
{
    private const string InvalidCode = "The reset code is invalid or unavailable. Request a new reset through an administrator.";

    public static async Task RequestAsync(string username, string? email = null)
    {
        try
        {
            DatabaseService.ValidateText(username, 50, nameof(username));
            DatabaseService.ValidateText(email, 256, nameof(email), optional: true);
        }
        catch (ArgumentException) { return; }
        email = string.IsNullOrWhiteSpace(email) ? null : email;
        if (DatabaseService.IsPermanentUsername(username)
            || (email is not null && (!System.Net.Mail.MailAddress.TryCreate(email, out var address) || address.Address != email))) return;
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        int userId;
        using (var command = new SqliteCommand("""
            SELECT Id, Username, EmailAddress, AccountStatus FROM Users
            WHERE Username = @username;
            """, connection, transaction))
        {
            command.Parameters.Add("@username", SqliteType.Text, 50).Value = username;
            using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync() || reader.GetString(1) != username
                || (email is not null && reader.GetString(2) != email) || reader.GetString(3) != "Active") return;
            userId = reader.GetInt32(0);
        }
        using (var command = new SqliteCommand("""
            UPDATE PasswordResetRequests SET Status = 'Expired', CodeHash = NULL, CompletedAt = strftime('%Y-%m-%d %H:%M:%f', 'now')
            WHERE UserId = @userId AND Status = 'Approved' AND ExpiresAt <= strftime('%Y-%m-%d %H:%M:%f', 'now');
            """, connection, transaction))
        {
            command.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
            await command.ExecuteNonQueryAsync();
        }
        using (var command = new SqliteCommand("""
            INSERT INTO PasswordResetRequests (UserId)
            SELECT @userId
            WHERE NOT EXISTS (SELECT 1 FROM PasswordResetRequests
                              WHERE UserId = @userId AND Status IN ('Pending', 'Approved'))
            RETURNING Id;
            """, connection, transaction))
        {
            command.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
            var result = await command.ExecuteScalarAsync();
            if (result is not null and not DBNull)
                await AuditService.RecordAsync(connection, transaction, null, "PasswordResetRequested", userId);
        }
        await transaction.CommitAsync();
    }

    public static Task<List<PasswordResetRequest>> GetRequestsAsync(int actorId) =>
        AccountAdminService.WithAdministratorAsync(actorId, async (connection, transaction, _) =>
        {
            using var command = new SqliteCommand("""
                SELECT p.Id, p.UserId, u.Username, r.RoleName,
                    CASE WHEN p.Status = 'Approved' AND p.ExpiresAt <= strftime('%Y-%m-%d %H:%M:%f', 'now') THEN 'Expired' ELSE p.Status END,
                    p.RequestedAt, p.ExpiresAt
                FROM PasswordResetRequests AS p INNER JOIN Users AS u ON u.Id = p.UserId
                INNER JOIN Roles AS r ON r.RoleId = u.RoleId
                ORDER BY p.RequestedAt DESC, p.Id DESC;
                """, connection, transaction);
            var requests = new List<PasswordResetRequest>();
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                requests.Add(new PasswordResetRequest
                {
                    Id = reader.GetInt32(0), UserId = reader.GetInt32(1), Username = reader.GetString(2),
                    RoleName = reader.GetString(3), Status = reader.GetString(4),
                    RequestedAt = DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc),
                    ExpiresAt = reader.IsDBNull(6) ? null : DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc)
                });
            return requests;
        }, readOnly: true);

    public static Task<string> ApproveAsync(int actorId, int requestId) =>
        AccountAdminService.WithAdministratorAsync(actorId, async (connection, transaction, actorRole) =>
        {
            var userId = await AuthorizeRequestAsync(connection, transaction, actorId, actorRole, requestId, requireActive: true);
            var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            using var command = new SqliteCommand("""
                UPDATE PasswordResetRequests SET Status = 'Approved', ApprovedByUserId = @actorId,
                    ApprovedAt = strftime('%Y-%m-%d %H:%M:%f', 'now'), ExpiresAt = strftime('%Y-%m-%d %H:%M:%f', 'now', '+15 minutes'),
                    CodeHash = @hash, FailedAttempts = 0
                WHERE Id = @id AND UserId = @userId AND Status = 'Pending';
                """, connection, transaction);
            command.Parameters.Add("@id", SqliteType.Integer).Value = requestId;
            command.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
            command.Parameters.Add("@actorId", SqliteType.Integer).Value = actorId;
            command.Parameters.Add("@hash", SqliteType.Blob, 32).Value = CodeHash(code);
            if (await command.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Only pending reset requests can be approved.");
            await AuditService.RecordAsync(connection, transaction, actorId, "PasswordResetApproved", userId);
            return code;
        });

    public static Task RejectAsync(int actorId, int requestId) =>
        AccountAdminService.WithAdministratorAsync(actorId, async (connection, transaction, actorRole) =>
        {
            var userId = await AuthorizeRequestAsync(connection, transaction, actorId, actorRole, requestId, requireActive: false);
            using var command = new SqliteCommand("""
                UPDATE PasswordResetRequests SET Status = 'Rejected', CodeHash = NULL, CompletedAt = strftime('%Y-%m-%d %H:%M:%f', 'now')
                WHERE Id = @id AND UserId = @userId AND Status IN ('Pending', 'Approved');
                """, connection, transaction);
            command.Parameters.Add("@id", SqliteType.Integer).Value = requestId;
            command.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
            if (await command.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("This reset request is no longer open.");
            await AuditService.RecordAsync(connection, transaction, actorId, "PasswordResetRejected", userId);
            return true;
        });

    public static async Task CompleteAsync(string username, string code, string newPassword)
    {
        DatabaseService.ValidatePassword(newPassword);
        if (string.IsNullOrWhiteSpace(username) || username.Length > 50 || DatabaseService.IsPermanentUsername(username))
            throw new InvalidOperationException(InvalidCode);
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        int userId;
        using (var command = new SqliteCommand("""
            SELECT Id, Username, AccountStatus FROM Users WHERE Username = @username;
            """, connection, transaction))
        {
            command.Parameters.Add("@username", SqliteType.Text, 50).Value = username;
            using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync() || reader.GetString(1) != username || reader.GetString(2) != "Active")
                throw new InvalidOperationException(InvalidCode);
            userId = reader.GetInt32(0);
        }
        int requestId, attempts;
        byte[] storedHash;
        bool expired;
        using (var command = new SqliteCommand("""
            SELECT Id, CodeHash, FailedAttempts, CASE WHEN ExpiresAt <= strftime('%Y-%m-%d %H:%M:%f', 'now') THEN 1 ELSE 0 END
            FROM PasswordResetRequests
            WHERE UserId = @userId AND Status = 'Approved';
            """, connection, transaction))
        {
            command.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
            using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) throw new InvalidOperationException(InvalidCode);
            requestId = reader.GetInt32(0);
            storedHash = (byte[])reader.GetValue(1);
            attempts = reader.GetInt32(2);
            expired = reader.GetInt32(3) == 1;
        }
        var valid = code is { Length: <= 128 } && CryptographicOperations.FixedTimeEquals(storedHash, CodeHash(code.Trim().ToUpperInvariant()));
        if (expired || attempts >= 5 || !valid)
        {
            var status = expired ? "Expired" : attempts >= 4 ? "Locked" : "Approved";
            using var command = new SqliteCommand("""
                UPDATE PasswordResetRequests SET Status = @status, FailedAttempts = @attempts,
                    CodeHash = CASE WHEN @status = 'Approved' THEN CodeHash ELSE NULL END,
                    CompletedAt = CASE WHEN @status = 'Approved' THEN NULL ELSE strftime('%Y-%m-%d %H:%M:%f', 'now') END
                WHERE Id = @id;
                """, connection, transaction);
            command.Parameters.Add("@id", SqliteType.Integer).Value = requestId;
            command.Parameters.Add("@status", SqliteType.Text, 20).Value = status;
            command.Parameters.Add("@attempts", SqliteType.Integer).Value = expired ? attempts : Math.Min(5, attempts + 1);
            await command.ExecuteNonQueryAsync();
            await AuditService.RecordAsync(connection, transaction, null, expired ? "PasswordResetExpired" : "PasswordResetCodeRejected", userId);
            // Commit failed-attempt accounting before returning the same public error for every invalid code.
            await transaction.CommitAsync();
            throw new InvalidOperationException(InvalidCode);
        }
        var passwordHash = BCrypt.Net.BCrypt.HashPassword(newPassword, workFactor: 12);
        using (var command = new SqliteCommand("""
            UPDATE PasswordResetRequests SET Status = 'Consumed', CodeHash = NULL, CompletedAt = strftime('%Y-%m-%d %H:%M:%f', 'now') WHERE Id = @id;
            UPDATE Users SET PasswordHash = @hash, UpdatedAt = strftime('%Y-%m-%d %H:%M:%f', 'now') WHERE Id = @userId;
            """, connection, transaction))
        {
            command.Parameters.Add("@id", SqliteType.Integer).Value = requestId;
            command.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
            command.Parameters.Add("@hash", SqliteType.Text, 100).Value = passwordHash;
            await command.ExecuteNonQueryAsync();
        }
        await AuditService.RecordAsync(connection, transaction, userId, "PasswordResetCompleted", userId);
        await transaction.CommitAsync();
    }

    private static byte[] CodeHash(string code) => SHA256.HashData(Encoding.UTF8.GetBytes(code));

    private static async Task<int> AuthorizeRequestAsync(SqliteConnection connection, SqliteTransaction transaction,
        int actorId, string actorRole, int requestId, bool requireActive)
    {
        await AccountAdminService.RequireAdministratorTenureAsync(connection, transaction, actorId, actorRole);
        int userId;
        using (var command = new SqliteCommand("SELECT UserId FROM PasswordResetRequests WHERE Id = @id;", connection, transaction))
        {
            command.Parameters.Add("@id", SqliteType.Integer).Value = requestId;
            var result = await command.ExecuteScalarAsync();
            if (result is null or DBNull) throw new InvalidOperationException("Reset request not found.");
            userId = Convert.ToInt32(result);
        }
        var target = await AccountAdminService.ReadTargetAsync(connection, transaction, userId);
        AccountAdminService.RequireManageable(actorRole, target);
        if (requireActive && target.Status != "Active") throw new InvalidOperationException("Only active accounts can reset a password.");
        return userId;
    }
}
