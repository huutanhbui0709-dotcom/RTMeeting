using System.Globalization;
using System.Text;

namespace RTMeeting.Core;

/// <summary>
/// Post-meeting acoustic + lexical echo deduplication for external speaker usage.
/// System loopback MUST lead the mic echo by a positive lag (0..300 ms) AND show
/// substantial token overlap so user interjections ("ừ, đúng rồi") are NOT erased.
/// </summary>
public static class EchoDeduplicator
{
    public static double ComputePositiveLagCorrelation(
        short[] systemPcm,
        short[] micPcm,
        int sampleRate,
        long startMs,
        long endMs,
        int maxLagMs = 300)
    {
        var frameMs = 20;
        var frameSamples = Math.Max(1, sampleRate * frameMs / 1000);
        var startIdx = (int)Math.Clamp(startMs * sampleRate / 1000, 0, Math.Min(systemPcm.Length, micPcm.Length));
        var endIdx = (int)Math.Clamp(endMs * sampleRate / 1000, startIdx, Math.Min(systemPcm.Length, micPcm.Length));
        var frames = (endIdx - startIdx) / frameSamples;
        if (frames < 5) return 0;

        var sysEnv = new double[frames];
        var micEnv = new double[frames];
        for (var f = 0; f < frames; f++)
        {
            var offset = startIdx + f * frameSamples;
            double ss = 0, mm = 0;
            for (var i = 0; i < frameSamples; i++)
            {
                var sv = systemPcm[offset + i] / 32768.0;
                var mv = micPcm[offset + i] / 32768.0;
                ss += sv * sv;
                mm += mv * mv;
            }
            sysEnv[f] = Math.Sqrt(ss / frameSamples);
            micEnv[f] = Math.Sqrt(mm / frameSamples);
        }

        var maxLagFrames = Math.Max(1, maxLagMs / frameMs);
        double bestCorr = 0;
        for (var lag = 0; lag <= maxLagFrames && lag < frames - 2; lag++)
        {
            var count = frames - lag;
            double meanS = 0, meanM = 0;
            for (var i = 0; i < count; i++)
            {
                meanS += sysEnv[i];
                meanM += micEnv[i + lag];
            }
            meanS /= count;
            meanM /= count;

            double num = 0, denS = 0, denM = 0;
            for (var i = 0; i < count; i++)
            {
                var ds = sysEnv[i] - meanS;
                var dm = micEnv[i + lag] - meanM;
                num += ds * dm;
                denS += ds * ds;
                denM += dm * dm;
            }
            if (denS < 1e-10 || denM < 1e-10) continue;
            var corr = num / Math.Sqrt(denS * denM);
            if (corr > bestCorr) bestCorr = corr;
        }
        return bestCorr;
    }

    public static double TokenOverlap(string micText, string systemText)
    {
        var a = TokenizeNormalized(micText);
        var b = TokenizeNormalized(systemText).ToHashSet();
        if (a.Count == 0 || b.Count == 0) return 0;
        var hits = a.Count(tok => b.Contains(tok));
        return (double)hits / a.Count;
    }

    public static List<TranscriptSegment> RemoveMicEchoSegments(
        IReadOnlyList<TranscriptSegment> allSegments,
        short[]? systemPcm,
        short[]? micPcm,
        int sampleRate,
        double overlapThreshold = 0.65,
        double correlationThreshold = 0.55)
    {
        var sysSegments = allSegments.Where(s => s.Channel == "system").ToList();
        var kept = new List<TranscriptSegment>(allSegments.Count);

        foreach (var seg in allSegments)
        {
            if (seg.Channel != "mic")
            {
                kept.Add(seg);
                continue;
            }

            // Collect system utterances overlapping +/- 400ms around mic segment
            var nearbySys = sysSegments
                .Where(s => s.EndMs >= seg.StartMs - 400 && s.StartMs <= seg.EndMs + 400)
                .ToList();

            if (nearbySys.Count == 0)
            {
                kept.Add(seg);
                continue;
            }

            var combinedSysText = string.Join(' ', nearbySys.Select(s => s.Text));
            var overlap = TokenOverlap(seg.Text, combinedSysText);
            if (overlap < overlapThreshold)
            {
                kept.Add(seg);
                continue;
            }

            // Require positive-lag acoustic correlation when both raw PCM tracks exist
            var isEcho = true;
            if (systemPcm is not null && micPcm is not null)
            {
                var corr = ComputePositiveLagCorrelation(
                    systemPcm, micPcm, sampleRate, seg.StartMs, seg.EndMs);
                isEcho = corr >= correlationThreshold;
            }

            if (!isEcho)
            {
                kept.Add(seg);
            }
        }

        return kept
            .OrderBy(s => s.StartMs)
            .Select((s, idx) => s with { Seq = idx + 1 })
            .ToList();
    }

    private static List<string> TokenizeNormalized(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text.ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.NonSpacingMark) continue;
            if (ch == 'đ') sb.Append('d');
            else if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            else sb.Append(' ');
        }
        return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
    }
}
