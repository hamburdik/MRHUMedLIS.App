using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

/// <summary>
/// The name a window prints in its title bar. A workstation that renamed its clinic reads its own name here too, so
/// the wording is taken from the settings table rather than from the text the application ships with. The read never
/// fails a window: an unreachable database leaves the designed name standing.
/// </summary>
public static class WindowBranding
{
    public static void Apply(Window window, string module)
    {
        window.AppWindow.Title = Title(module, AppWordingSettingsService.ReadForWindow());
        window.AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "MALUNGON.ico"));
        window.AppWindow.TitleBar.IconShowOptions = IconShowOptions.ShowIconAndSystemMenu;
    }

    /// <summary>What one window's title bar says: the clinic's name, then the module wording this window was built for.</summary>
    public static string Title(string module, IReadOnlyDictionary<string, string> stored) =>
        AppWordingCatalog.Effective(AppWordingCatalog.ApplicationNameKey, stored) + " — " +
        AppWordingCatalog.ModuleTitle(module, stored);
}
