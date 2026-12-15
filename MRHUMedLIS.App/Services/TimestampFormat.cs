using System.Globalization;

namespace MRHUMedLIS.App.Services;

internal static class TimestampFormat
{
    private const string Pattern = "yyyy-MM-dd HH:mm";

    // Audit and recovery rows are stored as UTC; laboratory request stamps are local wall-clock.
    public static string Local(DateTime? value)
    {
        if (value is not { } timestamp) return string.Empty;
        var local = timestamp.Kind == DateTimeKind.Utc ? timestamp.ToLocalTime() : timestamp;
        return local.ToString(Pattern, CultureInfo.InvariantCulture);
    }
}
