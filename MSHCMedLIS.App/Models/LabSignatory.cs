namespace MSHCMedLIS.App.Models;

public sealed class LabSignatory
{
    public const string Pathologist = "Pathologist";
    public const string Examiner = "Examiner";
    public const string Verifier = "Verifier";
    public const string PathologistName = "Edwin C. Alconcel, MD, FPSP";
    public const int MaxNameLength = 150;
    // Signatures are embedded in the report data URI, which WebView2 caps at about 2 MB.
    public const int MaxSignatureBytes = 200 * 1024;

    public static IReadOnlyList<string> Roles { get; } = Array.AsReadOnly(new[] { Pathologist, Examiner, Verifier });

    public string Role { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public byte[]? Signature { get; set; }
    public int? UserId { get; set; }
    public string PrcLicenseNumber { get; set; } = string.Empty;
    public string UserRoleName { get; set; } = string.Empty;
    public bool IsUserDeleted { get; set; }

    // Keep the persisted role and automation identifiers stable; only its display label changes.
    public static string DisplayRoleName(string role) => role == Verifier ? "Validator" : role;

    public static string? ImageType(byte[]? bytes) => bytes switch
    {
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..] => "image/png",
        [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
        _ => null
    };

    public string? Validate()
    {
        if (!Roles.Contains(Role)) return "Unsupported signatory role.";
        if (string.IsNullOrWhiteSpace(Name)) return $"Enter the {DisplayRoleName(Role).ToLowerInvariant()} name.";
        if (Name.Trim().Length > MaxNameLength) return $"The {DisplayRoleName(Role).ToLowerInvariant()} name may contain up to {MaxNameLength} characters.";
        if (Signature is null) return null;
        if (Signature.Length > MaxSignatureBytes) return $"The {DisplayRoleName(Role).ToLowerInvariant()} signature image must be {MaxSignatureBytes / 1024} KB or smaller.";
        return ImageType(Signature) is null ? $"The {DisplayRoleName(Role).ToLowerInvariant()} signature must be a PNG or JPEG image." : null;
    }
}

public sealed record LabSignatoryUser(int Id, string Name, string PrcLicenseNumber)
{
    public string UserRoleName { get; init; } = string.Empty;
}
