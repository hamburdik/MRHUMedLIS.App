using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

/// <summary>
/// The wording this workstation chose for its own face: the login page, the header and app bar of the windows, and
/// the name every title bar prints. They are stored apart from the Patient Laboratory Request page under their own
/// prefix, so resetting one set leaves the other standing, and no wording of this set reaches a laboratory record.
/// A window reads them without an account, because the login page has to name the clinic before anyone signs in;
/// only the active super.admin account may change them.
/// </summary>
public static class AppWordingSettingsService
{
    private const string RenameOperation = "rename the wording of the login page and the windows";
    private const string ResetOperation = "reset the wording of the login page and the windows";

    /// <summary>Stored settings key of one wording, kept out of the way of the request page and the other settings.</summary>
    public static string SettingKey(string key) => AppWordingCatalog.Set.SettingKey(key);

    /// <summary>The overrides this workstation carries for a signed in account, keyed by wording.</summary>
    public static Task<Dictionary<string, string>> ReadAsync(int actorId) =>
        WordingStore.ReadAsync(AppWordingCatalog.Set, actorId);

    /// <summary>The overrides this workstation carries, for a window that is being built and cannot await.</summary>
    public static Dictionary<string, string> ReadForWindow() => WordingStore.ReadWorkstation(AppWordingCatalog.Set);

    /// <summary>The overrides this workstation carries, read away from the UI thread without an account.</summary>
    public static Task<Dictionary<string, string>> ReadWorkstationAsync() =>
        WordingStore.ReadWorkstationAsync(AppWordingCatalog.Set);

    /// <summary>Stores the staged wordings, auditing only the ones that actually changed.</summary>
    public static Task<int> SaveAsync(int actorId, IReadOnlyDictionary<string, string?> wordings) =>
        WordingStore.SaveAsync(AppWordingCatalog.Set, actorId, wordings, RenameOperation, "ApplicationWordingsUpdated");

    /// <summary>Removes the override of one wording, so it prints the wording the application was built with again.</summary>
    public static Task<bool> ResetAsync(int actorId, string key) =>
        WordingStore.ResetAsync(AppWordingCatalog.Set, actorId, key, ResetOperation, "ApplicationWordingReset");

    /// <summary>Removes every override of this set. Returns how many wordings went back to their designed wording.</summary>
    public static Task<int> ResetAllAsync(int actorId) =>
        WordingStore.ResetAllAsync(AppWordingCatalog.Set, actorId, ResetOperation, "ApplicationWordingsReset");
}
