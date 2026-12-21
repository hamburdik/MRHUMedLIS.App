using System.Globalization;

namespace MRHUMedLIS.App.Services;

/// <summary>
/// Time-limited demonstration licence: seven months counted from the first launch recorded on this workstation,
/// checked on the login page for every role. The anchor is a marker file beside the database, so reinstalling
/// the program does not restart the count, and a directory that cannot be written falls back to the release
/// date — which can only shorten the trial, never extend it. An activated workstation keeps its own, longer
/// term in <see cref="LicenseService.LicenseTermDays"/>.
/// </summary>
public static class DemoLicense
{
    public const string ContactEmail = "business.michaelehidio@gmail.com";

    public const int TermDays = 213;
    private const int NoticeDays = 30;

    private const string MarkerFile = "license-trial.txt";
    private static readonly DateTime ReleaseDate = new(2026, 12, 21);

    /// <summary>The day this workstation first ran the program, which starts the seven-month demonstration clock.</summary>
    public static DateTime IssueDate { get; } = ReadOrStampFirstRun();

    public static DateTime ExpiryDate => IssueDate.Date.AddDays(TermDays);

    public static int DaysRemaining(DateTime? now = null) =>
        Math.Max(0, (ExpiryDate.Date - (now ?? DateTime.Now).Date).Days);

    public static bool IsExpired(DateTime? now = null) => DaysRemaining(now) <= 0;

    public static bool IsExpiringSoon(DateTime? now = null) => DaysRemaining(now) <= NoticeDays;

    public static string ExpiringMessage
    {
        get
        {
            var days = DaysRemaining();
            return $"Demo license is about to expire in {days} {(days == 1 ? "day" : "days")}.\n\n"
                 + $"Sign-in will be disabled on {ExpiryDate.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture)}. "
                 + $"To continue using Malungon RHU Clinical Laboratory, contact {ContactEmail}.";
        }
    }

    public static string ExpiredMessage =>
        $"The demo license for this program expired on "
      + $"{ExpiryDate.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture)}, so signing in is no longer available.\n\n"
      + $"To continue using Malungon RHU Clinical Laboratory, contact {ContactEmail}.";

    private static DateTime ReadOrStampFirstRun()
    {
        // A clock set behind the release date would otherwise buy more trial days than the build offers.
        var today = DateTime.Today < ReleaseDate ? ReleaseDate : DateTime.Today;
        var path = Path.Combine(AppConfig.DataDirectory, MarkerFile);
        try
        {
            if (DateTime.TryParseExact(File.ReadAllText(path), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var stamped) && stamped >= ReleaseDate && stamped <= today) return stamped;
        }
        // An absent, unreadable or future-dated marker starts the clock below; only the write may fall back.
        catch (Exception) { }
        try
        {
            Directory.CreateDirectory(AppConfig.DataDirectory);
            File.WriteAllText(path, today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            return today;
        }
        catch (Exception) { return ReleaseDate; }
    }
}
