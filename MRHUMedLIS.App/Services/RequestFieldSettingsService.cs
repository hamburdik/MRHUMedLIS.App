using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

/// <summary>
/// The wordings this workstation renamed on the Patient Laboratory Request page. One row per field in the shared
/// settings table under a fixed prefix, so a rename never touches a laboratory record, and a removed row makes the
/// field print the wording the page was built with. Only the super.admin account writes them, because they change
/// what every operator of this workstation reads.
/// </summary>
public static class RequestFieldSettingsService
{
    private const string RenameOperation = "rename the fields of the Patient Laboratory Request page";
    private const string ResetOperation = "reset the fields of the Patient Laboratory Request page";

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
}
