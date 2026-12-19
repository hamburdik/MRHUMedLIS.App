namespace MRHUMedLIS.App.Models;

/// <summary>One wording a workstation may rename: which part of the application prints it, what the manager calls it, and the wording it ships with.</summary>
public sealed record WordingDescriptor(string Key, string Group, string Row, string Designed);

/// <summary>
/// A set of fixed wordings that share one storage namespace, so the login page and the Patient Laboratory Request
/// page are renamed by the same engine while a reset of one set can never reach the rows of the other. Every query
/// of the store is bounded by the prefix of its own set, and a key is stable on purpose: what a clinic calls a
/// window or a field must not depend on how the application happens to be laid out in a later build.
/// </summary>
public sealed record WordingSet(
    string Prefix,
    string Noun,
    int MaxLength,
    IReadOnlyList<(string Key, string Title)> Groups,
    IReadOnlyList<WordingDescriptor> Fields)
{
    /// <summary>How many characters of a settings key the prefix occupies, so a stored key can be read back.</summary>
    public int PrefixLength => Prefix.Length;

    /// <summary>Stored settings key of one wording, kept out of the way of the other workstation settings.</summary>
    public string SettingKey(string key) => Prefix + key;

    public IEnumerable<WordingDescriptor> InGroup(string group) => Fields.Where(field => field.Group == group);

    public string GroupTitle(string group) => Groups.First(entry => entry.Key == group).Title;

    public WordingDescriptor? Find(string key) => Fields.FirstOrDefault(field => field.Key == key);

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
}
