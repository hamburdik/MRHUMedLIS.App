using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace MSHCMedLIS.App.Services;

public static class WindowBranding
{
    public static void Apply(Window window, string module)
    {
        window.AppWindow.Title = $"MSHCMediLIS — {module}";
        window.AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "MALUNGON.ico"));
        window.AppWindow.TitleBar.IconShowOptions = IconShowOptions.ShowIconAndSystemMenu;
    }
}
