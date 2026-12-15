using System.Text;

namespace MRHUMedLIS.App.Models;

/// <summary>The one Proper Case rule shared by Patient Information entry, saving and retrieval.</summary>
public static class PatientTextField
{
    public static string ProperCase(string? value, bool isSuffix = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        if (isSuffix && value.Trim().Equals("III", StringComparison.OrdinalIgnoreCase)) return "III";

        var collapsed = new StringBuilder(value.Length);
        var pendingSpace = false;
        var started = false;
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character))
            {
                // A run of whitespace is one separator, and a comma never needs one before it.
                if (started) pendingSpace = true;
                continue;
            }
            if (pendingSpace && character != ',') collapsed.Append(' ');
            pendingSpace = false;
            collapsed.Append(character);
            started = true;
        }

        var formatted = new StringBuilder(collapsed.Length);
        var startsWord = true;
        for (var index = 0; index < collapsed.Length; index++)
        {
            var character = collapsed[index];
            if (char.IsLetter(character))
            {
                formatted.Append(startsWord ? char.ToUpperInvariant(character) : char.ToLowerInvariant(character));
                startsWord = false;
            }
            else
            {
                formatted.Append(character);
                startsWord = !char.IsDigit(character);
            }
        }
        return formatted.ToString();
    }

    // Removing the space just typed would join the next word to the previous one, so entry keeps it until focus leaves the field.
    public static string ProperCaseForTyping(string? value, bool isSuffix = false)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var words = value.Length;
        while (words > 0 && char.IsWhiteSpace(value[words - 1])) words--;
        return ProperCase(value[..words], isSuffix) + value[words..];
    }

    public static string ComposeName(string firstName, string middleName, string lastName, string suffix) =>
        string.Join(" ", new[] { firstName, middleName, lastName, suffix }
            .Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part.Trim()));
}
