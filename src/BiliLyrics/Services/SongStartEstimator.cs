namespace BiliLyrics.Services;

public sealed record SongStartEstimate(double Shift, string Source, string Confidence);

// 无字幕视频的片头偏移只有两类证据：音轨比官方曲长多出的时长（物理量），
// 以及音轨第一个持续有声点。所有歌曲共用这套裁决规则，并给出置信度。
public static class SongStartEstimator
{
    private const double MinShift = 0.15;
    private const double OnsetMaxShift = 12;
    private const double DurationMaxShift = 60;
    private const double DurationMaxRatio = 0.25;
    private const double AgreementTolerance = 1;
    private const double DurationNegativeTolerance = 0.5;
    private const double SilentLeadPeak = 0.001;

    public static SongStartEstimate Estimate(
        double audioDuration,
        double officialDuration,
        double onset,
        double leadPeak = double.NaN)
    {
        var onsetValid = IsFinite(onset) && onset >= MinShift && onset <= OnsetMaxShift;
        var leadSilent = IsFinite(leadPeak) && leadPeak <= SilentLeadPeak;

        if (officialDuration > 0 && IsFinite(audioDuration))
        {
            var delta = audioDuration - officialDuration;
            var limit = Math.Min(DurationMaxShift, officialDuration * DurationMaxRatio);
            if (delta >= -DurationNegativeTolerance && delta <= limit)
            {
                // 曲长差会被片尾淡出和取整误差污染，并不保证全在片头。
                // 片头是数字静音、首次出声是硬边界，且有声点明显晚于曲长差
                // 时，以有声点为准，否则歌词会整体偏快。
                if (leadSilent
                    && onsetValid
                    && delta >= MinShift
                    && onset - delta > AgreementTolerance)
                {
                    return new SongStartEstimate(onset, "onset", "medium");
                }

                // 差值在取整误差内为负时按“音轨不比官方曲长更长”处理，视为无片头。
                var shift = delta >= MinShift ? delta : 0;
                string confidence;
                if (!onsetValid)
                {
                    confidence = "medium";
                }
                else if (Math.Abs(delta - onset) <= AgreementTolerance)
                {
                    confidence = "high";
                }
                else if (delta < onset)
                {
                    // 起点晚于曲长差：渐入前奏把固定阈值推后了，曲长差仍然可信。
                    confidence = "medium";
                }
                else
                {
                    // 曲长差明显大于首个有声点：可能片尾多出内容或并非同一版本。
                    confidence = "low";
                }

                return new SongStartEstimate(shift, "duration", confidence);
            }
        }

        if (onsetValid)
        {
            return new SongStartEstimate(onset, "onset", "low");
        }

        return new SongStartEstimate(0, "none", "none");
    }

    private static bool IsFinite(double value)
    {
        return !double.IsNaN(value) && !double.IsInfinity(value);
    }
}
