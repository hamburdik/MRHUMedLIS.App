using MRHUMedLIS.App.Models;
using System.Collections.Concurrent;

namespace MRHUMedLIS.App.Services;

/// <summary>
/// The two letterhead logos of this workstation. A changed logo is copied into the clinic data directory under one
/// fixed name per slot, so a report reads back only that file and never the path the operator picked. Deleting the
/// copy makes the asset shipped with the application print again, which is how a report is reproduced years later.
/// </summary>
public static class ReportLetterhead
{
    /// <summary>The seal beside the municipality lines, shipped as MALUNGON.png.</summary>
    public const string MunicipalitySlot = "municipality";

    /// <summary>The laboratory logo, shipped as MRHU_Logo.png.</summary>
    public const string OfficeSlot = "office";

    public const int MaxImageBytes = 1024 * 1024;

    private const string FolderName = "Letterhead";

    /// <summary>The seal cut into an icon container, kept beside it so a window caption can show the same image.</summary>
    private const string CaptionFileName = "caption.ico";

    public static readonly IReadOnlyList<string> Slots = (string[])[MunicipalitySlot, OfficeSlot];

    /// <summary>Each shipped file is measured once, because every report of every signatory edit measures by it.</summary>
    private static readonly ConcurrentDictionary<string, double?> ShippedAspects = new(StringComparer.Ordinal);

    private static readonly IReadOnlyList<string> ImageExtensions = (string[])[".png", ".jpg", ".jpeg"];

    /// <summary>The logo one slot prints, with the type the browser needs to embed it.</summary>
    public sealed record LogoAsset(byte[] Bytes, string MimeType, string ShippedFileName);

    public static string DirectoryPath() => Path.Combine(AppConfig.DataDirectory, FolderName);

    public static string StoredPath(string slot) => Path.Combine(DirectoryPath(), SlotFileName(slot));

    /// <summary>Whether this slot prints a stored copy instead of the asset shipped with the application.</summary>
    public static bool IsReplaced(string slot)
    {
        try { return File.Exists(StoredPath(slot)); }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Names the logo of one slot as it is shown to the operator, so the drawer can say what prints now.
    /// </summary>
    public static string DisplayName(string slot) => slot switch
    {
        MunicipalitySlot => "Municipality seal",
        OfficeSlot => "Laboratory logo",
        _ => throw new ArgumentException("Unknown letterhead slot.", nameof(slot))
    };

    public static string ShippedFileName(string slot) => slot switch
    {
        MunicipalitySlot => "MALUNGON.png",
        OfficeSlot => "MRHU_Logo.png",
        _ => throw new ArgumentException("Unknown letterhead slot.", nameof(slot))
    };

    private static string SlotFileName(string slot) => slot switch
    {
        MunicipalitySlot => "letterhead-municipality.img",
        OfficeSlot => "letterhead-office.img",
        _ => throw new ArgumentException("Unknown letterhead slot.", nameof(slot))
    };

    /// <summary>
    /// What one slot prints: the stored copy when the clinic replaced the logo, otherwise the shipped asset. A
    /// stored copy that cannot be read falls back to the shipped file so a report always renders.
    /// </summary>
    public static LogoAsset? Load(string slot)
    {
        var path = StoredPath(slot);
        try
        {
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                if (info.Length is > 0 and <= MaxImageBytes)
                {
                    var bytes = File.ReadAllBytes(path);
                    var mime = LabSignatory.ImageType(bytes);
                    if (mime is not null) return new LogoAsset(bytes, mime, ShippedFileName(slot));
                }
            }
        }
        catch (IOException) { /* An unreadable replacement must not keep a saved report from printing. */ }
        catch (UnauthorizedAccessException) { /* The data directory can be held by a backup. */ }
        return LoadShipped(slot);
    }

    private static LogoAsset? LoadShipped(string slot)
    {
        var fileName = ShippedFileName(slot);
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        try
        {
            if (!File.Exists(path)) return null;
            return new LogoAsset(File.ReadAllBytes(path), "image/png", fileName);
        }
        catch (IOException) { /* An unavailable optional logo must not prevent a saved-data report. */ }
        catch (UnauthorizedAccessException) { /* Bundled assets are optional at this resource boundary. */ }
        return null;
    }

    /// <summary>
    /// The shape of the artwork a slot ships with, so a page can draw a replacement inside the room the file it
    /// replaced took rather than inside the replacement's own. Null when the shipped file cannot be measured, which
    /// leaves whatever measure the page already carries standing.
    /// </summary>
    public static double? ShippedAspect(string slot) => ShippedAspects.GetOrAdd(slot, ReadShippedAspect);

