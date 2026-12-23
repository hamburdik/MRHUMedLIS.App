using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using MRHUMedLIS.App.Services;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage.Streams;

namespace MRHUMedLIS.App;

/// <summary>
/// The municipality seal and the laboratory logo wherever a page draws them. Each surface reads the same letterhead
/// slot a report embeds, so one image chosen on the vendor page stands on the login page, in the window headers, on
/// the request form and in the printed report, and a slot nobody replaced keeps printing the file shipped with the
/// application. A page never asks whether a slot was replaced: the slot answers with what it prints, which is the
/// stored copy or the shipped file, so a reset reaches every page through the same door as a replacement.
/// </summary>
public static class LetterheadImages
{
    /// <summary>
    /// Raised once a slot has been replaced or reset. The page where the vendor picks an image is rarely the last page
    /// the operator looks at, so the windows already open redraw rather than waiting to be reopened.
    /// </summary>
    public static event EventHandler? Changed;

    /// <summary>Tells every window still open that what a slot prints has changed.</summary>
    public static void AnnounceChange() => Changed?.Invoke(null, EventArgs.Empty);

    /// <summary>
    /// Paints one image with what its slot prints now. The file is read away from the UI thread because the data
    /// directory can be held by a backup, and the decoded image reaches the control once that read is back, because a
    /// window can be told about a new seal while it is busy with anything else. An unreadable image leaves the file the
    /// page was built with on screen, because a logo is decoration and must never empty a header.
    /// </summary>
    public static async Task ApplyAsync(Image? target, string slot)
    {
        if (target is null) return;
        byte[]? bytes;
        try { bytes = await Task.Run(() => ReportLetterhead.Load(slot)?.Bytes); }
        catch (Exception) { return; }
        if (bytes is not { Length: > 0 }) return;
        try
        {
            var bitmap = new BitmapImage();
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            await bitmap.SetSourceAsync(stream);
            target.Source = bitmap;
        }
        catch (Exception) { /* A logo that cannot be decoded is no reason to show an empty header. */ }
    }
}
