using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MRHUMedLIS.App.Services;

public static class SessionDialogs
{
    private static readonly ConditionalWeakTable<XamlRoot, object> ExpiredRoots = new();

    public static bool IsExpired(XamlRoot root) => ExpiredRoots.TryGetValue(root, out _);

    public static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        if (IsExpired(dialog.XamlRoot)) return ContentDialogResult.None;
        return await dialog.ShowAsync();
    }

    public static void Expire(Window window)
    {
        var root = (FrameworkElement)window.Content;
        if (root.XamlRoot is { } xamlRoot)
        {
            ExpiredRoots.GetValue(xamlRoot, _ => new object());
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
            {
                HideDialogs(popup.Child);
                popup.IsOpen = false;
            }
        }
        root.Visibility = Visibility.Collapsed;
        window.AppWindow.Title = WindowBranding.Title("Session expired; finishing sign-out", AppWordingSettingsService.ReadForWindow());
    }

    private static void HideDialogs(DependencyObject element)
    {
        if (element is ContentDialog dialog) { dialog.Hide(); return; }
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
            HideDialogs(VisualTreeHelper.GetChild(element, index));
    }
}
