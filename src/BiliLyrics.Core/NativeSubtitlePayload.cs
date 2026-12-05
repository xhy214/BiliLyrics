using System.Text.Json;

namespace BiliLyrics.Core;

public static class NativeSubtitlePayload
{
    public static LyricTimeline Parse(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("body", out var body) ||
            body.ValueKind != JsonValueKind.Array)
            return new([]);

        return new(ReadCues(body));
    }

    private static IEnumerable<SubtitleCue> ReadCues(JsonElement body)
    {
        foreach (var line in body.EnumerateArray())
        {
            if (line.ValueKind != JsonValueKind.Object ||
                !TryReadTime(line, "from", out var start) ||
                !TryReadTime(line, "to", out var end) ||
                end <= start ||
                !line.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.String)
                continue;

            var text = content.GetString();
            if (!string.IsNullOrWhiteSpace(text))
                yield return new(text, start, end);
        }
    }

    private static bool TryReadTime(JsonElement line, string property, out TimeSpan time)
    {
        time = TimeSpan.Zero;
        if (!line.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetDouble(out double seconds) ||
            !double.IsFinite(seconds) ||
            seconds < 0 || seconds >= TimeSpan.MaxValue.TotalSeconds)
            return false;

        time = TimeSpan.FromSeconds(seconds);
        return true;
    }
}