    private static double? ReadShippedAspect(string slot)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", ShippedFileName(slot));
            var head = new byte[24];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Read(head, 0, head.Length) < head.Length) return null;
            byte[] signature = [0x89, (byte)'P', (byte)'N', (byte)'G'];
            if (!head.AsSpan(0, signature.Length).SequenceEqual(signature)) return null;
            // The PNG header carries its own size as two big-endian numbers, which is all a page needs to measure by.
            var width = (head[16] << 24) | (head[17] << 16) | (head[18] << 8) | head[19];
            var height = (head[20] << 24) | (head[21] << 16) | (head[22] << 8) | head[23];
            return width > 0 && height > 0 ? (double)width / height : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Cheap identity of what a slot prints, so an embedded logo can be cached until it actually changes. Two
    /// reports render back to back for every signatory edit, and a replaced logo must show up at once.
    /// </summary>
    public static string Stamp(string slot)
    {
        var path = StoredPath(slot);
        try
        {
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                return $"stored:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
            }
        }
        catch (IOException) { /* The identity of an unreadable file is unknown, which is enough to skip the cache. */ }
        catch (UnauthorizedAccessException) { /* Same. */ }
        return "shipped";
    }

    /// <summary>Stores the chosen image as the logo of one slot. The shipped asset is never overwritten.</summary>
    public static void Apply(string slot, string sourcePath)
    {
        var error = ValidateSource(sourcePath);
        if (error is not null) throw new InvalidOperationException(error);
        var bytes = File.ReadAllBytes(sourcePath);
        if (LabSignatory.ImageType(bytes) is null) throw new InvalidOperationException("Choose a PNG or JPG logo image.");
        var target = StoredPath(slot);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        // Written under its slot name only once it is whole, so a half-copied file never prints in place of a logo.
        var staging = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(staging, bytes);
            File.Move(staging, target, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(staging)) File.Delete(staging); }
            catch (IOException) { /* A left-over temporary file costs nothing but disk. */ }
        }
    }

    /// <summary>Drops the stored logo of one slot so the asset shipped with the application prints again.</summary>
    public static void Reset(string slot)
    {
        var path = StoredPath(slot);
        if (File.Exists(path)) File.Delete(path);
        if (slot != MunicipalitySlot) return;
        // The caption icon is derived from the seal, so it goes back with the seal it was cut from.
        var caption = Path.Combine(DirectoryPath(), CaptionFileName);
        if (File.Exists(caption)) File.Delete(caption);
    }

    /// <summary>
    /// The seal as a caption icon: the chosen PNG wrapped in an icon container, which is the only thing a window
    /// title bar, the taskbar and an Alt+Tab card read. Null while this workstation prints the shipped seal, and for a
    /// seal saved as a JPEG, which no icon container holds. Nothing here may fail a window that is opening.
    /// </summary>
    public static string? CaptionIconPath()
    {
        var stored = StoredPath(MunicipalitySlot);
        try
        {
            if (!File.Exists(stored)) return null;
            var png = File.ReadAllBytes(stored);
            byte[] signature = [0x89, (byte)'P', (byte)'N', (byte)'G'];
            if (!png.StartsWith(signature)) return null;
            var target = Path.Combine(DirectoryPath(), CaptionFileName);
            var info = new FileInfo(stored);
            var caption = new FileInfo(target);
            if (!caption.Exists || caption.LastWriteTimeUtc < info.LastWriteTimeUtc) File.WriteAllBytes(target, WrapInIcon(png));
            return target;
        }
        catch (Exception) { return null; }
    }

    /// <summary>The PNG inside the container a caption reads: a header, one directory entry, then the image itself.</summary>
    private static byte[] WrapInIcon(byte[] png)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write((short)0);
        writer.Write((short)1);
        writer.Write((short)1);
        // Zero width and height stand for 256; Windows takes the true size from the PNG it reads after the entry.
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((short)1);
        writer.Write((short)32);
        writer.Write(png.Length);
        writer.Write(6 + 16);
        writer.Write(png);
        writer.Flush();
        return buffer.ToArray();
    }

    /// <summary>The reason the chosen file cannot print as a letterhead logo, or null when it can.</summary>
    public static string? ValidateSource(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "Choose a PNG or JPG logo image.";
        FileInfo info;
        try { info = new FileInfo(path); }
        catch (Exception) { return "The chosen logo image could not be read."; }
        if (!info.Exists) return "The chosen logo image could not be found.";
        if (!ImageExtensions.Contains(info.Extension.ToLowerInvariant())) return "Choose a PNG or JPG logo image.";
        if (info.Length == 0) return "The chosen logo image is empty.";
        if (info.Length > MaxImageBytes) return $"A logo image must be {MaxImageBytes / 1024} KB or smaller.";
        byte[] head = new byte[12];
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var read = stream.Read(head, 0, head.Length);
            if (LabSignatory.ImageType(read == head.Length ? head : head[..read]) is null)
                return "The chosen file is not a PNG or JPEG image.";
        }
        catch (Exception) { return "The chosen logo image could not be read."; }
        return null;
    }
}
