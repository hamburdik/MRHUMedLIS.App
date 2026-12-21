using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MRHUMedLIS.App.Services;

/// <summary>
/// Builds the operator-facing Patient ID from a laboratory code and the stored numeric serial. The serial is
/// written in Base36 after a keyed Feistel permutation that is bound to the laboratory form, so consecutive
/// requests on one form look unrelated instead of revealing how many requests the laboratory has issued, and two
/// forms that happen to be on the same serial do not print the same trailing segment. The permutation stays
/// one-to-one inside a form, so a serial can never produce an identifier that was already handed out. The
/// permutation key is derived from the encrypted database key, so one database always reads the same identifier
/// for a serial and an identifier copied from a printed report can only be traced back to its serial with that
/// database. Identifiers issued earlier keep their stored value: the legacy form carries one extra
/// dash-separated segment and the sequential Base32 form differs from a scrambled segment, so neither can
/// collide with these.
/// </summary>
public static class PatientIdentifier
{
    public const string OrganizationPrefix = "MRHU";

    private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const int Radix = 36;
    private const int MinimumWidth = 6;
    private const int MaximumWidth = 12;
    private const int Rounds = 6;
    private const int MinimumKeyLength = 16;
    private static readonly byte[] KeyInfo = "MRHUMedLIS Patient ID permutation v1"u8.ToArray();

    /// <summary>Expands the database encryption key into the permutation key so the two never share a usable value.</summary>
    public static byte[] DeriveKey(byte[] databaseKey) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, databaseKey, 32, KeyInfo);

    public static string Format(string laboratoryCode, long serial, byte[] key) =>
        $"{OrganizationPrefix}-{laboratoryCode}-{Scramble(laboratoryCode, serial, key)}";

    /// <summary>Writes a counter as a form-bound scrambled Base36 segment of at least six characters.</summary>
    public static string Scramble(string laboratoryCode, long serial, byte[] key)
    {
        var formKey = FormKey(laboratoryCode, RequireKey(key));
        if (serial <= 0) throw new ArgumentOutOfRangeException(nameof(serial), "A patient identifier serial must be positive.");
        var width = WidthFor(serial);
        var (leftModulus, rightModulus) = Moduli(width);
        var left = (serial - 1) / rightModulus;
        var right = (serial - 1) % rightModulus;
        for (var round = 0; round < Rounds; round++)
        {
            if ((round & 1) == 0) right = (right + RoundValue(formKey, round, left, rightModulus)) % rightModulus;
            else left = (left + RoundValue(formKey, round, right, leftModulus)) % leftModulus;
        }
        return ToBase36(left * rightModulus + right, width);
    }

    /// <summary>Recovers the serial behind a scrambled segment. Only segments produced by <see cref="Scramble"/> decode meaningfully.</summary>
    public static long Unscramble(string laboratoryCode, string segment, byte[] key)
    {
        ArgumentException.ThrowIfNullOrEmpty(segment);
        var formKey = FormKey(laboratoryCode, RequireKey(key));
        var width = segment.Length;
        if (width < MinimumWidth || width > MaximumWidth)
            throw new FormatException($"A scrambled patient identifier segment is between {MinimumWidth} and {MaximumWidth} characters.");
        var value = FromBase36(segment);
        var (leftModulus, rightModulus) = Moduli(width);
        var left = value / rightModulus;
        var right = value % rightModulus;
        for (var round = Rounds - 1; round >= 0; round--)
        {
            if ((round & 1) == 0) right = (right - RoundValue(formKey, round, left, rightModulus) + rightModulus) % rightModulus;
            else left = (left - RoundValue(formKey, round, right, leftModulus) + leftModulus) % leftModulus;
        }
        return left * rightModulus + right + 1;
    }

    private static byte[] RequireKey(byte[]? key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length < MinimumKeyLength)
            throw new ArgumentException($"A patient identifier key of at least {MinimumKeyLength} bytes is required.", nameof(key));
        return key;
    }

    // Each laboratory form gets its own permutation, so the same serial on two forms cannot share a segment.
    private static byte[] FormKey(string laboratoryCode, byte[] key)
    {
        ArgumentException.ThrowIfNullOrEmpty(laboratoryCode);
        return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(laboratoryCode));
    }

    private static int WidthFor(long serial)
    {
        var width = MinimumWidth;
        var capacity = Capacity(MinimumWidth);
        while (capacity < serial)
        {
            if (width == MaximumWidth)
                throw new ArgumentOutOfRangeException(nameof(serial), serial, "The patient identifier serial exceeds the widest supported segment.");
            width++;
            capacity = checked(capacity * Radix);
        }
        return width;
    }

    // The halves are unequal for odd widths, so each round updates one half with a value reduced into that half's own range.
    private static (long Left, long Right) Moduli(int width) => (Capacity(width / 2), Capacity(width - width / 2));

    private static long Capacity(int digits)
    {
        var capacity = 1L;
        for (var digit = 0; digit < digits; digit++) capacity *= Radix;
        return capacity;
    }

    private static long RoundValue(byte[] key, int round, long input, long modulus)
    {
        Span<byte> buffer = stackalloc byte[9];
        buffer[0] = (byte)round;
        BinaryPrimitives.WriteInt64BigEndian(buffer.Slice(1), input);
        var digest = HMACSHA256.HashData(key, buffer);
        return (long)(BinaryPrimitives.ReadUInt64BigEndian(digest.AsSpan(0, 8)) % (ulong)modulus);
    }

    private static string ToBase36(long value, int width)
    {
        var digits = new char[width];
        for (var position = width - 1; position >= 0; position--)
        {
            digits[position] = Alphabet[(int)(value % Radix)];
            value /= Radix;
        }
        if (value != 0) throw new OverflowException("The scrambled value does not fit its segment width.");
        return new string(digits);
    }

    private static long FromBase36(string segment)
    {
        var value = 0L;
        foreach (var character in segment.ToUpperInvariant())
        {
            var digit = Alphabet.IndexOf(character);
            if (digit < 0) throw new FormatException($"'{character}' is not a Base36 digit.");
            value = checked(value * Radix + digit);
        }
        return value;
    }
}
