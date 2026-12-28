using System.Net.Mail;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

public static class DatabaseService
{
    public static async Task<User?> GetUserByUsernameAsync(string username)
    {
        ValidateText(username, 50, nameof(username));
        const string sql = """
            SELECT u.Id, u.Username, u.FirstName, u.MiddleName, u.LastName, u.EmailAddress,
                   u.PasswordHash, u.RoleId, r.RoleName, u.AccountStatus, u.PrcLicenseNumber
            FROM Users AS u LEFT JOIN Roles AS r ON r.RoleId = u.RoleId
            WHERE u.Username = @username;
            """;
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var command = new SqliteCommand(sql, connection);
        command.Parameters.Add("@username", SqliteType.Text, 50).Value = username;
        using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? MapUser(reader) : null;
    }

    public static async Task<bool> UsernameExistsAsync(string username)
    {
        ValidateText(username, 50, nameof(username));
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var command = new SqliteCommand("SELECT COUNT(1) FROM Users WHERE Username = @username;", connection);
        command.Parameters.Add("@username", SqliteType.Text, 50).Value = username;
        return Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
    }

    public static async Task<List<Role>> GetRolesAsync()
    {
        var roles = new List<Role>();
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var command = new SqliteCommand("SELECT RoleId, RoleName FROM Roles ORDER BY RoleId;", connection);
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) roles.Add(new Role { Id = reader.GetInt32(0), Name = reader.GetString(1) });
        return roles;
    }

    public static async Task<List<Role>> GetRegistrationRolesAsync() =>
        (await GetRolesAsync()).Where(role => role.Name is AccountRoles.Mls or AccountRoles.Administrator).ToList();

    public static async Task<int> CreateUserAsync(User user)
    {
        ValidateUser(user);
        if (IsPermanentUsername(user.Username)) throw new InvalidOperationException("This username is reserved.");
        if (user.PasswordHash is null || !Regex.IsMatch(user.PasswordHash, @"\A\$2[aby]\$12\$[./A-Za-z0-9]{53}\z"))
            throw new ArgumentException("A valid BCrypt password hash with work factor 12 is required.", nameof(user));
        const string sql = """
            INSERT INTO Users (Username, FirstName, MiddleName, LastName, EmailAddress, PasswordHash, RoleId, AccountStatus, PrcLicenseNumber)
            SELECT @username, @firstName, @middleName, @lastName, @email, @passwordHash, RoleId, 'Pending', @prcLicenseNumber
            FROM Roles
            WHERE RoleId = @roleId AND RoleName IN (@mls, @administrator)
            RETURNING Id;
            """;
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = new SqliteCommand(sql, connection, transaction);
        AddUserParameters(command, user);
        command.Parameters.Add("@passwordHash", SqliteType.Text, 100).Value = user.PasswordHash;
        command.Parameters.Add("@mls", SqliteType.Text, 100).Value = AccountRoles.Mls;
        command.Parameters.Add("@administrator", SqliteType.Text, 100).Value = AccountRoles.Administrator;
        var result = await command.ExecuteScalarAsync();
        if (result is null or DBNull)
            throw new InvalidOperationException("This role cannot be created through public registration.");
        var userId = Convert.ToInt32(result);
        await AuditService.RecordAsync(connection, transaction, null, "AccountRegistrationRequested", userId);
        await transaction.CommitAsync();
        return userId;
    }

    // The seeded privileged accounts in Database/UserDatabase.sql carry hashes that are public in
    // the repository, so every fresh database starts with the same known passwords until changed.
    private static readonly string[] DefaultSeedPasswordHashes =
    [
        "$2a$12$IGR4bamPbo.fL5BQsrdmYuX9q0rPbO2v1x8MCBsZFyMBH79puolO.",
        "$2a$12$0TiByqhLMQM22f.PqZrjP.rN/TZoxAVuHgLvn4dF0hpGav0DgW/M.",
    ];

    internal static bool UsesDefaultSeedPassword(User user) =>
        DefaultSeedPasswordHashes.Contains(user.PasswordHash, StringComparer.Ordinal);

    public static async Task ChangeOwnDefaultPasswordAsync(int userId, string currentPassword, string newPassword)
    {
        ValidatePassword(newPassword);
        if (BCrypt.Net.BCrypt.Verify(newPassword, currentPassword))
            throw new InvalidOperationException("Choose a password different from the initial one.");
        var hash = BCrypt.Net.BCrypt.HashPassword(newPassword, workFactor: 12);
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = new SqliteCommand("""
            UPDATE Users SET PasswordHash = @hash, UpdatedAt = strftime('%Y-%m-%d %H:%M:%f', 'now')
            WHERE Id = @id AND PasswordHash = @current;
            """, connection, transaction);
        command.Parameters.Add("@hash", SqliteType.Text, 100).Value = hash;
        command.Parameters.Add("@id", SqliteType.Integer).Value = userId;
        command.Parameters.Add("@current", SqliteType.Text, 100).Value = currentPassword;
        if (await command.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException("The initial password no longer matches. Sign in again.");
        await AuditService.RecordAsync(connection, transaction, userId, "InitialPasswordChanged", userId);
        await transaction.CommitAsync();
    }

    /// <summary>The vendor-only identity. It owns the super.admin page, which no other account may open.</summary>
    public const string SuperAdminUsername = "super.admin";

    /// <summary>The permanent Superuser a fresh database is seeded with.</summary>
    public const string SeededSuperuserUsername = "mrhu.superuser";

    /// <summary>The name the predecessor workstation seeded its permanent Superuser under, which an upgraded database keeps.</summary>
    public const string MigratedSuperuserUsername = "mshc.superuser";

    private const string SuperAdminSeedHash = "$2a$12$g2Z5wV.dMDwoHCPp2w/vauRuWW35XXeqKmqSHjSXmA78IX.9VBPIG";

    // Databases created before this account existed are upgraded by creating it on start rather than by a schema
    // migration, so an installed workstation gains the identity without touching any preserved row.
    public static void EnsurePermanentAccounts()
    {
        using var connection = SqliteDatabase.OpenConnection(AppConfig.ConnectionString);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Users WHERE Username COLLATE BINARY = @username;";
        command.Parameters.Add("@username", SqliteType.Text, 50).Value = SuperAdminUsername;
        if (Convert.ToInt32(command.ExecuteScalar()) > 0) return;
        command.Parameters.Clear();
        command.CommandText = """
            INSERT INTO Users (Username, FirstName, LastName, EmailAddress, PasswordHash, RoleId, AccountStatus)
            SELECT @username, 'MRHU', 'Super Admin', @email, @hash, RoleId, 'Active'
            FROM Roles WHERE RoleName = @role
            ON CONFLICT (Username) DO NOTHING;
            """;
        command.Parameters.Add("@username", SqliteType.Text, 50).Value = SuperAdminUsername;
        command.Parameters.Add("@email", SqliteType.Text, 256).Value = SuperAdminUsername + "@local.invalid";
        command.Parameters.Add("@hash", SqliteType.Text, 100).Value = SuperAdminSeedHash;
        command.Parameters.Add("@role", SqliteType.Text, 100).Value = AccountRoles.Superuser;
        if (command.ExecuteNonQuery() == 1) return;
        // A second start on this workstation can reach here while the first is inserting, and the conflict it wins
        // is not a failure: the identity every vendor page needs is in place either way.
        command.Parameters.Clear();
        command.CommandText = "SELECT COUNT(*) FROM Users WHERE Username COLLATE BINARY = @username;";
        command.Parameters.Add("@username", SqliteType.Text, 50).Value = SuperAdminUsername;
        if (Convert.ToInt32(command.ExecuteScalar()) > 0) return;
        throw new InvalidOperationException("The super.admin account could not be created.");
    }

    // Both permanent Superuser spellings hold the same rights: a workstation that was upgraded carries the name it
    // was issued, and it must not lose the deletion and licence authority that name was created to carry.
    internal static readonly string[] PermanentUsernames =
        (string[])[SeededSuperuserUsername, MigratedSuperuserUsername, SuperAdminUsername];

    internal static bool IsPermanentUsername(string username) =>
        PermanentUsernames.Any(name => string.Equals(username, name, StringComparison.OrdinalIgnoreCase));

    // Operator reset for the --set-password command. Local read access to the DPAPI-protected
    // database key is the authorization, the same boundary as Database/Set-UserPassword.ps1.
    public static async Task<bool> SetUserPasswordByOperatorAsync(string username, string newPassword)
    {
        ValidateText(username, 50, nameof(username));
        ValidatePassword(newPassword);
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        int userId;
        string currentHash;
        using (var lookup = new SqliteCommand("SELECT Id, PasswordHash FROM Users WHERE Username = @username;", connection))
        {
            lookup.Parameters.Add("@username", SqliteType.Text, 50).Value = username;
            using var reader = await lookup.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) throw new InvalidOperationException($"No account named {username} exists.");
            userId = reader.GetInt32(0);
            currentHash = reader.GetString(1);
        }
        if (BCrypt.Net.BCrypt.Verify(newPassword, currentHash))
            throw new InvalidOperationException("Choose a password different from the one the account currently uses.");
        var wasSeedPassword = DefaultSeedPasswordHashes.Contains(currentHash, StringComparer.Ordinal);
        var hash = BCrypt.Net.BCrypt.HashPassword(newPassword, workFactor: 12);
        using var transaction = connection.BeginTransaction(deferred: false);
        using (var update = new SqliteCommand("""
            UPDATE Users SET PasswordHash = @hash, UpdatedAt = strftime('%Y-%m-%d %H:%M:%f', 'now')
            WHERE Id = @id AND PasswordHash = @current;
            """, connection, transaction))
        {
            update.Parameters.Add("@hash", SqliteType.Text, 100).Value = hash;
            update.Parameters.Add("@id", SqliteType.Integer).Value = userId;
            update.Parameters.Add("@current", SqliteType.Text, 100).Value = currentHash;
            if (await update.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException("The password changed while this command ran. Run it again.");
        }
        await AuditService.RecordAsync(connection, transaction, null,
            wasSeedPassword ? "InitialPasswordChanged" : "PasswordChanged", userId, details: "--set-password");
        await transaction.CommitAsync();
        using (var verify = new SqliteCommand("SELECT PasswordHash FROM Users WHERE Id = @id;", connection))
        {
            verify.Parameters.Add("@id", SqliteType.Integer).Value = userId;
            var stored = await verify.ExecuteScalarAsync() as string;
            if (stored is null || !BCrypt.Net.BCrypt.Verify(newPassword, stored))
                throw new InvalidOperationException("The stored hash does not accept the new password.");
        }
        return wasSeedPassword;
    }

    internal static void ValidateText(string? value, int length, string field, bool optional = false)
    {
        if ((!optional && string.IsNullOrWhiteSpace(value)) || (value is not null && (value.Length > length || value.Any(char.IsControl))))
            throw new ArgumentException($"{field} must contain at most {length} characters and no control characters.", field);
    }

    internal static void ValidateUser(User user)
    {
        ArgumentNullException.ThrowIfNull(user);
        ValidateText(user.Username, 50, nameof(user.Username));
        if (user.Username != user.Username.Trim()) throw new ArgumentException("Username must not start or end with whitespace.");
        ValidateText(user.FirstName, 50, nameof(user.FirstName));
        ValidateText(user.MiddleName, 50, nameof(user.MiddleName), optional: true);
        ValidateText(user.LastName, 50, nameof(user.LastName));
        ValidateText(user.EmailAddress, 256, nameof(user.EmailAddress));
        if (!MailAddress.TryCreate(user.EmailAddress, out var email) || email.Address != user.EmailAddress)
            throw new ArgumentException("A valid email address is required.", nameof(user.EmailAddress));
        ValidateText(user.PrcLicenseNumber, 50, nameof(user.PrcLicenseNumber), optional: true);
        if (user.RoleId <= 0) throw new ArgumentException("A valid role is required.", nameof(user.RoleId));
    }

    internal static void ValidatePassword(string password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 8 || password.Contains('\0') || Encoding.UTF8.GetByteCount(password) > 72)
            throw new ArgumentException("Password must contain at least 8 characters and at most 72 UTF-8 bytes.", nameof(password));
    }

    internal static void AddUserParameters(SqliteCommand command, User user)
    {
        command.Parameters.Add("@username", SqliteType.Text, 50).Value = user.Username;
        command.Parameters.Add("@firstName", SqliteType.Text, 50).Value = user.FirstName;
        command.Parameters.Add("@middleName", SqliteType.Text, 50).Value = (object?)user.MiddleName ?? DBNull.Value;
        command.Parameters.Add("@lastName", SqliteType.Text, 50).Value = user.LastName;
        command.Parameters.Add("@email", SqliteType.Text, 256).Value = user.EmailAddress;
        command.Parameters.Add("@roleId", SqliteType.Integer).Value = user.RoleId;
        command.Parameters.Add("@prcLicenseNumber", SqliteType.Text, 50).Value = user.PrcLicenseNumber ?? string.Empty;
    }

    internal static User MapUser(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt32(0), Username = reader.GetString(1), FirstName = reader.GetString(2),
        MiddleName = reader.IsDBNull(3) ? null : reader.GetString(3), LastName = reader.GetString(4),
        EmailAddress = reader.GetString(5), PasswordHash = reader.GetString(6),
        RoleId = reader.IsDBNull(7) ? 0 : reader.GetInt32(7), RoleName = reader.IsDBNull(8) ? string.Empty : reader.GetString(8),
        AccountStatus = reader.GetString(9), PrcLicenseNumber = reader.GetString(10)
    };
}
