using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

/// <summary>
/// The wording this workstation chose for its own face: the clinic name on the login page, the header of the
/// laboratory entry page, and the name every title bar prints. They are stored apart from the Patient Laboratory
/// Request page under their own prefix, so resetting one set leaves the other standing, and no wording of this set
/// reaches a laboratory record. A window reads them without an account, because the login page has to name the clinic
/// before anyone signs in; only the active super.admin account may change them.
/// </summary>
public static class AppWordingSettingsService
{
    private const string RenameOperation = "rename the wording of the login page and the windows";
    private const string ResetOperation = "reset the wording of the login page and the windows";
    private const string StyleOperation = "style the wording of the login page and the windows";

    /// <summary>Stored settings key of one wording, kept out of the way of the request page and the other settings.</summary>
    public static string SettingKey(string key) => AppWordingCatalog.Set.SettingKey(key);

    /// <summary>The overrides this workstation carries for a signed in account, keyed by wording.</summary>
    public static Task<Dictionary<string, string>> ReadAsync(int actorId) =>
        WordingStore.ReadAsync(AppWordingCatalog.Set, actorId);

    /// <summary>The overrides this workstation carries, for a window that is being built and cannot await.</summary>
    public static Dictionary<string, string> ReadForWindow() => WordingStore.ReadWorkstation(AppWordingCatalog.Set);

    /// <summary>
    /// Reads this workstation's wordings and typography before the first window is built, so the thread that has to
    /// paint the login page never waits on the database. The application start calls it away from the UI thread because
    /// the first touch of the settings table is also the touch that prepares the schema.
    /// </summary>
    public static void PrepareForWindows() => WordingStore.PrepareWorkstation(AppWordingCatalog.Set);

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

    /// <summary>
    /// Removes the overrides of one section of this workstation's wording and leaves every other section standing, so
    /// resetting the login page cannot take the name of the windows with it.
    /// </summary>
    public static Task<int> ResetGroupAsync(int actorId, string group) =>
        WordingStore.ResetGroupAsync(AppWordingCatalog.Set, actorId, group, ResetOperation, "ApplicationWordingsReset");

    /// <summary>Stored settings key of the typography of one wording, kept apart from the wording rows.</summary>
    public static string StyleSettingKey(string key) => AppWordingCatalog.StyleSettingKey(key);

    /// <summary>The typography this workstation chose for its wordings, for a signed in account.</summary>
    public static Task<Dictionary<string, ReportFieldStyle>> ReadStylesAsync(int actorId) =>
        WordingStore.ReadStylesAsync(AppWordingCatalog.Set, actorId);

    /// <summary>The typography this workstation chose, for a window that is being built and cannot await.</summary>
    public static Dictionary<string, ReportFieldStyle> ReadStylesForWindow() =>
        WordingStore.ReadStylesWorkstation(AppWordingCatalog.Set);

    /// <summary>
    /// Chooses the typography of one wording. An empty style puts the application's own design back, and a choice that
    /// already stands audits nothing, so applying the same typography twice leaves the log alone.
    /// </summary>
    public static Task<bool> SaveStyleAsync(int actorId, string key, ReportFieldStyle style) =>
        WordingStore.SaveStyleAsync(AppWordingCatalog.Set, actorId, key, style, StyleOperation,
            style.IsEmpty ? "ApplicationWordingStyleCleared" : "ApplicationWordingStyled");
}
