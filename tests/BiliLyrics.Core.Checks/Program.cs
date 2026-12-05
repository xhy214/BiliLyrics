using BiliLyrics.Core;

static TimeSpan Ms(int value) => TimeSpan.FromMilliseconds(value);

static void Expect(bool result, string description)
{
    if (!result)
        throw new InvalidOperationException(description);
    Console.WriteLine($"PASS {description}");
}

var timeline = new LyricTimeline([
    new("下一句", Ms(3000), Ms(4000), [new("下一句", Ms(3500), Ms(3700))]),
    new("你👩‍🎤好", Ms(1000), Ms(2500)),
    new("无时间轴", Ms(0), Ms(0))
]);

var frame = timeline.At(Ms(1250), TimeSpan.Zero);
Expect(frame.Current == "你👩‍🎤好" && frame.Next == "下一句", "Current and next subtitle");
Expect(frame.Highlights.Count == 3 && frame.Highlights[0].Progress == 0.5 &&
    frame.Highlights[1] == new LyricHighlight("👩‍🎤", 0), "Estimated timing preserves graphemes");
Expect(timeline.At(Ms(3500), Ms(100)).Highlights.Single().Progress == 0.5, "Original timing and positive offset");
Expect(timeline.At(Ms(3100), Ms(-200)).Current == "", "Negative offset can return playback to a gap");
Expect(timeline.At(Ms(2500), TimeSpan.Zero).Current == "", "End timestamp clears the cue");
Expect(!new LyricTimeline([new("无时间轴", Ms(0), Ms(0))]).HasCues, "Untimed text does not display");

var overlay = new OverlayPlayback();
var snapshot = new PlaybackSnapshot(false, PlaybackStatus.Playing, Ms(1250), "video-1", "track-1", timeline);
Expect(overlay.Update(snapshot, false, TimeSpan.Zero)?.Current == "你👩‍🎤好", "Detect playback already in progress");
Expect(overlay.Update(snapshot with { Position = Ms(3600) }, false, TimeSpan.Zero)?.Current == "下一句", "Seek forward");
Expect(overlay.Update(snapshot, false, TimeSpan.Zero)?.Current == "你👩‍🎤好", "Seek backward");
Expect(overlay.Update(snapshot with { Status = PlaybackStatus.Buffering }, false, TimeSpan.Zero)?.Current == "你👩‍🎤好",
    "Same-source buffering retains the lyric");
Expect(overlay.Update(snapshot with { Status = PlaybackStatus.Buffering, SubtitleTrackId = "track-2" }, false, TimeSpan.Zero) is null,
    "Track change clears the buffered lyric");
overlay.Update(snapshot, false, TimeSpan.Zero);
Expect(overlay.Update(snapshot with { Status = PlaybackStatus.Buffering, VideoId = "video-2" }, false, TimeSpan.Zero) is null,
    "Video change clears the buffered lyric");
Expect(overlay.Update(snapshot with { Status = PlaybackStatus.Paused }, false, TimeSpan.Zero) is null, "Pause hides the overlay");
Expect(overlay.Update(snapshot with { ClientInForeground = true }, false, TimeSpan.Zero) is null, "Foreground hides the overlay");
Expect(overlay.Update(snapshot with { Timeline = null }, false, TimeSpan.Zero) is null, "Unavailable subtitles hide the overlay");
Expect(overlay.Update(snapshot, true, TimeSpan.Zero) is null, "Open control window hides the overlay");
Expect(overlay.Update(snapshot, false, TimeSpan.Zero) is not null, "Closing the control window rechecks playback");
Expect(overlay.Update(null, false, TimeSpan.Zero) is null, "Client exit hides the overlay");
