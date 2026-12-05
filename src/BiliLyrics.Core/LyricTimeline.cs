using System.Globalization;

namespace BiliLyrics.Core;

public sealed record TimedText(string Text, TimeSpan Start, TimeSpan End);

public sealed record SubtitleCue(
    string Text, TimeSpan Start, TimeSpan End, IReadOnlyList<TimedText>? OriginalTiming = null);

public sealed record LyricHighlight(string Text, double Progress);

public sealed record LyricFrame(
    string Current, string Next, IReadOnlyList<LyricHighlight> Highlights);

public sealed class LyricTimeline
{
    private readonly (SubtitleCue Cue, TimedText[] Timing)[] cues;

    public LyricTimeline(IEnumerable<SubtitleCue> subtitles)
    {
        cues = subtitles
            .Where(cue => cue.End > cue.Start && !string.IsNullOrWhiteSpace(cue.Text))
            .OrderBy(cue => cue.Start)
            .Select(cue => (cue, GetTiming(cue)))
            .ToArray();
    }

    public bool HasCues => cues.Length > 0;

    // Positive offsets advance the lyrics relative to playback.
    public LyricFrame At(TimeSpan position, TimeSpan offset)
    {
        var time = position + offset;
        int next = FirstCueAfter(time);
        for (int index = next - 1; index >= 0; index--)
        {
            var (cue, timing) = cues[index];
            if (time >= cue.End)
                continue;

            return new(cue.Text, TextAt(index + 1), timing.Select(segment =>
                new LyricHighlight(segment.Text, ProgressAt(segment, time))).ToArray());
        }

        return new("", TextAt(next), []);
    }

    private static double ProgressAt(TimedText segment, TimeSpan time)
    {
        if (time < segment.Start)
            return 0;
        if (time >= segment.End)
            return 1;

        return (time - segment.Start).Ticks / (double)(segment.End - segment.Start).Ticks;
    }

    private string TextAt(int index) => index < cues.Length ? cues[index].Cue.Text : "";

    private int FirstCueAfter(TimeSpan time)
    {
        int low = 0;
        int high = cues.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (cues[middle].Cue.Start <= time)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    private static TimedText[] GetTiming(SubtitleCue cue)
    {
        if (cue.OriginalTiming is { Count: > 0 } original)
            return original.ToArray();

        int[] boundaries = StringInfo.ParseCombiningCharacters(cue.Text);
        var timing = new TimedText[boundaries.Length];
        long duration = (cue.End - cue.Start).Ticks;
        for (int index = 0; index < boundaries.Length; index++)
        {
            int end = index + 1 < boundaries.Length ? boundaries[index + 1] : cue.Text.Length;
            timing[index] = new(
                cue.Text[boundaries[index]..end],
                cue.Start + TimeSpan.FromTicks((long)((decimal)duration * index / boundaries.Length)),
                cue.Start + TimeSpan.FromTicks((long)((decimal)duration * (index + 1) / boundaries.Length)));
        }
        return timing;
    }
}
