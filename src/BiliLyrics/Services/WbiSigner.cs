using System.Security.Cryptography;
using System.Text;

namespace BiliLyrics.Services;

public static class WbiSigner
{
    private static readonly int[] MixinKeyEncTab =
    {
        46, 47, 18, 2, 53, 8, 23, 32, 15, 50, 10, 31, 58, 3, 45, 35,
        27, 43, 5, 49, 33, 9, 42, 19, 29, 28, 14, 39, 12, 38, 41, 13,
        37, 48, 7, 16, 24, 55, 40, 61, 26, 17, 0, 1, 60, 51, 30, 4,
        22, 25, 54, 21, 56, 59, 6, 63, 57, 62, 11, 36, 20, 34, 44, 52,
    };

    public static string FileNameKey(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "";
        }

        var clean = url;
        var queryIndex = clean.IndexOf('?', StringComparison.Ordinal);
        if (queryIndex >= 0)
        {
            clean = clean[..queryIndex];
        }

        var slashIndex = clean.LastIndexOf('/');
        var name = slashIndex >= 0 ? clean[(slashIndex + 1)..] : clean;
        var dotIndex = name.LastIndexOf('.');
        return dotIndex > 0 ? name[..dotIndex] : name;
    }

    public static string Sign(IReadOnlyDictionary<string, string> parameters, string imgKey, string subKey)
    {
        var ordered = parameters
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => (pair.Key, Value: RemoveForbidden(pair.Value)));

        var query = string.Join(
            "&",
            ordered.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));

        return query + "&w_rid=" + Md5Hex(query + MixinKey(imgKey, subKey));
    }

    private static string MixinKey(string imgKey, string subKey)
    {
        var raw = imgKey + subKey;
        var builder = new StringBuilder(32);
        foreach (var index in MixinKeyEncTab)
        {
            if (index >= 0 && index < raw.Length)
            {
                builder.Append(raw[index]);
            }
        }

        return builder.ToString();
    }

    private static string RemoveForbidden(string value)
    {
        if (value.AsSpan().IndexOfAny("!'()*") < 0)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch is not ('!' or '\'' or '(' or ')' or '*'))
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    private static string Md5Hex(string value)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
