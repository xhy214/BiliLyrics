using System.Globalization;
using System.Text;

namespace BiliLyrics.Services;

internal static class LyricsText
{
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        string source;
        try
        {
            source = text.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            source = text;
        }

        var builder = new StringBuilder(source.Length);
        foreach (var ch in source)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                continue;
            }

            switch (CharUnicodeInfo.GetUnicodeCategory(ch))
            {
                case UnicodeCategory.ConnectorPunctuation:
                case UnicodeCategory.DashPunctuation:
                case UnicodeCategory.OpenPunctuation:
                case UnicodeCategory.ClosePunctuation:
                case UnicodeCategory.InitialQuotePunctuation:
                case UnicodeCategory.FinalQuotePunctuation:
                case UnicodeCategory.OtherPunctuation:
                case UnicodeCategory.MathSymbol:
                case UnicodeCategory.CurrencySymbol:
                case UnicodeCategory.ModifierSymbol:
                case UnicodeCategory.OtherSymbol:
                case UnicodeCategory.Format:
                case UnicodeCategory.PrivateUse:
                case UnicodeCategory.Surrogate:
                    continue;
                default:
                    builder.Append(char.ToLowerInvariant(ch));
                    break;
            }
        }

        return builder.ToString();
    }

    public static int Distance(string a, string b)
    {
        if (a.Length == 0)
        {
            return b.Length;
        }

        if (b.Length == 0)
        {
            return a.Length;
        }

        if (a.Length > b.Length)
        {
            (a, b) = (b, a);
        }

        var previous = new int[a.Length + 1];
        var current = new int[a.Length + 1];
        for (var i = 0; i <= a.Length; i++)
        {
            previous[i] = i;
        }

        for (var j = 1; j <= b.Length; j++)
        {
            current[0] = j;
            var right = b[j - 1];
            for (var i = 1; i <= a.Length; i++)
            {
                var substitution = previous[i - 1] + (a[i - 1] == right ? 0 : 1);
                var deletion = previous[i] + 1;
                var insertion = current[i - 1] + 1;
                var min = deletion < insertion ? deletion : insertion;
                if (substitution < min)
                {
                    min = substitution;
                }

                current[i] = min;
            }

            (previous, current) = (current, previous);
        }

        return previous[a.Length];
    }

    public static double Similarity(string a, string b)
    {
        if (a.Length == 0 && b.Length == 0)
        {
            return 1;
        }

        if (a.Length == 0 || b.Length == 0)
        {
            return 0;
        }

        var max = Math.Max(a.Length, b.Length);
        return Math.Max(0, 1.0 - (double)Distance(a, b) / max);
    }
}
