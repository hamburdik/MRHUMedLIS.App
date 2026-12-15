using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace MRHUMedLIS.App.Services;

public static class WindowBranding
{
    public static void Apply(Window window, string module)
    {
        window.AppWindow.Title = $"Malungon RHU Clinical Laboratory — {module}";
        window.AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "MALUNGON.ico"));
        window.AppWindow.TitleBar.IconShowOptions = IconShowOptions.ShowIconAndSystemMenu;
    }
}
