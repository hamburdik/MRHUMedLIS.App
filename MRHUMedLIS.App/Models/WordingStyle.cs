namespace MRHUMedLIS.App.Models;

/// <summary>
/// The typography one wording of this workstation prints in, kept in a settings row beside the wordings themselves.
/// A wording borrows the menu of the printed sheet, so the same eight families, the same sizes and the same palette
/// stand behind the login page as behind a report, and only a listed value can ever be stored. A row this class
/// cannot read back is dropped rather than guessed at, because a wording that prints in the text the application was
/// built with is never worse than a wording that prints in a half-read style.
/// </summary>
public static class WordingStyle
{
    private const char Pair = ';';
    private const char Member = '=';

    /// <summary>One stored style as the text of its settings row. An empty style has no row, so this is never called with one.</summary>
    public static string Encode(ReportFieldStyle style)
    {
        var parts = new List<string>(5);
        if (!string.IsNullOrEmpty(style.FontFamily)) parts.Add("font" + Member + style.FontFamily);
        if (style.FontSizePt is { } size) parts.Add("size" + Member + size.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
        if (style.Bold is { } bold) parts.Add("bold" + Member + (bold ? "1" : "0"));
        if (style.Italic is { } italic) parts.Add("italic" + Member + (italic ? "1" : "0"));
        if (!string.IsNullOrEmpty(style.ColorHex)) parts.Add("colour" + Member + style.ColorHex.ToUpperInvariant());
        return string.Join(Pair, parts);
    }

    /// <summary>The style a settings row carries, or null when the row is not a typography this application offers.</summary>
    public static ReportFieldStyle? Decode(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        var style = new ReportFieldStyle();
        foreach (var part in stored.Split(Pair, StringSplitOptions.RemoveEmptyEntries))
        {
            var split = part.IndexOf(Member);
            if (split <= 0 || split == part.Length - 1) return null;
            var name = part[..split];
            var value = part[(split + 1)..];
            switch (name)
            {
                case "font":
                    if (!ReportFieldStyle.FontFamilies.Contains(value)) return null;
                    style.FontFamily = value;
                    break;
                case "size":
                    if (!double.TryParse(value, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var points)) return null;
                    style.FontSizePt = points;
                    break;
                case "bold":
                    if (value is not ("0" or "1")) return null;
                    style.Bold = value == "1";
                    break;
                case "italic":
                    if (value is not ("0" or "1")) return null;
                    style.Italic = value == "1";
                    break;
                case "colour":
                    if (!ReportFieldStyle.Colors.Any(color => color.Hex.Equals(value, StringComparison.OrdinalIgnoreCase))) return null;
                    style.ColorHex = value;
                    break;
                default:
                    return null;
            }
        }
        return style.IsEmpty || style.Validate() is not null ? null : style;
    }

    /// <summary>What an operator chose, named the way the activity log and the manager have to repeat it.</summary>
    public static string Describe(ReportFieldStyle style)
    {
        var parts = new List<string>(5);
        if (!string.IsNullOrEmpty(style.FontFamily)) parts.Add(style.FontFamily);
        if (style.FontSizePt is { } size)
        {
            parts.Add(size.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "pt");
        }
        if (style.Bold is { } bold) parts.Add(bold ? "bold" : "plain weight");
        if (style.Italic is { } italic) parts.Add(italic ? "italic" : "upright");
        if (!string.IsNullOrEmpty(style.ColorHex))
        {
            var label = ReportFieldStyle.Colors.FirstOrDefault(color =>
                color.Hex.Equals(style.ColorHex, StringComparison.OrdinalIgnoreCase)).Label;
            parts.Add(string.IsNullOrEmpty(label) ? style.ColorHex : label);
        }
        return string.Join(", ", parts);
    }
}
