using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Runtime.CompilerServices;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

/// <summary>
/// Paints the typography this workstation chose over the text of a window. A wording that carries no chosen style
/// prints exactly as the application built it, so the values a control shipped with are remembered the first time it
/// is styled and put back when its style is cleared, rather than guessed at from a default. The memory hangs off the
/// control itself, so a window that is reopened keeps the text it was built with instead of compounding a style.
/// </summary>
public static class WordingStyleApply
{
    private readonly record struct TextDesign(
        FontFamily Family, double Size, Windows.UI.Text.FontWeight Weight, Windows.UI.Text.FontStyle Style, Brush Foreground);

    private static readonly ConditionalWeakTable<DependencyObject, Dictionary<string, TextDesign>> Banks = new();

    public static void To(TextBlock target, string key, IReadOnlyDictionary<string, ReportFieldStyle> styles)
    {
        ArgumentNullException.ThrowIfNull(target);
        Apply(target, key, styles,
            () => new TextDesign(target.FontFamily, target.FontSize, target.FontWeight, target.FontStyle, target.Foreground),
            design =>
            {
                target.FontFamily = design.Family;
                target.FontSize = design.Size;
                target.FontWeight = design.Weight;
                target.FontStyle = design.Style;
                target.Foreground = design.Foreground;
            });
    }

    private static void Apply(DependencyObject target, string key, IReadOnlyDictionary<string, ReportFieldStyle> styles,
        Func<TextDesign> read, Action<TextDesign> write)
    {
        var bank = Banks.GetOrCreateValue(target);
        if (!bank.TryGetValue(key, out var design))
        {
            design = read();
            bank[key] = design;
        }
        if (!styles.TryGetValue(key, out var style) || style.Validate() is not null)
        {
            write(design);
            return;
        }
        write(new TextDesign(
            string.IsNullOrEmpty(style.FontFamily) ? design.Family : new FontFamily(style.FontFamily),
            style.FontSizePt is { } points ? points * 96d / 72d : design.Size,
            style.Bold is null ? design.Weight : style.Bold == true ? FontWeights.Bold : FontWeights.Normal,
            style.Italic is null ? design.Style : style.Italic == true ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
            style.ColorHex is { } hex && IsListedColour(hex) ? new SolidColorBrush(FromHex(hex)) : design.Foreground));
    }

    /// <summary>Whether a stored colour is one of the palette entries, because only those may reach a brush.</summary>
    private static bool IsListedColour(string hex) =>
        hex.Length == 7 && hex[0] == '#' && hex.Skip(1).All(Uri.IsHexDigit);

    private static Windows.UI.Color FromHex(string hex) => Windows.UI.Color.FromArgb(255,
        Convert.ToByte(hex[1..3], 16), Convert.ToByte(hex[3..5], 16), Convert.ToByte(hex[5..7], 16));
}
