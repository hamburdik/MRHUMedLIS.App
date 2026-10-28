namespace MSHCMedLIS.App.Services;

public static class CaptchaService
{
    // Ambiguous characters (0/O, 1/I/L) excluded so the code stays readable.
    private const string Chars = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    public static string GenerateCode(int length = 5)
    {
        return string.Create(length, Random.Shared, static (span, rng) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = Chars[rng.Next(Chars.Length)];
            }
        });
    }
}
