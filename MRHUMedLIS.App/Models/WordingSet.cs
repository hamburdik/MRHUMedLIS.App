namespace MRHUMedLIS.App.Models;

/// <summary>
/// One wording a workstation may rename: which part of the application prints it, what the manager calls it, the
/// wording it ships with, and whether the text it prints can be restyled at all. A wording that only reaches a native
/// title bar or the hint text of an input keeps the typeface the application gave it, so the manager offers no style
/// for it rather than a choice that would print nowhere.
/// </summary>
public sealed record WordingDescriptor(string Key, string Group, string Row, string Designed, bool Styleable = true);

/// <summary>
/// A set of fixed wordings that share one storage namespace, so the login page and the Patient Laboratory Request
/// page are renamed by the same engine while a reset of one set can never reach the rows of the other. Every query
/// of the store is bounded by the prefix of its own set, and a key is stable on purpose: what a clinic calls a
/// window or a field must not depend on how the application happens to be laid out in a later build.
/// </summary>
/// <param name="StylePrefix">
/// Namespace of the typography chosen for these wordings, or null when the set is renamed but never restyled. It is
/// kept apart from the wordings themselves so a reset of the names leaves the chosen typefaces standing.
/// </param>
public sealed record WordingSet(
    string Prefix,
    string Noun,
    int MaxLength,
    IReadOnlyList<(string Key, string Title)> Groups,
    IReadOnlyList<WordingDescriptor> Fields,
    string? StylePrefix = null)
{
    /// <summary>How many characters of a settings key the prefix occupies, so a stored key can be read back.</summary>
    public int PrefixLength => Prefix.Length;

    /// <summary>Whether this set offers a chosen typography alongside its wordings.</summary>
    public bool CarriesStyles => StylePrefix is not null;

    /// <summary>How many characters of a settings key the typography prefix occupies, so a stored key can be read back.</summary>
    public int StylePrefixLength => (StylePrefix ?? string.Empty).Length;

    /// <summary>Stored settings key of one wording, kept out of the way of the other workstation settings.</summary>
    public string SettingKey(string key) => Prefix + key;

    /// <summary>Stored settings key of the typography of one wording, in its own namespace apart from the wordings.</summary>
    public string StyleSettingKey(string key) => StylePrefix + key;

    public IEnumerable<WordingDescriptor> InGroup(string group) => Fields.Where(field => field.Group == group);

    public string GroupTitle(string group) => Groups.First(entry => entry.Key == group).Title;

    public WordingDescriptor? Find(string key) => Fields.FirstOrDefault(field => field.Key == key);

    /// <summary>Whether the manager may offer a typography for one wording at all.</summary>
    public bool IsStyleable(string key) => Find(key)?.Styleable ?? false;

    /// <summary>The wording the application was built with, which is also what a wording prints once its override is removed.</summary>
    public string Designed(string key) => Find(key)?.Designed ?? key;

    /// <summary>What the manager calls a wording, so a result line and an audit entry name it alike.</summary>
    public string Row(string key) => Find(key)?.Row ?? key;

    /// <summary>What one wording prints: the stored override when this workstation carries one, otherwise the designed wording.</summary>
    public string Effective(string key, IReadOnlyDictionary<string, string> stored) =>
        stored.TryGetValue(key, out var wording) && wording.Length > 0 ? wording : Designed(key);

    /// <summary>The typed wording without the padding around it. Blank stands for the designed wording.</summary>
    public static string Normalize(string? value) => (value ?? string.Empty).Trim();

    /// <summary>Why a typed wording cannot be stored, or null when it can.</summary>
    public string? Validate(string key, string? value)
    {
        if (Find(key) is null) return $"There is no {Noun} named {key}.";
        var wording = Normalize(value);
        if (wording.Length == 0) return null;
        if (wording.Length > MaxLength) return $"{Row(key)} must be {MaxLength} characters or shorter.";
        if (wording.Any(char.IsControl)) return $"{Row(key)} must not contain a control character.";
        return null;
    }

    /// <summary>Why no typography can be stored for one wording, or null when the manager may offer a style for it.</summary>
    public string? ValidateStyleKey(string key)
    {
        if (!CarriesStyles) return $"This {Noun} carries no chosen typography.";
        if (Find(key) is null) return $"There is no {Noun} named {key}.";
        return IsStyleable(key) ? null : $"{Row(key)} prints where the typeface of this application cannot reach.";
    }
}
