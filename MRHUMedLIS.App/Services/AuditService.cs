using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

public static class AuditService
{
    /// <summary>The Settings page is open to any active Administrator or Superuser account.</summary>
    internal static async Task<bool> CanAccessSettingsAsync(SqliteConnection connection, SqliteTransaction? transaction, int actorId)
    {
        var role = await ActiveRoleAsync(connection, transaction, actorId);
        return role is AccountRoles.Administrator or AccountRoles.Superuser;
    }

    public static async Task AuthorizeSettingsAsync(SqliteConnection connection, SqliteTransaction? transaction, int actorId)
    {
        if (!await CanAccessSettingsAsync(connection, transaction, actorId))
            throw new InvalidOperationException("Settings are available only to an active Administrator or Superuser account.");
    }

    /// <summary>The seeded identities that may undo another seeded identity or revoke a workstation license.</summary>
    internal static async Task<bool> IsPermanentSuperuserAsync(SqliteConnection connection, SqliteTransaction? transaction, int actorId)
    {
        // The names come from the one list the rest of the application asks about, so the gate and the reserved
        // usernames cannot drift apart when another workstation identity is added.
        var names = DatabaseService.PermanentUsernames;
        var placeholders = string.Join(", ", names.Select((_, index) => "$permanent" + index));
        using var command = new SqliteCommand($"""
            SELECT COUNT(*) FROM Users AS u JOIN Roles AS r ON r.RoleId = u.RoleId
            WHERE u.Id = @actorId AND u.Username COLLATE BINARY IN ({placeholders})
                AND u.AccountStatus = 'Active' AND r.RoleName = @role;
            """, connection, transaction);
        for (var index = 0; index < names.Length; index++) command.Parameters.AddWithValue("$permanent" + index, names[index]);
        command.Parameters.AddWithValue("@actorId", actorId);
        command.Parameters.AddWithValue("@role", AccountRoles.Superuser);
        return Convert.ToInt64(await command.ExecuteScalarAsync()) == 1;
    }

    /// <summary>Refuses an actor other than a seeded account, naming the operation the refusal blocks.</summary>
    public static async Task AuthorizePermanentSuperuserAsync(SqliteConnection connection, SqliteTransaction? transaction, int actorId,
        string operation = "remove a workstation license")
    {
        if (!await IsPermanentSuperuserAsync(connection, transaction, actorId))
            throw new InvalidOperationException($"Only the active mrhu.superuser, mshc.superuser or super.admin account may {operation}.");
    }

    /// <summary>The vendor-only page belongs to the active super.admin account and to nothing else, not even the other seeded identity.</summary>
    internal static async Task<bool> IsSuperAdminAsync(SqliteConnection connection, SqliteTransaction? transaction, int actorId)
    {
        using var command = new SqliteCommand("""
            SELECT COUNT(*) FROM Users AS u JOIN Roles AS r ON r.RoleId = u.RoleId
            WHERE u.Id = @actorId AND u.Username COLLATE BINARY = 'super.admin'
                AND u.AccountStatus = 'Active' AND r.RoleName = @role;
            """, connection, transaction);
        command.Parameters.AddWithValue("@actorId", actorId);
        command.Parameters.AddWithValue("@role", AccountRoles.Superuser);
        return Convert.ToInt64(await command.ExecuteScalarAsync()) == 1;
    }

    public static async Task AuthorizeSuperAdminAsync(SqliteConnection connection, SqliteTransaction? transaction, int actorId,
        string operation = "open the super.admin page")
    {
        if (!await IsSuperAdminAsync(connection, transaction, actorId))
            throw new InvalidOperationException($"Only the active super.admin account may {operation}.");
    }

    public static async Task<string> AuthorizeAdministratorAsync(SqliteConnection connection, SqliteTransaction? transaction, int actorId)
    {
        var role = await ActiveRoleAsync(connection, transaction, actorId);
        if (role is not (AccountRoles.Administrator or AccountRoles.Superuser))
            throw new InvalidOperationException("An active administrator account is required.");
        return role;
    }

    public static async Task<string> AuthorizeLaboratoryStaffAsync(SqliteConnection connection, SqliteTransaction? transaction, int actorId)
    {
        var role = await ActiveRoleAsync(connection, transaction, actorId);
        if (role is not (AccountRoles.Mls or AccountRoles.Administrator or AccountRoles.Superuser))
            throw new InvalidOperationException("An active Medical Laboratory Scientist(MLS)/Medical Technologist(MT) or administrator account is required.");
        return role;
    }

    private static async Task<string?> ActiveRoleAsync(SqliteConnection connection, SqliteTransaction? transaction, int actorId)
    {
        using var command = new SqliteCommand("""
            SELECT r.RoleName FROM Users AS u
            INNER JOIN Roles AS r ON r.RoleId = u.RoleId
            WHERE u.Id = @actorId AND u.AccountStatus = 'Active';
            """, connection, transaction);
        command.Parameters.Add("@actorId", SqliteType.Integer).Value = actorId;
        return await command.ExecuteScalarAsync() as string;
    }

