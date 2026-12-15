using System.Globalization;

namespace MRHUMedLIS.App.Services;

/// <summary>
/// Time-limited demonstration licence for this build, checked on the login page for every role.
/// The clock is fixed to the release date, so reinstalling the program does not restart it.
/// </summary>
public static class DemoLicense
{
    public const string ContactEmail = "business.michaelehidio@gmail.com";

    private static readonly DateTime IssueDate = new(2026, 12, 11);
    private const int TermDays = 365;
    private const int NoticeDays = 30;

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
}
