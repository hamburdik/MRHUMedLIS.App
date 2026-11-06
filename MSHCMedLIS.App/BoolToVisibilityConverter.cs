using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MSHCMedLIS.App;

public sealed partial class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        value is Visibility.Visible;
}

public sealed partial class BoolToFontWeightConverter : IValueConverter
{
    // The workbook input styles already request SemiBold; this binding overrides that weight only
    // for an out-of-range result, so the false branch must repeat SemiBold instead of Normal.
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.SemiBold;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed partial class ReadOnlyFieldBackgroundConverter : IValueConverter
{
    private static readonly SolidColorBrush ReadOnly = new(Color.FromArgb(0xFF, 0xDE, 0xD9, 0xDB));
    private static readonly SolidColorBrush Editable = new(Color.FromArgb(0xFF, 0xAC, 0xC9, 0xE6));

    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? ReadOnly : Editable;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed partial class ReadOnlyFieldPlaceholderConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? string.Empty : "Input Data Here";

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed partial class ReleaseForegroundConverter : IValueConverter
{
    private static readonly SolidColorBrush Unreleased = new(Color.FromArgb(0xFF, 0xFF, 0x00, 0x00));
    private static readonly SolidColorBrush Released = new(Color.FromArgb(0xFF, 0x00, 0x00, 0x00));

    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is null ? Unreleased : Released;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