    public static async Task RecordAsync(SqliteConnection connection, SqliteTransaction? transaction, int? actorId,
        string action, int? targetUserId = null, int? entryId = null, string details = "")
    {
        DatabaseService.ValidateText(action, 100, nameof(action));
        DatabaseService.ValidateText(details, 1000, nameof(details), optional: true);
        using var command = new SqliteCommand("""
            INSERT INTO ActivityLog (ActorUserId, ActorUsername, Action, TargetUserId, EntryId, Details)
            VALUES (@actorId, COALESCE((SELECT Username FROM Users WHERE Id = @actorId), ''),
                    @action, @targetUserId, @entryId, @details);
            """, connection, transaction);
        command.Parameters.Add("@actorId", SqliteType.Integer).Value = (object?)actorId ?? DBNull.Value;
        command.Parameters.Add("@action", SqliteType.Text, 100).Value = action;
        command.Parameters.Add("@targetUserId", SqliteType.Integer).Value = (object?)targetUserId ?? DBNull.Value;
        command.Parameters.Add("@entryId", SqliteType.Integer).Value = (object?)entryId ?? DBNull.Value;
        command.Parameters.Add("@details", SqliteType.Text, 1000).Value = details ?? string.Empty;
        await command.ExecuteNonQueryAsync();
    }

    public static Task<List<ActivityLogEntry>> GetEntriesAsync(int actorId, string search = "") =>
        GetEntriesAsync(actorId, search, null);

    /// <summary>
    /// How many activity rows the users tab reads at once. The log grows with every saved entry and release, and
    /// reading it whole blocked the tab for as long as the clinic's history; older events are reached by search.
    /// </summary>
    public const int ActivityWindow = 1000;

    public static async Task<List<ActivityLogEntry>> GetEntriesAsync(int actorId, string search, ActivityUserFilter? filter)
    {
        DatabaseService.ValidateText(search, 256, nameof(search), optional: true);
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuthorizeAdministratorAsync(connection, transaction, actorId);
        var entries = new List<ActivityLogEntry>();
        using var command = new SqliteCommand("""
            SELECT ActivityLog.Id, ActivityLog.ActorUsername, ActivityLog.Action, ActivityLog.TargetUserId,
                ActivityLog.EntryId, ActivityLog.Details, ActivityLog.CreatedAt,
                (SELECT Username FROM Users AS target WHERE target.Id = ActivityLog.TargetUserId),
                request.PatientName, request.LaboratoryCode, request.Specimen
            FROM ActivityLog
            LEFT JOIN laboratoryrequest AS request
                ON request.EntryId = ActivityLog.EntryId AND ActivityLog.Action = 'Laboratory entry created'
            WHERE (@search = '' OR instr(lower(ActivityLog.ActorUsername), lower(@search)) > 0
                OR instr(lower(ActivityLog.Action), lower(@search)) > 0
                OR instr(lower(ActivityLog.Details), lower(@search)) > 0
                OR CAST(ActivityLog.TargetUserId AS TEXT) = @search OR CAST(ActivityLog.EntryId AS TEXT) = @search)
                AND (@hasFilter = 0 OR ActivityLog.ActorUserId IS @userId)
            ORDER BY ActivityLog.CreatedAt DESC, ActivityLog.Id DESC
            LIMIT @limit;
            """, connection, transaction);
        command.Parameters.Add("@search", SqliteType.Text, 256).Value = search ?? string.Empty;
        command.Parameters.Add("@hasFilter", SqliteType.Integer).Value = filter is not null;
        command.Parameters.Add("@userId", SqliteType.Integer).Value = (object?)filter?.UserId ?? DBNull.Value;
        command.Parameters.Add("@limit", SqliteType.Integer).Value = ActivityWindow;
        using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
            {
                var action = reader.GetString(2);
                var details = reader.GetString(5);
                if (action == "Laboratory entry created" && details.Length == 0 && !reader.IsDBNull(8))
                {
                    var code = reader.GetString(9);
                    var laboratoryName = LaboratoryCategory.All.SingleOrDefault(category => category.Code == code)?.Name ?? code;
                    details = $"{reader.GetString(8)} • {laboratoryName} • {reader.GetString(10)}";
                }
                entries.Add(new ActivityLogEntry
                {
                    Id = reader.GetInt64(0), ActorUsername = reader.GetString(1), Action = action,
                    TargetUserId = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                    EntryId = reader.IsDBNull(4) ? null : reader.GetInt32(4), Details = details,
                    TargetUsername = reader.IsDBNull(7) ? null : reader.GetString(7),
                    CreatedAt = DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc)
                });
            }
        await transaction.CommitAsync();
        return entries;
    }

    public static async Task<List<LaboratoryStatusSlice>> GetActivitySummaryAsync(int actorId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuthorizeAdministratorAsync(connection, transaction, actorId);
        using var command = new SqliteCommand("""
            WITH activity AS (
                SELECT ActorUserId, COUNT(*) AS ActivityCount FROM ActivityLog GROUP BY ActorUserId
            )
            SELECT COALESCE(CAST(activity.ActorUserId AS TEXT), ''), activity.ActivityCount,
                COALESCE((SELECT log.ActorUsername FROM ActivityLog AS log
                    WHERE log.ActorUserId = activity.ActorUserId AND trim(log.ActorUsername) <> ''
                    ORDER BY log.CreatedAt DESC, log.Id DESC LIMIT 1),
                    (SELECT Username FROM Users WHERE Id = activity.ActorUserId), 'Unknown user')
            FROM activity
            ORDER BY activity.ActivityCount DESC, activity.ActorUserId;
            """, connection, transaction);
        var slices = new List<LaboratoryStatusSlice>();
        using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
            {
                var key = reader.GetString(0);
                var label = key.Length == 0 ? "System / unattributed" : $"{reader.GetString(2)} (USER ID {key})";
                slices.Add(new LaboratoryStatusSlice(key, label, reader.GetInt64(1)));
            }
        await transaction.CommitAsync();
        return slices;
    }
}
