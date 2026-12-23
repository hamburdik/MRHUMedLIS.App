using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

public static class AccountAdminService
{
    public static async Task<List<User>> GetUsersAsync(int actorId, string search = "")
    {
        DatabaseService.ValidateText(search, 256, nameof(search), optional: true);
        return await WithAdministratorAsync(actorId, async (connection, transaction, _) =>
        {
            using var command = new SqliteCommand("""
                SELECT u.Id, u.Username, u.FirstName, u.MiddleName, u.LastName, u.EmailAddress,
                       '', u.RoleId, r.RoleName, u.AccountStatus, u.PrcLicenseNumber
                FROM Users AS u LEFT JOIN Roles AS r ON r.RoleId = u.RoleId
                WHERE @search = '' OR instr(u.Username, @search) > 0 OR instr(u.FirstName, @search) > 0
                    OR instr(u.LastName, @search) > 0 OR instr(u.EmailAddress, @search) > 0
                    OR instr(r.RoleName, @search) > 0 OR instr(u.AccountStatus, @search) > 0
                ORDER BY u.Username;
                """, connection, transaction);
            command.Parameters.Add("@search", SqliteType.Text, 256).Value = search ?? string.Empty;
            var users = new List<User>();
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) users.Add(DatabaseService.MapUser(reader));
            return users;
        }, readOnly: true);
    }

    public static async Task<int> CreateUserAsync(int actorId, User user, string initialPassword)
    {
        DatabaseService.ValidateUser(user);
        DatabaseService.ValidatePassword(initialPassword);
        if (DatabaseService.IsPermanentUsername(user.Username)) throw new InvalidOperationException("This username is reserved.");
        var hash = BCrypt.Net.BCrypt.HashPassword(initialPassword, workFactor: 12);
        return await WithAdministratorAsync(actorId, async (connection, transaction, actorRole) =>
        {
            var role = await RoleAsync(connection, transaction, user.RoleId);
            if (role == AccountRoles.Superuser) throw new InvalidOperationException("New superuser accounts cannot be created.");
            RequireTargetPermission(actorRole, role);
            using var command = new SqliteCommand("""
                INSERT INTO Users (Username, FirstName, MiddleName, LastName, EmailAddress, PasswordHash, RoleId, AccountStatus, PrcLicenseNumber)
                VALUES (@username, @firstName, @middleName, @lastName, @email, @hash, @roleId, 'Active', @prcLicenseNumber)
                RETURNING Id;
                """, connection, transaction);
            DatabaseService.AddUserParameters(command, user);
            command.Parameters.Add("@hash", SqliteType.Text, 100).Value = hash;
            var result = await command.ExecuteScalarAsync();
            if (result is null or DBNull) throw new InvalidOperationException("Account creation did not return an ID.");
            var id = Convert.ToInt32(result);
            await AuditService.RecordAsync(connection, transaction, actorId, "AccountCreated", id);
            return id;
        });
    }

    public static async Task UpdateUserAsync(int actorId, User user)
    {
        DatabaseService.ValidateUser(user);
        await WithAdministratorAsync(actorId, async (connection, transaction, actorRole) =>
        {
            var target = await ReadTargetAsync(connection, transaction, user.Id);
            RequireManageable(actorRole, target);
            var newRole = await RoleAsync(connection, transaction, user.RoleId);
            RequireTargetPermission(actorRole, newRole);
            if (actorId == user.Id && newRole != target.RoleName)
                throw new InvalidOperationException("You cannot change your own privileges.");
            if (newRole == AccountRoles.Superuser && target.RoleName != AccountRoles.Superuser)
                throw new InvalidOperationException("New superuser accounts cannot be created.");
            if (DatabaseService.IsPermanentUsername(user.Username)) throw new InvalidOperationException("This username is reserved.");
            using var command = new SqliteCommand("""
                UPDATE Users SET Username = @username, FirstName = @firstName, MiddleName = @middleName,
                    LastName = @lastName, EmailAddress = @email, RoleId = @roleId, PrcLicenseNumber = @prcLicenseNumber,
                    UpdatedAt = strftime('%Y-%m-%d %H:%M:%f', 'now')
                WHERE Id = @id;
                """, connection, transaction);
            DatabaseService.AddUserParameters(command, user);
            command.Parameters.Add("@id", SqliteType.Integer).Value = user.Id;
            await command.ExecuteNonQueryAsync();
            await CancelRecoveryAsync(connection, transaction, user.Id);
            await AuditService.RecordAsync(connection, transaction, actorId, "AccountUpdated", user.Id);
            return true;
        });
    }

    public static Task ApproveUserAsync(int actorId, int userId) =>
        WithAdministratorAsync(actorId, async (connection, transaction, actorRole) =>
        {
            var target = await ReadTargetAsync(connection, transaction, userId);
            RequireManageable(actorRole, target);
            if (target.Status != "Pending") throw new InvalidOperationException("Only pending accounts can be approved.");
            await ChangeStatusAsync(connection, transaction, userId, "Active");
            await AuditService.RecordAsync(connection, transaction, actorId, "AccountApproved", userId);
            return true;
        });

    public static Task SetActiveAsync(int actorId, int userId, bool active) =>
        WithAdministratorAsync(actorId, async (connection, transaction, actorRole) =>
        {
            var target = await ReadTargetAsync(connection, transaction, userId);
            RequireManageable(actorRole, target);
            if (actorId == userId && !active) throw new InvalidOperationException("You cannot deactivate your own account.");
            if (target.Status == "Pending") throw new InvalidOperationException("Pending accounts must be approved first.");
            var status = active ? "Active" : "Inactive";
            if (target.Status == status) return false;
            await ChangeStatusAsync(connection, transaction, userId, status);
            await CancelRecoveryAsync(connection, transaction, userId);
            await AuditService.RecordAsync(connection, transaction, actorId, active ? "AccountActivated" : "AccountDeactivated", userId);
            return true;
        });

    public static async Task DeleteUserAsync(int actorId, int userId, string expectedUsername)
    {
        FileStream? sessionLease = null;
        try
        {
            await WithAdministratorAsync(actorId, async (connection, transaction, actorRole) =>
            {
                await AuditService.AuthorizePermanentSuperuserAsync(connection, transaction, actorId, "delete a user account");
                var target = await ReadTargetAsync(connection, transaction, userId);
                RequireManageable(actorRole, target);
                if (actorId == userId) throw new InvalidOperationException("You cannot delete your own account.");
                if (target.RoleName == AccountRoles.Superuser)
                    throw new InvalidOperationException("Superuser accounts cannot be deleted.");
                if (!string.Equals(target.Username, expectedUsername, StringComparison.Ordinal))
                    throw new InvalidOperationException("The account changed. Reload and confirm the exact username before deleting.");
                sessionLease = AccountSession.AcquireLease(userId);
                using var command = new SqliteCommand("""
                    INSERT INTO DeletedUserAttribution (UserId, FullName, PrcLicenseNumber, RoleName)
                    SELECT u.Id, trim(COALESCE(NULLIF(trim(u.FirstName), '') || ' ', '') ||
                        COALESCE(NULLIF(trim(u.MiddleName), '') || ' ', '') || COALESCE(trim(u.LastName), '')), u.PrcLicenseNumber, r.RoleName
                    FROM Users AS u JOIN Roles AS r ON r.RoleId = u.RoleId
                    WHERE u.Id = @id AND u.Username COLLATE BINARY = @username;
                    """, connection, transaction);
                command.Parameters.Add("@id", SqliteType.Integer).Value = userId;
                command.Parameters.Add("@username", SqliteType.Text).Value = target.Username;
                if (await command.ExecuteNonQueryAsync() != 1)
                    throw new InvalidOperationException("The account no longer exists.");
                command.CommandText = "DELETE FROM Users WHERE Id = @id AND Username COLLATE BINARY = @username;";
                if (await command.ExecuteNonQueryAsync() != 1)
                    throw new InvalidOperationException("The account changed. Reload before deleting.");
                await AuditService.RecordAsync(connection, transaction, actorId, "AccountDeleted", userId,
                    details: "Username: " + target.Username);
                return true;
            });
        }
        finally { sessionLease?.Dispose(); }
    }

    /// <summary>
    /// Runs one administrator operation inside a single transaction. A read passes <paramref name="readOnly"/> so it takes
    /// only a read lock: an immediate transaction would bar the laboratory page from saving while the Settings tab was
    /// still listing accounts.
    /// </summary>
    internal static async Task<T> WithAdministratorAsync<T>(int actorId, Func<SqliteConnection, SqliteTransaction, string, Task<T>> operation,
        bool readOnly = false)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: readOnly);
        var role = await AuditService.AuthorizeAdministratorAsync(connection, transaction, actorId);
        var result = await operation(connection, transaction, role);
        await transaction.CommitAsync();
        return result;
    }

    internal sealed record Target(string Username, string RoleName, string Status);

    internal static async Task<Target> ReadTargetAsync(SqliteConnection connection, SqliteTransaction transaction, int userId)
    {
        using var command = new SqliteCommand("""
            SELECT u.Username, r.RoleName, u.AccountStatus FROM Users AS u
            LEFT JOIN Roles AS r ON r.RoleId = u.RoleId WHERE u.Id = @id;
            """, connection, transaction);
        command.Parameters.Add("@id", SqliteType.Integer).Value = userId;
        using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) throw new InvalidOperationException("Account not found.");
        return new Target(reader.GetString(0), reader.IsDBNull(1) ? string.Empty : reader.GetString(1), reader.GetString(2));
    }

    internal static void RequireManageable(string actorRole, Target target)
    {
        RequireTargetPermission(actorRole, target.RoleName);
        if (DatabaseService.IsPermanentUsername(target.Username))
            throw new InvalidOperationException("The permanent superuser account cannot be modified through account management.");
    }

    private static void RequireTargetPermission(string actorRole, string targetRole)
    {
        if (targetRole is not (AccountRoles.Mls or AccountRoles.Administrator or AccountRoles.Superuser)
            || (targetRole != AccountRoles.Mls && actorRole != AccountRoles.Superuser))
            throw new InvalidOperationException("Only a superuser can manage privileged accounts or assign privileged roles.");
    }

    private static async Task<string> RoleAsync(SqliteConnection connection, SqliteTransaction transaction, int roleId)
    {
        using var command = new SqliteCommand("SELECT RoleName FROM Roles WHERE RoleId = @roleId;", connection, transaction);
        command.Parameters.Add("@roleId", SqliteType.Integer).Value = roleId;
        return await command.ExecuteScalarAsync() as string ?? throw new InvalidOperationException("Role not found.");
    }

    private static async Task ChangeStatusAsync(SqliteConnection connection, SqliteTransaction transaction, int userId, string status)
    {
        using var command = new SqliteCommand("UPDATE Users SET AccountStatus = @status, UpdatedAt = strftime('%Y-%m-%d %H:%M:%f', 'now') WHERE Id = @id;", connection, transaction);
        command.Parameters.Add("@status", SqliteType.Text, 20).Value = status;
        command.Parameters.Add("@id", SqliteType.Integer).Value = userId;
        await command.ExecuteNonQueryAsync();
    }

    internal static async Task CancelRecoveryAsync(SqliteConnection connection, SqliteTransaction transaction, int userId)
    {
        using var command = new SqliteCommand("""
            UPDATE PasswordResetRequests SET Status = 'Cancelled', CodeHash = NULL, CompletedAt = strftime('%Y-%m-%d %H:%M:%f', 'now')
            WHERE UserId = @id AND Status IN ('Pending', 'Approved');
            """, connection, transaction);
        command.Parameters.Add("@id", SqliteType.Integer).Value = userId;
        await command.ExecuteNonQueryAsync();
    }
}
