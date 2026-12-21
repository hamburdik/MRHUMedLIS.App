using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;
using System.Globalization;

namespace MRHUMedLIS.App;

/// <summary>
/// The typography of one wording of this workstation, offered the way the printed sheet offers it: the same fonts,
/// the same sizes and the same palette, with everything left on "(as printed)" standing for the design the
/// application shipped with. A wording is styled here and nowhere else, so the login page and the app bar cannot be
/// given a typeface that no other part of the clinic can print.
/// </summary>
public static class WordingStyleDialog
{
    private const string AsPrinted = "(as printed)";

    /// <summary>What the operator chose, or nothing at all when the dialog was cancelled.</summary>
    public sealed record Choice(ReportFieldStyle Style, bool Cleared);

    public static async Task<Choice?> ShowAsync(XamlRoot root, string label, string sample, ReportFieldStyle current)
    {
        var fonts = new List<string> { AsPrinted };
        fonts.AddRange(ReportFieldStyle.FontFamilies);
        var font = new ComboBox
        {
            Header = "Font",
            ItemsSource = fonts,
            SelectedItem = current.FontFamily ?? AsPrinted,
            HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 260
        };
        AutomationProperties.SetAutomationId(font, "WordingStyleFontCombo");
        var sizes = new List<string> { AsPrinted };
        sizes.AddRange(ReportFieldStyle.FontSizesPt.Select(points => SizeLabel(points)));
        var size = new ComboBox
        {
            Header = "Size (pt)",
            ItemsSource = sizes,
            SelectedItem = current.FontSizePt is { } storedSize ? SizeLabel(storedSize) : AsPrinted,
            HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 260
        };
        AutomationProperties.SetAutomationId(size, "WordingStyleSizeCombo");
        var bold = new CheckBox { Content = "Bold", IsThreeState = true, IsChecked = current.Bold };
        AutomationProperties.SetAutomationId(bold, "WordingStyleBoldCheck");
        var italic = new CheckBox { Content = "Italic", IsThreeState = true, IsChecked = current.Italic };
        AutomationProperties.SetAutomationId(italic, "WordingStyleItalicCheck");
        var colourNames = new List<string> { AsPrinted };
        colourNames.AddRange(ReportFieldStyle.Colors.Select(colour => colour.Label));
        var colour = new ComboBox
        {
            Header = "Colour",
            ItemsSource = colourNames,
            SelectedItem = ColourLabelOf(current.ColorHex),
            HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 260
        };
        AutomationProperties.SetAutomationId(colour, "WordingStyleColourCombo");
        var hint = new TextBlock
        {
            Text = "Click Bold or Italic twice to force the plain printing, three times to leave it as the application designs it.",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x5A, 0x5A, 0x5A))
        };
        var preview = new TextBlock
        {
            Text = sample + " 0123456789",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(8, 6, 8, 6)
        };
        AutomationProperties.SetAutomationId(preview, "WordingStyleSampleText");
        ReportFieldStyle ReadStyle() => new()
        {
            FontFamily = font.SelectedItem as string is { } family && family != AsPrinted ? family : null,
            FontSizePt = size.SelectedItem as string is { } sizeText && sizeText != AsPrinted
                ? double.Parse(sizeText, CultureInfo.InvariantCulture)
                : null,
            Bold = bold.IsChecked,
            Italic = italic.IsChecked,
            ColorHex = ColourHexOf(colour.SelectedItem as string)
        };
        void ShowStyle()
        {
            var style = ReadStyle();
            preview.FontFamily = new FontFamily(style.FontFamily ?? "Segoe UI");
            preview.FontSize = style.FontSizePt is { } points ? points * 96 / 72 : 12;
            preview.FontWeight = style.Bold == true ? FontWeights.Bold : FontWeights.Normal;
            preview.FontStyle = style.Italic == true ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal;
            preview.Foreground = new SolidColorBrush(style.ColorHex is { } hex && IsListedColour(hex)
                ? FromHex(hex)
                : Windows.UI.Color.FromArgb(255, 0x11, 0x11, 0x11));
        }
        font.SelectionChanged += (_, _) => ShowStyle();
        size.SelectionChanged += (_, _) => ShowStyle();
        bold.Click += (_, _) => ShowStyle();
        italic.Click += (_, _) => ShowStyle();
        colour.SelectionChanged += (_, _) => ShowStyle();
        ShowStyle();

        var form = new StackPanel { Spacing = 8, Width = 340 };
        form.Children.Add(font);
        form.Children.Add(size);
        form.Children.Add(bold);
        form.Children.Add(italic);
        form.Children.Add(colour);
        form.Children.Add(hint);
        form.Children.Add(new Border
        {
            Child = preview,
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(60, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Microsoft.UI.Colors.White)
        });
        var result = await SessionDialogs.ShowAsync(new ContentDialog
        {
            Title = "Text style of " + label,
            Content = new ScrollViewer { Content = form, MaxHeight = 480 },
            PrimaryButtonText = "Apply",
            SecondaryButtonText = "Clear style",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = root
        });
        if (result is not (ContentDialogResult.Primary or ContentDialogResult.Secondary)) return null;
        var chosen = result == ContentDialogResult.Secondary ? new ReportFieldStyle() : ReadStyle();
        var error = chosen.Validate();
        if (error is not null)
        {
            await SessionDialogs.ShowAsync(new ContentDialog
            {
                Title = "That style cannot print", Content = error, CloseButtonText = "OK",
                DefaultButton = ContentDialogButton.Close, XamlRoot = root
            });
            return null;
        }
        return new Choice(chosen, result == ContentDialogResult.Secondary);
    }

    private static string SizeLabel(double points) => points.ToString("0.#", CultureInfo.InvariantCulture);

    private static string ColourLabelOf(string? hex) => hex is null ? AsPrinted
        : ReportFieldStyle.Colors.FirstOrDefault(colour => colour.Hex.Equals(hex, StringComparison.OrdinalIgnoreCase)).Label
            ?? AsPrinted;

    private static string? ColourHexOf(string? label) => label is null or AsPrinted ? null
        : ReportFieldStyle.Colors.FirstOrDefault(colour => colour.Label == label).Hex;

    private static bool IsListedColour(string hex) => ReportFieldStyle.Colors.Any(colour =>
        colour.Hex.Equals(hex, StringComparison.OrdinalIgnoreCase));

    private static Windows.UI.Color FromHex(string hex) => Windows.UI.Color.FromArgb(255,
        Convert.ToByte(hex.Substring(1, 2), 16), Convert.ToByte(hex.Substring(3, 2), 16), Convert.ToByte(hex.Substring(5, 2), 16));
}
