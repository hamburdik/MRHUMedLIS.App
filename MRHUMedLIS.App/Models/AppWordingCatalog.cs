namespace MRHUMedLIS.App.Models;

/// <summary>
/// Every fixed wording outside the request form that names this clinic to its staff: the clinic name on the login
/// page, the header of the laboratory entry page, and the name and module every window title bar prints. These are the
/// wordings an operator reads before any request exists, so they are stored apart from the Patient Laboratory Request
/// page and read without a signed in account. The standing controls of the face — an input label, a button, a tab, a
/// link — are deliberately not here: they print the text the application ships with. A module that the application
/// never brands still prints the text it was handed, so a new window is never titled with a key nobody catalogued.
/// </summary>
public static class AppWordingCatalog
{
    /// <summary>The longest wording a title bar, a header or a login control is designed to hold.</summary>
    public const int MaxWordingLength = 120;

    /// <summary>Settings namespace of these wordings, so resetting them cannot reach the request page.</summary>
    public const string StoragePrefix = "application_wording.";

    /// <summary>
    /// Settings namespace of the typography chosen for these wordings. It stands apart from the wordings so a reset of
    /// the names leaves the chosen typefaces, and a reset of the typefaces leaves the names.
    /// </summary>
    public const string StyleStoragePrefix = "application_style.";

    public const string BrandGroup = "brand";
    public const string HeaderGroup = "header";
    public const string TitleGroup = "title";

    public const string ApplicationNameKey = "app.name";

    public static readonly IReadOnlyList<(string Key, string Title)> Groups =
    ((string Key, string Title)[])[
        (BrandGroup, "Login page"),
        (HeaderGroup, "Top header and title bar of the laboratory entry page"),
        (TitleGroup, "Window titles")
    ];

    public static readonly IReadOnlyList<WordingDescriptor> All =
    (WordingDescriptor[])[
        new("login.brandFirst", BrandGroup, "First line of the clinic name", "Malungon"),
        new("login.brandSecond", BrandGroup, "Second line of the clinic name", "RHU Clinical Laboratory"),
        new("header.entryRole", HeaderGroup, "Laboratory entry header", "Medical Laboratory Scientist(MLS)/Medical Technologist(MT)"),
        // Both halves of the title bar of the window that prints that header are renamed beside it, so the vendor
        // reads the bar the way the operator will. The bar itself prints in Windows' own text, so the module wording
        // is renamed here but never restyled, while the application name is restyled wherever it prints as text.
        new("title.entry", HeaderGroup, "Title bar of the laboratory entry window", "Laboratory Entry", Styleable: false),
        new(ApplicationNameKey, HeaderGroup, "Application name", "Malungon RHU Clinical Laboratory"),
        // A native title bar prints in Windows' own text, so these wordings are renamed but never restyled.
        new("title.login", TitleGroup, "Login window", "Login", Styleable: false),
        new("title.dashboard", TitleGroup, "Administrator window", "Dashboard", Styleable: false),
        new("title.register", TitleGroup, "Create account window", "Create Account", Styleable: false),
        new("title.report", TitleGroup, "Report preview window", "PDF Preview", Styleable: false),
        new("title.license", TitleGroup, "License activation window", "License Activation", Styleable: false),
        new("title.requestDetails", TitleGroup, "Date and time collected window", "Date and Time Collected", Styleable: false),
        new("title.session", TitleGroup, "Session expired window", "Session expired; finishing sign-out", Styleable: false)
    ];

    /// <summary>The application wordings as the shared wording engine sees them: their own namespace and length limit.</summary>
    public static WordingSet Set { get; } = new(StoragePrefix, "application wording", MaxWordingLength, Groups, All, StyleStoragePrefix);

    public static IEnumerable<WordingDescriptor> InGroup(string group) => Set.InGroup(group);

    public static string GroupTitle(string group) => Set.GroupTitle(group);

    public static WordingDescriptor? Find(string key) => Set.Find(key);

    public static string Designed(string key) => Set.Designed(key);

    public static string Row(string key) => Set.Row(key);

    /// <summary>Whether one wording prints on text this application can restyle.</summary>
    public static bool IsStyleable(string key) => Set.IsStyleable(key);

    /// <summary>Settings key of the typography of one wording, in its own namespace apart from the wordings.</summary>
    public static string StyleSettingKey(string key) => Set.StyleSettingKey(key);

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
