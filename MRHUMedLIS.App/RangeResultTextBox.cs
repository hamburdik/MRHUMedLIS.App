using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MRHUMedLIS.App;

public sealed partial class RangeResultTextBox : TextBox
{
    public static readonly DependencyProperty RangePositionProperty = DependencyProperty.Register(
        nameof(RangePosition), typeof(int), typeof(RangeResultTextBox),
        new PropertyMetadata(0, (sender, _) => ((RangeResultTextBox)sender).UpdateColor()));

    private static readonly Color Within = Color.FromArgb(0xFF, 0x11, 0x18, 0x27);
    private static readonly Color Below = Color.FromArgb(0xFF, 0x00, 0x4E, 0xD6);
    private static readonly Color Above = Color.FromArgb(0xFF, 0xD1, 0x1A, 0x1A);

    private readonly SolidColorBrush _brush = new(Within);

    public RangeResultTextBox()
    {
        // The TextBox template switches its text brush on hover and focus, so those theme brushes share the range color.
        Resources["TextControlForeground"] = _brush;
        Resources["TextControlForegroundPointerOver"] = _brush;
        Resources["TextControlForegroundFocused"] = _brush;
        Foreground = _brush;
    }

    // -1 below the reference range (blue), 1 above it (red), 0 default text color.
    public int RangePosition
    {
        get => (int)GetValue(RangePositionProperty);
        set => SetValue(RangePositionProperty, value);
    }

    private void UpdateColor() =>
        _brush.Color = RangePosition switch { < 0 => Below, > 0 => Above, _ => Within };
}
