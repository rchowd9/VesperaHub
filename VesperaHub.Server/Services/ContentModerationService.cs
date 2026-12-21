using System.Globalization;
using System.Text;

namespace VesperaHub.Server.Services;

public static class ContentModerationService
{
    private static readonly string[] BlockedTerms =
    [
        "nigger", "nigga", "faggot", "fag",
        "bitch", "bastard", "slut", "whore",
        "fuck", "shit", "dick", "cock", "cunt",
        "piss", "porn", "porno", "hentai",
        "rape", "nazi", "asshole", "penis",
    ];

    private static readonly string[] ShortTerms = ["ass", "sex", "xxx"];

    public static bool IsInappropriate(string? text) =>
        TryGetBlockedTerm(text, out _);

    public static bool TryGetBlockedTerm(string? text, out string term)
    {
        term = "";
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string normalized = Normalize(text);
        if (normalized.Length == 0)
            return false;

        foreach (string blocked in BlockedTerms)
        {
            if (normalized.Contains(blocked, StringComparison.Ordinal))
            {
                term = blocked;
                return true;
            }
        }

        foreach (string shortTerm in ShortTerms)
        {
            if (normalized.Split(' ').Any(word =>
                    word == shortTerm ||
                    word.StartsWith(shortTerm + "-", StringComparison.Ordinal) ||
                    word.EndsWith("-" + shortTerm, StringComparison.Ordinal)))
            {
                term = shortTerm;
                return true;
            }

            int index = normalized.IndexOf(shortTerm, StringComparison.Ordinal);
            while (index >= 0)
            {
                bool beforeBoundary = index == 0 || !char.IsLetterOrDigit(normalized[index - 1]);
                int end = index + shortTerm.Length;
                bool afterBoundary = end == normalized.Length || !char.IsLetterOrDigit(normalized[end]);
                if (beforeBoundary && afterBoundary)
                {
                    term = shortTerm;
                    return true;
                }

                index = normalized.IndexOf(shortTerm, index + 1, StringComparison.Ordinal);
            }
        }

        return false;
    }

    private static string Normalize(string text)
    {
        string formD = text.Normalize(NormalizationForm.FormD);
        var result = new StringBuilder(formD.Length);

        foreach (char ch in formD)
        {
            UnicodeCategory category = char.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark)
                continue;

            char lower = char.ToLowerInvariant(ch);
            lower = lower switch
            {
                '0' => 'o',
                '1' => 'i',
                '3' => 'e',
                '4' => 'a',
                '5' => 's',
                '7' => 't',
                '@' => 'a',
                '$' => 's',
                _ => lower,
            };

            if (char.IsLetterOrDigit(lower))
                result.Append(lower);
            else
                result.Append(' ');
        }

        return string.Join(' ', result.ToString()
            .Split([' '], StringSplitOptions.RemoveEmptyEntries));
    }
}
