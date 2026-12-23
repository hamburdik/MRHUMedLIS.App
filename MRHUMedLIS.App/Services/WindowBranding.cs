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
        ApplySealIcon(window);
        window.AppWindow.TitleBar.IconShowOptions = IconShowOptions.ShowIconAndSystemMenu;
    }

    /// <summary>
    /// The caption and taskbar icon of a window is the municipality seal, so a workstation that replaced its seal
    /// carries it everywhere the window shows. A seal stored as a JPEG has no icon container, and a seal that cannot be
    /// read leaves the icon shipped with the application standing; a caption must never fail a window that is opening.
    /// </summary>
    public static void ApplySealIcon(Window window)
    {
        // A replaced seal prints as a real icon file, which is what a caption and the taskbar read.
        var caption = ReportLetterhead.CaptionIconPath();
        window.AppWindow.SetIcon(caption ?? Path.Combine(AppContext.BaseDirectory, "Assets", "MALUNGON.ico"));
    }

    /// <summary>What one window's title bar says: the clinic's name, then the module wording this window was built for.</summary>
    public static string Title(string module, IReadOnlyDictionary<string, string> stored) =>
        AppWordingCatalog.Effective(AppWordingCatalog.ApplicationNameKey, stored) + " — " +
        AppWordingCatalog.ModuleTitle(module, stored);
}
