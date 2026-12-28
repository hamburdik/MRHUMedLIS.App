using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

public static class AccountAdminService
{
    // The laboratory runs on at most three active administrator accounts. Reaching the limit is not something the
    // workstation can lift itself: the vendor accounts named in the message add an administrator by hand, so the
    // refusal stays with them for every actor, including a signed-in Superuser.
    public const int AdministratorLimit = 3;
    public const string AdministratorLimitMessage = "Laboratory Administrator privileges is exceeded on this system, "
        + "please contact the user mshc.superuser or super.admin for manually create additional Laboratory Administrator for this approval.";

    // A Laboratory Administrator only runs the accounts card once the account has held its privileges for two weeks,
    // counted from its own creation rather than from its latest activation, so a reactivation does not restart it.
    public const int AdministratorTenureDays = 14;
    public const string AdministratorTenureMessage = "This Laboratory Administrator account is not permitted yet, "
        + "please contact the user mshc.superuser or super.admin for new account Laboratory Administrator approval request on this system.";

    // The workstation runs on at most three active superuser accounts. The vendor account is exempt, because it is the
    // only hand that gives the rank and the one that has to be able to add a replacement after a refusal, so the limit
    // stands between every ordinary account and a fourth privileged one.
    public const int SuperuserLimit = 3;
    public const string SuperuserLimitMessage = "Superuser accounts is exceeded on this system, "
        + "please contact the user super.admin for manually create additional Superuser for this approval.";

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
        var hash = BCrypt.Net.BCrypt.HashPassword(initialPassword, workFactor: 12);
        return await WithAdministratorAsync(actorId, async (connection, transaction, actorRole) =>
        {
            var vendor = await AuditService.IsSuperAdminAsync(connection, transaction, actorId);
            var role = await RoleAsync(connection, transaction, user.RoleId);
            await RequireAdministratorTenureAsync(connection, transaction, actorId, actorRole);
            RequireRoleAssignment(actorRole, vendor, role);
            await RequireAdministratorRoomAsync(connection, transaction, role, takesSeat: true);
            await RequireSuperuserRoomAsync(connection, transaction, role, takesSeat: true, vendor);
            await RequireIssuedUsernameAsync(connection, transaction, user.Username, excludeId: 0, vendor, role);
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

    public static async Task UpdateUserAsync(int actorId, User user, string? newPassword = null)
    {
        DatabaseService.ValidateUser(user);
        var password = newPassword ?? string.Empty;
        if (password.Length > 0) DatabaseService.ValidatePassword(password);
        var hash = password.Length > 0 ? BCrypt.Net.BCrypt.HashPassword(password, workFactor: 12) : string.Empty;
        await WithAdministratorAsync(actorId, async (connection, transaction, actorRole) =>
        {
            var target = await ReadTargetAsync(connection, transaction, user.Id);
            var vendor = await AuditService.IsSuperAdminAsync(connection, transaction, actorId);
            RequireProfileEdit(actorRole, vendor, target, actorId);
            var newRole = await RoleAsync(connection, transaction, user.RoleId);
            RequireRoleAssignment(actorRole, vendor, newRole, target.RoleName);
            await RequireAdministratorRoomAsync(connection, transaction, newRole,
                takesSeat: target.RoleName != AccountRoles.Administrator || target.Status != "Active");
            await RequireSuperuserRoomAsync(connection, transaction, newRole,
                takesSeat: target.RoleName != AccountRoles.Superuser || target.Status != "Active", vendor);
            // The vendor identities are matched by name, so the name itself is the privilege: only the vendor account
            // hands one out, and it hands one out to a superuser row that can carry the rights the name brings.
            await RequireIssuedUsernameAsync(connection, transaction, user.Username, excludeId: user.Id, vendor, newRole);
            // Any superuser writes the stored password of a peer rank it edits, which is how an ordinary account brings
            // a colleague back without the reset-code workflow. A laboratory account stays with the vendor alone, and an
            // identity row keeps its credentials out of the card for every hand, the vendor account included.
            var passwordOpen = target.RoleName == AccountRoles.Superuser
                ? !DatabaseService.IsPermanentUsername(target.Username)
                : vendor;
            if (hash.Length > 0 && !passwordOpen)
                throw new InvalidOperationException("Only the active super.admin account can set a password on a laboratory account. Use the reset-code workflow.");
            using var command = new SqliteCommand("""
                UPDATE Users SET Username = @username, FirstName = @firstName, MiddleName = @middleName,
                    LastName = @lastName, EmailAddress = @email, RoleId = @roleId, PrcLicenseNumber = @prcLicenseNumber,
                    PasswordHash = CASE WHEN @hash = '' THEN PasswordHash ELSE @hash END,
                    UpdatedAt = strftime('%Y-%m-%d %H:%M:%f', 'now')
                WHERE Id = @id;
                """, connection, transaction);
            DatabaseService.AddUserParameters(command, user);
            command.Parameters.Add("@hash", SqliteType.Text, 100).Value = hash;
            command.Parameters.Add("@id", SqliteType.Integer).Value = user.Id;
            await command.ExecuteNonQueryAsync();
            await CancelRecoveryAsync(connection, transaction, user.Id);
            await AuditService.RecordAsync(connection, transaction, actorId, hash.Length > 0 ? "AccountPasswordSet" : "AccountUpdated", user.Id);
            return true;
        });
    }

    public static Task ApproveUserAsync(int actorId, int userId) =>
        WithAdministratorAsync(actorId, async (connection, transaction, actorRole) =>
        {
            await RequireAdministratorTenureAsync(connection, transaction, actorId, actorRole);
            var target = await ReadTargetAsync(connection, transaction, userId);
            RequireManageable(actorRole, target);
            if (target.Status != "Pending") throw new InvalidOperationException("Only pending accounts can be approved.");
            await RequireAdministratorRoomAsync(connection, transaction, target.RoleName, takesSeat: true);
            await RequireSuperuserRoomAsync(connection, transaction, target.RoleName, takesSeat: true,
                await AuditService.IsSuperAdminAsync(connection, transaction, actorId));
            await ChangeStatusAsync(connection, transaction, userId, "Active");
            await AuditService.RecordAsync(connection, transaction, actorId, "AccountApproved", userId);
            return true;
        });

    public static Task SetActiveAsync(int actorId, int userId, bool active) =>
        WithAdministratorAsync(actorId, async (connection, transaction, actorRole) =>
        {
            await RequireAdministratorTenureAsync(connection, transaction, actorId, actorRole);
            var target = await ReadTargetAsync(connection, transaction, userId);
            // The vendor account switches the other vendor identities off and back on, and never its own row, so an
            // active permanent account always remains to bring the rest of them back.
            var vendor = await AuditService.IsSuperAdminAsync(connection, transaction, actorId);
            RequireManageable(actorRole, target, openPermanentRows: vendor);
            if (actorId == userId && !active) throw new InvalidOperationException("You cannot deactivate your own account.");
            if (target.Status == "Pending") throw new InvalidOperationException("Pending accounts must be approved first.");
            var status = active ? "Active" : "Inactive";
            if (target.Status == status) return false;
            await RequireAdministratorRoomAsync(connection, transaction, target.RoleName, takesSeat: active);
            await RequireSuperuserRoomAsync(connection, transaction, target.RoleName, takesSeat: active, vendor);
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
                var vendor = await AuditService.IsSuperAdminAsync(connection, transaction, actorId);
                var target = await ReadTargetAsync(connection, transaction, userId);
                RequireManageable(actorRole, target, openPermanentRows: vendor);
                if (actorId == userId) throw new InvalidOperationException("You cannot delete your own account.");
                // The vendor identity is the last authority on the workstation, so no hand removes it, the account that
                // carries it included. A superuser rank is the vendor's to take back, and nobody else's to delete.
                if (string.Equals(target.Username, DatabaseService.SuperAdminUsername, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The super.admin account cannot be deleted.");
                if (target.RoleName == AccountRoles.Superuser && !vendor)
                    throw new InvalidOperationException("Only the active super.admin account can delete a superuser account.");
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

    internal sealed record Target(int Id, string Username, string RoleName, string Status);

    internal static async Task<Target> ReadTargetAsync(SqliteConnection connection, SqliteTransaction transaction, int userId)
    {
        using var command = new SqliteCommand("""
            SELECT u.Id, u.Username, r.RoleName, u.AccountStatus FROM Users AS u
            LEFT JOIN Roles AS r ON r.RoleId = u.RoleId WHERE u.Id = @id;
            """, connection, transaction);
        command.Parameters.Add("@id", SqliteType.Integer).Value = userId;
        using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) throw new InvalidOperationException("Account not found.");
        return new Target(reader.GetInt32(0), reader.GetString(1), reader.IsDBNull(2) ? string.Empty : reader.GetString(2), reader.GetString(3));
    }

    /// <summary>
    /// Reserves the last administrator seats. Only an account that can sign in with administrator privileges takes a
    /// seat, so a deactivated or still-pending administrator leaves the count alone and frees its seat on deactivation.
    /// </summary>
    private static async Task RequireAdministratorRoomAsync(SqliteConnection connection, SqliteTransaction transaction,
        string role, bool takesSeat)
    {
        if (!takesSeat || role != AccountRoles.Administrator) return;
        using var command = new SqliteCommand("""
            SELECT COUNT(*) FROM Users AS u JOIN Roles AS r ON r.RoleId = u.RoleId
            WHERE r.RoleName = @role AND u.AccountStatus = 'Active';
            """, connection, transaction);
        command.Parameters.Add("@role", SqliteType.Text).Value = AccountRoles.Administrator;
        if (Convert.ToInt32(await command.ExecuteScalarAsync()) < AdministratorLimit) return;
        throw new AdministratorLimitException(AdministratorLimitMessage);
    }

    /// <summary>
    /// Holds the superuser rank to the accounts the workstation allows, on the same seat rule as the administrator cap:
    /// only an account that can sign in with the rank takes one. The vendor account is exempt from the count, so it can
    /// always add a rank by hand, and no other account can bring one past the limit.
    /// </summary>
    private static async Task RequireSuperuserRoomAsync(SqliteConnection connection, SqliteTransaction transaction,
        string role, bool takesSeat, bool vendor)
    {
        if (!takesSeat || vendor || role != AccountRoles.Superuser) return;
        using var command = new SqliteCommand("""
            SELECT COUNT(*) FROM Users AS u JOIN Roles AS r ON r.RoleId = u.RoleId
            WHERE r.RoleName = @role AND u.AccountStatus = 'Active';
            """, connection, transaction);
        command.Parameters.Add("@role", SqliteType.Text).Value = AccountRoles.Superuser;
        if (Convert.ToInt32(await command.ExecuteScalarAsync()) < SuperuserLimit) return;
        throw new SuperuserLimitException(SuperuserLimitMessage);
    }

    /// <summary>
    /// Holds the accounts duties back for a Laboratory Administrator until the account is older than the waiting period.
    /// A Superuser always acts freely, which is how the vendor accounts approve a new administrator: nobody can lift the
    /// wait for themselves.
    /// </summary>
    internal static async Task RequireAdministratorTenureAsync(SqliteConnection connection, SqliteTransaction transaction,
        int actorId, string actorRole)
    {
        if (actorRole != AccountRoles.Administrator) return;
        using var command = new SqliteCommand("""
            SELECT EXISTS(SELECT 1 FROM Users WHERE Id = @actor
                AND CreatedAt > strftime('%Y-%m-%d %H:%M:%f', 'now', @wait));
            """, connection, transaction);
        command.Parameters.Add("@actor", SqliteType.Integer).Value = actorId;
        command.Parameters.Add("@wait", SqliteType.Text).Value = $"-{AdministratorTenureDays} days";
        if (Convert.ToInt64(await command.ExecuteScalarAsync()) == 0) return;
        throw new AdministratorTenureException(AdministratorTenureMessage);
    }

    /// <summary>
    /// A username the card may write. The vendor identities are matched by name, so only the vendor account hands one
    /// out, and only to a superuser row that can carry the rights the name brings.
    /// </summary>
    private static async Task RequireIssuedUsernameAsync(SqliteConnection connection, SqliteTransaction transaction,
        string username, int excludeId, bool vendor, string role)
    {
        using var command = new SqliteCommand("""
            SELECT EXISTS(SELECT 1 FROM Users WHERE Username COLLATE BINARY = @username AND Id <> @exclude);
            """, connection, transaction);
        command.Parameters.Add("@username", SqliteType.Text, 50).Value = username;
        command.Parameters.Add("@exclude", SqliteType.Integer).Value = excludeId;
        if (Convert.ToInt64(await command.ExecuteScalarAsync()) != 0)
            throw new InvalidOperationException("That username is already taken. Please choose another one.");
        if (!DatabaseService.IsPermanentUsername(username)) return;
        if (!vendor) throw new InvalidOperationException("Only the active super.admin account can carry a vendor identity name.");
        if (role != AccountRoles.Superuser)
            throw new InvalidOperationException("A vendor identity name belongs to a superuser account.");
        // The vendor predicates ignore case, so a second spelling of one identity would be indistinguishable to them.
        using var twin = new SqliteCommand("""
            SELECT EXISTS(SELECT 1 FROM Users WHERE Username COLLATE NOCASE = @username AND Id <> @exclude);
            """, connection, transaction);
        twin.Parameters.Add("@username", SqliteType.Text, 50).Value = username;
        twin.Parameters.Add("@exclude", SqliteType.Integer).Value = excludeId;
        if (Convert.ToInt64(await twin.ExecuteScalarAsync()) != 0)
            throw new InvalidOperationException("That vendor identity is already held by another account.");
    }

    /// <summary>
    /// Who may change an account's standing: approve it, switch it on or off, run its password recovery, or delete it.
    /// A Laboratory Administrator stays on MLS accounts and any privileged target is closed to it, while the permanent
    /// vendor rows stay sealed except on the switch and the delete, which the vendor account itself may reach.
    /// </summary>
    internal static void RequireManageable(string actorRole, Target target, bool openPermanentRows = false)
    {
        RequireTargetPermission(actorRole, target.RoleName);
        if (!openPermanentRows && DatabaseService.IsPermanentUsername(target.Username))
            throw new InvalidOperationException("The permanent superuser account cannot be modified through account management.");
    }

    /// <summary>
    /// Who may rewrite a saved profile. A Laboratory Administrator never does: it approves, deactivates and creates MLS
    /// accounts, so the card keeps its fields closed. Any Superuser edits an ordinary account and any superuser rank the
    /// vendor handed out, while the rows that carry a vendor identity name, super.admin included, stay the vendor's own.
    /// </summary>
    private static void RequireProfileEdit(string actorRole, bool vendor, Target target, int actorId)
    {
        if (target.Id == actorId) throw new InvalidOperationException("You cannot edit your own account.");
        if (actorRole != AccountRoles.Superuser)
            throw new InvalidOperationException("A Laboratory Administrator cannot change a saved account. Approve, deactivate or create the account instead.");
        // Renaming an identity row would move a privilege that the vendor predicates match by name, so the rank is open
        // to a peer and the name that carries the vendor rights is not.
        if (target.RoleName == AccountRoles.Superuser && !vendor && DatabaseService.IsPermanentUsername(target.Username))
            throw new InvalidOperationException("Only the active super.admin account can edit the account that carries a vendor identity.");
    }

    /// <summary>
    /// Which role may be given to an account. A Laboratory Administrator stays on MLS accounts, an ordinary Superuser
    /// adds administrators, and the superuser rank itself waits for the vendor account super.admin. The rank is read as
    /// a transition, so a Superuser that rewrites a peer account already holding it is not handing the rank out.
    /// </summary>
    private static void RequireRoleAssignment(string actorRole, bool vendor, string newRole, string? currentRole = null)
    {
        RequireTargetPermission(actorRole, newRole);
        if (currentRole == AccountRoles.Superuser && newRole == AccountRoles.Superuser || vendor) return;
        if (newRole == AccountRoles.Superuser)
            throw new InvalidOperationException("Only the active super.admin account can give the superuser rank.");
        if (currentRole == AccountRoles.Superuser)
            throw new InvalidOperationException("Only the active super.admin account can take the superuser rank back.");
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

/// <summary>
/// An accounts refusal the workstation cannot resolve on its own, so the card repeats it as a message box naming the
/// vendor accounts that can. The title groups the dialog without putting the copy in the view.
/// </summary>
public abstract class AccountRefusalException(string title, string message) : InvalidOperationException(message)
{
    public string Title { get; } = title;
}

/// <summary>An operation that would hand administrator privileges to one account more than the workstation allows.</summary>
public sealed class AdministratorLimitException(string message)
    : AccountRefusalException("Laboratory Administrator limit", message);

/// <summary>An operation that would leave more active superuser accounts on the workstation than it allows.</summary>
public sealed class SuperuserLimitException(string message)
    : AccountRefusalException("Superuser limit", message);

/// <summary>An operation by a Laboratory Administrator whose account has not held its privileges long enough yet.</summary>
public sealed class AdministratorTenureException(string message)
    : AccountRefusalException("Laboratory Administrator approval required", message);
