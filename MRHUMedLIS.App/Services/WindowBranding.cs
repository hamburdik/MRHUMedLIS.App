using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

/// <summary>
/// The name a window prints in its title bar: the clinic of this workstation, then the text the window was built for.
/// A workstation that renamed its clinic reads its own name here too, so the clinic is taken from the settings table
/// rather than from the text the application ships with, while a bar that names the work in hand keeps that name for
/// itself. The read never fails a window: an unreachable database leaves the designed name standing.
/// </summary>
public static class WindowBranding
{
    /// <summary>The one bar a workstation renames, which prints beside the header of the page it titles.</summary>
    public const string EntryModuleKey = "title.entry";

    public static void Apply(Window window, string title)
    {
        window.AppWindow.Title = Title(title, AppWordingSettingsService.ReadForWindow());
        ApplySealIcon(window);
        window.AppWindow.TitleBar.IconShowOptions = IconShowOptions.ShowIconAndSystemMenu;
    }

    /// <summary>The laboratory entry window, whose title bar the vendor renames along with the header above it.</summary>
    public static void ApplyEntry(Window window) => Apply(window, EntryTitle(AppWordingSettingsService.ReadForWindow()));

    /// <summary>What the title bar of the laboratory entry window says, which is the wording the vendor chose for it.</summary>
    public static string EntryTitle(IReadOnlyDictionary<string, string> stored) =>
        AppWordingCatalog.Effective(EntryModuleKey, stored);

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

    /// <summary>What one window's title bar says: the clinic's name, then the text this window was built for.</summary>
    public static string Title(string title, IReadOnlyDictionary<string, string> stored) =>
        AppWordingCatalog.Effective(AppWordingCatalog.ApplicationNameKey, stored) + " — " + title;
}
