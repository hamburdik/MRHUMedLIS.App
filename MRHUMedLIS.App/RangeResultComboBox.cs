using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MRHUMedLIS.App;

public sealed partial class RangeResultComboBox : ComboBox
{
    public static readonly DependencyProperty RangePositionProperty = DependencyProperty.Register(
        nameof(RangePosition), typeof(int), typeof(RangeResultComboBox),
        new PropertyMetadata(0, (sender, _) => ((RangeResultComboBox)sender).UpdateColor()));

    private readonly SolidColorBrush _brush = new(Color.FromArgb(0xFF, 0x11, 0x18, 0x27));

    public RangeResultComboBox()
    {
        Resources["ComboBoxForeground"] = _brush;
        Resources["ComboBoxForegroundPointerOver"] = _brush;
        Resources["ComboBoxForegroundPressed"] = _brush;
        Resources["ComboBoxForegroundFocused"] = _brush;
        Resources["ComboBoxForegroundFocusedPressed"] = _brush;
        Resources["TextControlForeground"] = _brush;
        Resources["TextControlForegroundPointerOver"] = _brush;
        Resources["TextControlForegroundFocused"] = _brush;
        Foreground = _brush;
    }

    public int RangePosition
    {
        get => (int)GetValue(RangePositionProperty);
        set => SetValue(RangePositionProperty, value);
    }

    private void UpdateColor() => _brush.Color = RangePosition switch
    {
        < 0 => Color.FromArgb(0xFF, 0, 0x4E, 0xD6),
        > 0 => Color.FromArgb(0xFF, 0xD1, 0x1A, 0x1A),
        _ => Color.FromArgb(0xFF, 0x11, 0x18, 0x27)
    };
}
