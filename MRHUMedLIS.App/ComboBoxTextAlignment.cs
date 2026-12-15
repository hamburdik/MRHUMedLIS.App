using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MRHUMedLIS.App;

// WinUI 3 ComboBox has no TextAlignment property, so the editable text part inside its template
// has to be aligned directly. Set it from a style with local:ComboBoxTextAlignment.TextAlignment.
public static class ComboBoxTextAlignment
{
    public static readonly DependencyProperty TextAlignmentProperty = DependencyProperty.RegisterAttached(
        "TextAlignment", typeof(TextAlignment), typeof(ComboBoxTextAlignment),
        new PropertyMetadata(TextAlignment.Start, Apply));

    public static void SetTextAlignment(DependencyObject element, TextAlignment value) =>
        element.SetValue(TextAlignmentProperty, value);

    public static TextAlignment GetTextAlignment(DependencyObject element) =>
        (TextAlignment)element.GetValue(TextAlignmentProperty);

    private static void Apply(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ComboBox box) return;
        var alignment = (TextAlignment)e.NewValue;
        box.Loaded += (_, _) => Set(box, alignment);
        if (box.IsLoaded) Set(box, alignment);
    }

    private static void Set(ComboBox box, TextAlignment alignment)
    {
        if (EditableTextPart(box) is { } text) text.TextAlignment = alignment;
    }

    private static TextBox? EditableTextPart(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is TextBox box) return box;
            if (EditableTextPart(child) is { } nested) return nested;
        }
        return null;
    }
}
