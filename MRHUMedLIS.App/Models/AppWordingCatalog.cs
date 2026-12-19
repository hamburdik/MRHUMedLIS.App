namespace MRHUMedLIS.App.Models;

/// <summary>
/// Every fixed wording outside the request form that names this clinic to its staff: the login page, the header and
/// app bar of the windows, and the name and module every window title bar prints. These are the wordings an operator
/// reads before any request exists, so they are stored apart from the Patient Laboratory Request page and read
/// without a signed in account. A module that the application never brands still prints the text it was handed, so a
/// new window is never titled with a key nobody catalogued.
/// </summary>
public static class AppWordingCatalog
{
    /// <summary>The longest wording a title bar, a header or a login control is designed to hold.</summary>
    public const int MaxWordingLength = 120;

    /// <summary>Settings namespace of these wordings, so resetting them cannot reach the request page.</summary>
    public const string StoragePrefix = "application_wording.";

    public const string BrandGroup = "brand";
    public const string HeaderGroup = "header";
    public const string TitleGroup = "title";

    public const string ApplicationNameKey = "app.name";

    public static readonly IReadOnlyList<(string Key, string Title)> Groups =
    [
        (BrandGroup, "Login page"),
        (HeaderGroup, "Top header and app bar"),
        (TitleGroup, "Application name and window titles")
    ];

    public static readonly IReadOnlyList<WordingDescriptor> All =
    [
        new("login.brandFirst", BrandGroup, "First line of the clinic name", "Malungon"),
        new("login.brandSecond", BrandGroup, "Second line of the clinic name", "RHU Clinical Laboratory"),
        new("login.username", BrandGroup, "Username label", "Username"),
        new("login.password", BrandGroup, "Password label", "Password"),
        new("login.showPassword", BrandGroup, "Show password switch", "Show Password"),
        new("login.forgotPassword", BrandGroup, "Forgot password link", "Forgot Password"),
        new("login.captcha", BrandGroup, "Captcha label", "Captcha"),
        new("login.captchaHint", BrandGroup, "Captcha input hint", "Enter the code shown above"),
        new("login.signIn", BrandGroup, "Login button", "LOGIN"),
        new("login.clear", BrandGroup, "Clear button", "CLEAR"),
        new("login.noAccount", BrandGroup, "Create account notice", "Don't Have an Account"),
        new("login.createAccount", BrandGroup, "Create account link", "Create Account"),
        new("header.entryRole", HeaderGroup, "Laboratory entry header", "Medical Laboratory Scientist(MLS)/Medical Technologist(MT)"),
        new("tab.laboratoryEntries", HeaderGroup, "Laboratory entries tab", "Laboratory Entries"),
        new("button.administration", HeaderGroup, "Administration button", "Administration"),
        new("button.signOut", HeaderGroup, "Sign out button of the entry page", "Sign Out"),
        new("header.administrator", HeaderGroup, "Administrator header", "Laboratory Administrator"),
        new("button.adminSignOut", HeaderGroup, "Sign out button of the dashboard", "Sign out"),
        new(ApplicationNameKey, TitleGroup, "Application name", "Malungon RHU Clinical Laboratory"),
        new("title.login", TitleGroup, "Login window", "Login"),
        new("title.entry", TitleGroup, "Laboratory entry window", "Laboratory Entry"),
        new("title.dashboard", TitleGroup, "Administrator window", "Dashboard"),
        new("title.register", TitleGroup, "Create account window", "Create Account"),
        new("title.report", TitleGroup, "Report preview window", "PDF Preview"),
        new("title.license", TitleGroup, "License activation window", "License Activation"),
        new("title.session", TitleGroup, "Session expired window", "Session expired; finishing sign-out")
    ];

    /// <summary>The application wordings as the shared wording engine sees them: their own namespace and length limit.</summary>
    public static WordingSet Set { get; } = new(StoragePrefix, "application wording", MaxWordingLength, Groups, All);

    public static IEnumerable<WordingDescriptor> InGroup(string group) => Set.InGroup(group);

    public static string GroupTitle(string group) => Set.GroupTitle(group);

    public static WordingDescriptor? Find(string key) => Set.Find(key);

    public static string Designed(string key) => Set.Designed(key);

    public static string Row(string key) => Set.Row(key);

    public static string Effective(string key, IReadOnlyDictionary<string, string> stored) => Set.Effective(key, stored);

    public static string Normalize(string? value) => WordingSet.Normalize(value);

    public static string? Validate(string key, string? value) => Set.Validate(key, value);

    /// <summary>
    /// What a window title bar prints after the application name: the stored module wording, the designed one, or the
    /// text the caller handed when no wording was catalogued for that window.
    /// </summary>
    public static string ModuleTitle(string module, IReadOnlyDictionary<string, string> stored)
    {
        var key = "title." + module;
        return Find(key) is null ? module : Effective(key, stored);
    }
}
