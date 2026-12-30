namespace RTMeeting.Core;

/// <summary>
/// Compresses silence out of 16 kHz mono int16 PCM while preserving an exact mapping
/// back to original wall-clock timestamps so cloud STT timestamps stay synced with R2 audio.
/// </summary>
public static class VadTimeMap
{
    public static List<TimeSpanMs> BuildSpansFromEnergy(
        short[] samples,
        int sampleRate,
        double rmsThreshold = 0.012,
        int padMs = 400,
        int mergeGapMs = 800,
        int minSpeechMs = 200)
    {
        var durationMs = (long)samples.Length * 1000 / sampleRate;
        var frameSamples = Math.Max(1, sampleRate * 20 / 1000); // 20ms frame
        var raw = new List<TimeSpanMs>();
        long? activeStart = null;

        for (var i = 0; i < samples.Length; i += frameSamples)
        {
            var count = Math.Min(frameSamples, samples.Length - i);
            double sumSq = 0;
            for (var j = 0; j < count; j++)
            {
                var v = samples[i + j] / 32768.0;
                sumSq += v * v;
            }
            var rms = Math.Sqrt(sumSq / count);
            var tMs = (long)i * 1000 / sampleRate;

            if (rms >= rmsThreshold)
            {
                activeStart ??= tMs;
            }
            else if (activeStart.HasValue)
            {
                raw.Add(new TimeSpanMs(activeStart.Value, tMs + 20));
                activeStart = null;
            }
        }

        if (activeStart.HasValue)
        {
            raw.Add(new TimeSpanMs(activeStart.Value, durationMs));
        }

        return PadAndMerge(raw, durationMs, padMs, mergeGapMs, minSpeechMs);
    }

    public static List<TimeSpanMs> PadAndMerge(
        IReadOnlyList<TimeSpanMs> raw,
        long durationMs,
        int padMs = 400,
        int mergeGapMs = 800,
        int minSpeechMs = 200)
    {
        var filtered = raw
            .Where(s => s.EndMs - s.StartMs >= minSpeechMs)
            .OrderBy(s => s.StartMs)
            .Select(s => new TimeSpanMs(
                Math.Max(0, s.StartMs - padMs),
                Math.Min(durationMs, s.EndMs + padMs)))
            .ToList();

        if (filtered.Count == 0) return [];

        var merged = new List<TimeSpanMs> { filtered[0] };
        for (var i = 1; i < filtered.Count; i++)
        {
            var last = merged[^1];
            var cur = filtered[i];
            if (cur.StartMs - last.EndMs <= mergeGapMs)
            {
                merged[^1] = new TimeSpanMs(last.StartMs, Math.Max(last.EndMs, cur.EndMs));
            }
            else
            {
                merged.Add(cur);
            }
        }
        return merged;
    }

    public static (short[] CompressedPcm, List<VadMapEntry> TimeMap) Compress(
        short[] samples,
        int sampleRate,
        IReadOnlyList<TimeSpanMs> speechSpans)
    {
        var map = new List<VadMapEntry>(speechSpans.Count);
        var totalSamples = 0;
        foreach (var s in speechSpans)
        {
            var startIdx = (int)Math.Clamp(s.StartMs * sampleRate / 1000, 0, samples.Length);
            var endIdx = (int)Math.Clamp(s.EndMs * sampleRate / 1000, startIdx, samples.Length);
            totalSamples += endIdx - startIdx;
        }

        var output = new short[totalSamples];
        var writeOffset = 0;
        foreach (var s in speechSpans)
        {
            var startIdx = (int)Math.Clamp(s.StartMs * sampleRate / 1000, 0, samples.Length);
            var endIdx = (int)Math.Clamp(s.EndMs * sampleRate / 1000, startIdx, samples.Length);
            var len = endIdx - startIdx;
            if (len <= 0) continue;

            Array.Copy(samples, startIdx, output, writeOffset, len);
            var compStartMs = (long)writeOffset * 1000 / sampleRate;
            writeOffset += len;
            var compEndMs = (long)writeOffset * 1000 / sampleRate;
            map.Add(new VadMapEntry(s.StartMs, s.EndMs, compStartMs, compEndMs));
        }

        return (output, map);
    }

    public static long MapToOriginalMs(long compressedMs, IReadOnlyList<VadMapEntry> map)
    {
        if (map.Count == 0) return compressedMs;
        foreach (var e in map)
        {
            if (compressedMs >= e.CompStartMs && compressedMs <= e.CompEndMs)
            {
                return e.OrigStartMs + (compressedMs - e.CompStartMs);
            }
        }
        // Clamp to nearest entry boundary
        if (compressedMs < map[0].CompStartMs) return map[0].OrigStartMs;
        var last = map[^1];
        return last.OrigEndMs + (compressedMs - last.CompEndMs);
    }

    /// <summary>
    /// Groups VAD entries into chunks around targetChunkMs (e.g. 240_000 ms = 4 min)
    /// so cloud engines with per-request minimum billing (Groq 10s) and file caps (25 MB) stay optimal.
    /// </summary>
    public static List<List<VadMapEntry>> GroupIntoChunks(
        IReadOnlyList<VadMapEntry> entries,
        long targetChunkMs = 240_000)
    {
        var groups = new List<List<VadMapEntry>>();
        var current = new List<VadMapEntry>();
        long accMs = 0;

        foreach (var e in entries)
        {
            var dur = e.CompEndMs - e.CompStartMs;
            if (current.Count > 0 && accMs + dur > targetChunkMs)
            {
                groups.Add(current);
                current = [];
                accMs = 0;
            }
            current.Add(e);
            accMs += dur;
        }
        if (current.Count > 0) groups.Add(current);
        return groups;
    }
}
