namespace MRHUMedLIS.App.Models;

public sealed class PasswordResetRequest
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string RoleName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTime RequestedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }

    public string RequestedText => Services.TimestampFormat.Local(RequestedAt);
    public string ExpiresText => Services.TimestampFormat.Local(ExpiresAt);
}
