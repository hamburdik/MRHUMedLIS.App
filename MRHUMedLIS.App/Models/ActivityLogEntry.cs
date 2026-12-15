using System.Text.RegularExpressions;

namespace MRHUMedLIS.App.Models;

public sealed class ActivityLogEntry
{
    public long Id { get; set; }
    public string ActorUsername { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public int? TargetUserId { get; set; }
    public string? TargetUsername { get; set; }
    public int? EntryId { get; set; }
    public string Details { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }

    public string CreatedAtText => Services.TimestampFormat.Local(CreatedAt);

    public string DetailsText => Action == "Laboratory entry created" ? string.Empty : Details;

    public string ActionText
    {
        get
        {
            var label = Regex.Replace(Action, "([a-z0-9])([A-Z])", "$1 $2").Replace("Pdf", "PDF");
            var target = TargetUsername is { Length: > 0 } username ? username
                : TargetUserId is { } user ? $"USER #{user}" : null;
            var created = Action == "Laboratory entry created" && Details.Length > 0 ? Details : null;
            var entry = EntryId is { } id && created is null ? $"ENTRY #{id}" : null;
            return string.Join("  •  ", new[] { label, target, created, entry }.Where(part => !string.IsNullOrEmpty(part)));
        }
    }
}
