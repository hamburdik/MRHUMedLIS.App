using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

/// <summary>
/// The wordings this workstation renamed on the Patient Laboratory Request page. One row per field in the shared
/// settings table under a fixed prefix, so a rename never touches a laboratory record, and a removed row makes the
/// field print the wording the page was built with. Only the super.admin account writes them, because they change
/// what every operator of this workstation reads. The same desk holds the head of this workstation's Patient IDs,
/// which is the one setting on the page that also moves text already saved in a laboratory record.
/// </summary>
public static class RequestFieldSettingsService
{
    private const string RenameOperation = "rename the fields of the Patient Laboratory Request page";
    private const string ResetOperation = "reset the fields of the Patient Laboratory Request page";
    private const string PrefixOperation = "change the start of the Patient IDs of this workstation";

    /// <summary>Stored settings key of one field, kept out of the way of the other workstation settings.</summary>
    public static string SettingKey(string fieldKey) => RequestFieldCatalog.Set.SettingKey(fieldKey);

    /// <summary>The overrides this workstation carries, keyed by field. A field that was never renamed is absent.</summary>
    public static Task<Dictionary<string, string>> ReadAsync(int actorId) =>
        WordingStore.ReadAsync(RequestFieldCatalog.Set, actorId);

    /// <summary>
    /// The letterhead lines this workstation renamed, which the report sheet prints as its own header. Read without an
    /// account because a released report is rendered for whoever reviews it, and a letterhead row holds no patient
    /// data. Only the letterhead group comes back, since that is the part of the request page the sheet shares.
    /// </summary>
    public static async Task<Dictionary<string, string>> ReadLetterheadAsync()
    {
        var stored = await WordingStore.ReadWorkstationAsync(RequestFieldCatalog.Set);
        return stored
            .Where(pair => pair.Key.StartsWith(RequestFieldCatalog.LetterheadGroup + ".", StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    /// <summary>
    /// Stores the wordings the manager staged. A blank wording removes the row so the field prints as designed, and a
    /// wording that already stands is left alone, so saving the page twice writes nothing and audits nothing.
    /// </summary>
    public static Task<int> SaveAsync(int actorId, IReadOnlyDictionary<string, string?> wordings) =>
        WordingStore.SaveAsync(RequestFieldCatalog.Set, actorId, wordings, RenameOperation, "PatientRequestFieldsUpdated");

    /// <summary>Removes the override of one field, so it prints the wording the page was built with again.</summary>
    public static Task<bool> ResetAsync(int actorId, string fieldKey) =>
        WordingStore.ResetAsync(RequestFieldCatalog.Set, actorId, fieldKey, ResetOperation, "PatientRequestFieldReset");

    /// <summary>
    /// Removes the overrides of the letterhead lines, which are the only wordings the manager shows. A rename of any
    /// other part of the page stands, because nothing on that card displays it and a reset nobody can see the result of
    /// would take away wording the vendor never chose to change there.
    /// </summary>
    public static Task<int> ResetLetterheadAsync(int actorId) =>
        WordingStore.ResetGroupAsync(RequestFieldCatalog.Set, actorId, RequestFieldCatalog.LetterheadGroup,
            ResetOperation, "PatientRequestFieldsReset");

    /// <summary>Settings row that carries the head this workstation puts in front of every Patient ID.</summary>
    public const string PatientPrefixSettingKey = "patient_id.prefix";

    /// <summary>
    /// The head of the Patient IDs this workstation issues, which is the one the application was built with until the
    /// vendor chooses another. Read without an account because the request page previews an identifier while its
    /// laboratory types are being ticked, and a settings row of this kind holds no patient data.
    /// </summary>
    public static async Task<string> ReadPatientPrefixAsync()
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var command = new SqliteCommand("SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;", connection);
        command.Parameters.Add("@key", SqliteType.Text).Value = PatientPrefixSettingKey;
        var stored = await command.ExecuteScalarAsync() as string;
        return PatientIdentifier.ValidatePrefix(stored) is null ? PatientIdentifier.NormalizePrefix(stored) : PatientIdentifier.OrganizationPrefix;
    }

    /// <summary>Chooses the head of this workstation's Patient IDs, storing the shipped one when the box is left empty.</summary>
    public static Task<int> SavePatientPrefixAsync(int actorId, string? typed)
    {
        var prefix = PatientIdentifier.NormalizePrefix(typed);
        if (prefix.Length == 0) prefix = PatientIdentifier.OrganizationPrefix;
        var error = PatientIdentifier.ValidatePrefix(prefix);
        if (error is not null) throw new ArgumentException(error, nameof(typed));
        return ApplyPatientPrefixAsync(actorId, prefix, removeRow: string.Equals(prefix,
            PatientIdentifier.OrganizationPrefix, StringComparison.Ordinal));
    }

    /// <summary>Puts the head the application was built with back on every Patient ID of this workstation.</summary>
    public static Task<int> ResetPatientPrefixAsync(int actorId) =>
        ApplyPatientPrefixAsync(actorId, PatientIdentifier.OrganizationPrefix, removeRow: true);

    /// <summary>
    /// Moves the head of this workstation's Patient IDs and re-heads the identifiers the database already holds, in one
    /// transaction, so no request is ever read under a head the workstation does not issue. Only the head moves: the
    /// laboratory code and the scrambled segment are the issued identifier, and because they are kept an identifier
    /// cannot collide with another by being re-headed. The head that already stands is no change, so saving it twice
    /// writes and audits nothing. Audit lines and the PDFs already written keep the text they were issued with, because
    /// those are records of what was once printed.
    /// </summary>
    private static async Task<int> ApplyPatientPrefixAsync(int actorId, string prefix, bool removeRow)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizeSuperAdminAsync(connection, transaction, actorId, PrefixOperation);
        var stored = await ReadStoredPrefixAsync(connection, transaction);
        var standing = PatientIdentifier.ValidatePrefix(stored) is null ? PatientIdentifier.NormalizePrefix(stored) : PatientIdentifier.OrganizationPrefix;
        if (standing == prefix && stored == (removeRow ? null : prefix))
        {
            await transaction.CommitAsync();
            return 0;
        }
        var reheaded = standing != prefix ? await ReheadPatientIdsAsync(connection, transaction, standing, prefix) : 0;
        using (var setting = new SqliteCommand(removeRow
                ? "DELETE FROM ApplicationSettings WHERE SettingKey = @key;"
                : """
                    INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES (@key, @value)
                    ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
                    """, connection, transaction))
        {
            setting.Parameters.Add("@key", SqliteType.Text).Value = PatientPrefixSettingKey;
            if (!removeRow) setting.Parameters.Add("@value", SqliteType.Text).Value = prefix;
            await setting.ExecuteNonQueryAsync();
        }
        await AuditService.RecordAsync(connection, transaction, actorId, "PatientIdPrefixUpdated",
            details: $"Patient IDs of this workstation now head with {prefix}: {reheaded} saved identifier(s) re-headed.");
        await transaction.CommitAsync();
        return reheaded;
    }

    /// <summary>
    /// Rewrites the head of every stored identifier that carries the old one and answers how many were moved. A re-headed
    /// identifier that another request already holds is refused before anything changes, because the unique index would
    /// otherwise fail halfway through the transaction and say nothing the vendor can act on.
    /// </summary>
    private static async Task<int> ReheadPatientIdsAsync(SqliteConnection connection, SqliteTransaction transaction,
        string previous, string prefix)
    {
        var oldHead = previous + "-";
        var tailFrom = oldHead.Length + 1;
        using (var clash = new SqliteCommand("""
            SELECT COUNT(*) FROM laboratoryrequest AS moving
            WHERE substr(moving.PatientId, 1, @headLength) = @oldHead
                AND EXISTS (SELECT 1 FROM laboratoryrequest AS standing
                    WHERE standing.PatientId = @newHead || substr(moving.PatientId, @tailFrom)
                        AND substr(standing.PatientId, 1, @headLength) <> @oldHead);
            """, connection, transaction))
        {
            clash.Parameters.Add("@headLength", SqliteType.Integer).Value = oldHead.Length;
            clash.Parameters.Add("@tailFrom", SqliteType.Integer).Value = tailFrom;
            clash.Parameters.Add("@oldHead", SqliteType.Text).Value = oldHead;
            clash.Parameters.Add("@newHead", SqliteType.Text).Value = prefix + "-";
            if (Convert.ToInt32(await clash.ExecuteScalarAsync()) > 0)
                throw new InvalidOperationException(
                    $"A request already carries a Patient ID headed {prefix}, so the identifiers cannot be moved without a clash. " +
                    "Choose another start or delete that request first.");
        }
        using var rehead = new SqliteCommand("""
            UPDATE laboratoryrequest SET PatientId = @newHead || substr(PatientId, @tailFrom)
            WHERE substr(PatientId, 1, @headLength) = @oldHead;
            """, connection, transaction)
        {
            Parameters =
            {
                new SqliteParameter("@newHead", SqliteType.Text) { Value = prefix + "-" },
                new SqliteParameter("@tailFrom", SqliteType.Integer) { Value = tailFrom },
                new SqliteParameter("@headLength", SqliteType.Integer) { Value = oldHead.Length },
                new SqliteParameter("@oldHead", SqliteType.Text) { Value = oldHead }
            }
        };
        return await rehead.ExecuteNonQueryAsync();
    }

    /// <summary>The head stored inside the caller's transaction, so an issuing request reads the head it writes under.</summary>
    internal static async Task<string> ReadPatientPrefixAsync(SqliteConnection connection, SqliteTransaction transaction)
    {
        var stored = await ReadStoredPrefixAsync(connection, transaction);
        return PatientIdentifier.ValidatePrefix(stored) is null ? PatientIdentifier.NormalizePrefix(stored) : PatientIdentifier.OrganizationPrefix;
    }

    /// <summary>The row as it stands, which may be a head the application cannot use and therefore is not one.</summary>
    private static async Task<string?> ReadStoredPrefixAsync(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = new SqliteCommand("SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;", connection, transaction);
        command.Parameters.Add("@key", SqliteType.Text).Value = PatientPrefixSettingKey;
        return await command.ExecuteScalarAsync() as string;
    }
}
