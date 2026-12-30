using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RTMeeting.Core;

public sealed record DiffWindow(
    int Index,
    long StartMs,
    long EndMs,
    string LeftContext,
    string RightContext,
    List<string> Candidates
);

public static partial class TranscriptAligner
{
    private static readonly string[] HallucinationPhrases =
    [
        "hay subscribe cho kenh",
        "hay dang ky kenh",
        "cam on cac ban da theo doi",
        "cam on cac ban da xem",
        "thank you for watching",
        "thanks for watching",
        "please subscribe",
        "like and subscribe",
        "phu de boi",
        "subtitles by"
    ];

    public static string NormalizeForCompare(string text)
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
        return MultiSpaceRegex().Replace(sb.ToString(), " ").Trim();
    }

    public static bool IsHallucinationCandidate(string text, int agreeingEngineCount, bool isSilentRegion)
    {
        var norm = NormalizeForCompare(text);
        if (string.IsNullOrEmpty(norm)) return true;

        var matchesBoilerplate = HallucinationPhrases.Any(norm.Contains);
        if (matchesBoilerplate && (agreeingEngineCount <= 1 || isSilentRegion))
        {
            return true;
        }
        if (isSilentRegion && agreeingEngineCount <= 1 && norm.Split(' ').Length <= 6)
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// Validates that an LLM arbiter choice strictly comes from the provided candidates
    /// (prevents LLM from inventing words not heard by any ASR engine).
    /// </summary>
    public static (string Chosen, bool IsUncertain) ValidateArbiterChoice(
        string? llmChoice,
        IReadOnlyList<string> candidates)
    {
        if (candidates.Count == 0) return ("", true);
        if (string.IsNullOrWhiteSpace(llmChoice)) return (candidates[0], true);

        var normChoice = NormalizeForCompare(llmChoice);
        var exact = candidates.FirstOrDefault(c => NormalizeForCompare(c) == normChoice);
        if (exact is not null)
        {
            return (exact, false);
        }
        // Reject hallucinated text outside candidate set and flag for user review
        return (candidates[0], true);
    }

    /// <summary>
    /// Scores display readability so clean mixed-case punctuated output (Gemini / Whisper)
    /// is never silently overridden by ALL-CAPS unpunctuated output (Gipformer).
    /// </summary>
    public static int ReadabilityScore(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var hasLower = text.Any(char.IsLower);
        var hasUpper = text.Any(char.IsUpper);
        var hasPunct = text.IndexOfAny(['.', ',', '?', '!', ':', ';']) >= 0;
        return (hasLower ? 2 : 0) + (hasLower && hasUpper ? 1 : 0) + (hasPunct ? 1 : 0);
    }

    /// <summary>
    /// Segment-level alignment fallback (works even when an engine like Workers AI Whisper Turbo
    /// returns only segment timestamps and no word-level timestamps).
    /// </summary>
    public static (List<TranscriptSegment> Aligned, List<DiffWindow> DiffWindows) AlignBySegments(
        IReadOnlyList<SttEngineResult> engineResults,
        string channel,
        IReadOnlyList<TimeSpanMs>? speechSpans = null)
    {
        if (engineResults.Count == 0) return ([], []);

        // Primary reference timeline = prefer multi-segment timed output + clean mixed-case engines
        var primary = engineResults
            .OrderByDescending(e => e.Segments.Count > 1 ? 1 : 0)
            .ThenByDescending(e => e.EngineId == "gemini_transcribe" ? 2 : e.EngineId == "groq_whisper_v3" ? 1 : 0)
            .ThenByDescending(e => e.HasWordTimestamps ? 1 : 0)
            .ThenByDescending(e => e.Segments.Count)
            .First();

        var aligned = new List<TranscriptSegment>();
        var diffs = new List<DiffWindow>();

        for (var i = 0; i < primary.Segments.Count; i++)
        {
            var baseSeg = primary.Segments[i];
            var baseRaw = baseSeg.Text.Trim();
            var candidates = new List<string> { baseRaw };
            var normCounts = new Dictionary<string, (string Raw, int Count)>
            {
                [NormalizeForCompare(baseRaw)] = (baseRaw, 1)
            };

            foreach (var other in engineResults)
            {
                if (ReferenceEquals(other, primary)) continue;
                var overlapping = other.Segments
                    .Where(s => s.EndMs >= baseSeg.StartMs - 300 && s.StartMs <= baseSeg.EndMs + 300)
                    .OrderBy(s => s.StartMs)
                    .ToList();
                if (overlapping.Count == 0) continue;

                var mergedText = string.Join(' ', overlapping.Select(s => s.Text.Trim())).Trim();
                if (string.IsNullOrEmpty(mergedText)) continue;
                var norm = NormalizeForCompare(mergedText);
                if (normCounts.TryGetValue(norm, out var existing))
                {
                    // Prefer better casing/punctuation when two engines agree on the exact normalized words
                    var bestRaw = ReadabilityScore(mergedText) > ReadabilityScore(existing.Raw) ? mergedText : existing.Raw;
                    normCounts[norm] = (bestRaw, existing.Count + 1);
                }
                else
                {
                    normCounts[norm] = (mergedText, 1);
                    candidates.Add(mergedText);
                }
            }

            var isSilent = speechSpans is { Count: > 0 } &&
                           !speechSpans.Any(sp => sp.EndMs >= baseSeg.StartMs && sp.StartMs <= baseSeg.EndMs);

            var winner = normCounts.Values
                .OrderByDescending(v => v.Count)
                .ThenByDescending(v => ReadabilityScore(v.Raw))
                .First();
            if (IsHallucinationCandidate(winner.Raw, winner.Count, isSilent))
            {
                continue;
            }

            var agreement = (double)winner.Count / engineResults.Count;
            var needsArbitration = candidates.Count > 1 && winner.Count < Math.Ceiling(engineResults.Count / 2.0 + 0.1);

            if (needsArbitration)
            {
                var left = i > 0 ? primary.Segments[i - 1].Text : "";
                var right = i + 1 < primary.Segments.Count ? primary.Segments[i + 1].Text : "";
                diffs.Add(new DiffWindow(aligned.Count, baseSeg.StartMs, baseSeg.EndMs, left, right, candidates));
            }

            aligned.Add(baseSeg with
            {
                Seq = aligned.Count + 1,
                Channel = channel,
                Text = winner.Raw,
                EngineAgreement = Math.Round(agreement, 2),
                IsUncertain = needsArbitration
            });
        }

        // Preserve uncovered time ranges from longer-coverage engines (e.g. if Gemini hit 429
        // halfway through a 90-min meeting while Gipformer transcribed the full 90 minutes).
        var extras = new List<TranscriptSegment>();
        foreach (var other in engineResults
            .Where(e => !ReferenceEquals(e, primary))
            .OrderByDescending(e => e.EngineId == "groq_whisper_v3" ? 2 : e.EngineId == "gipformer_1_5" ? 1 : 0))
        {
            foreach (var seg in other.Segments)
            {
                var raw = seg.Text.Trim();
                if (string.IsNullOrEmpty(raw)) continue;

                var covered = aligned.Any(a => a.EndMs >= seg.StartMs - 300 && a.StartMs <= seg.EndMs + 300) ||
                              extras.Any(a => a.EndMs >= seg.StartMs - 300 && a.StartMs <= seg.EndMs + 300);
                if (covered) continue;

                var isSilent = speechSpans is { Count: > 0 } &&
                               !speechSpans.Any(sp => sp.EndMs >= seg.StartMs && sp.StartMs <= seg.EndMs);
                if (IsHallucinationCandidate(raw, agreeingEngineCount: 1, isSilent)) continue;

                extras.Add(seg with
                {
                    Channel = channel,
                    Text = raw,
                    EngineAgreement = Math.Round(1.0 / engineResults.Count, 2),
                    IsUncertain = false
                });
            }
        }

        if (extras.Count > 0)
        {
            var combined = aligned.Select((s, idx) => (Seg: s, OldIdx: (int?)idx))
                .Concat(extras.Select(s => (Seg: s, OldIdx: (int?)null)))
                .OrderBy(x => x.Seg.StartMs)
                .ThenBy(x => x.Seg.EndMs)
                .ToList();

            var indexMap = new Dictionary<int, int>();
            var reindexed = new List<TranscriptSegment>(combined.Count);
            for (var i = 0; i < combined.Count; i++)
            {
                if (combined[i].OldIdx is int oldIdx) indexMap[oldIdx] = i;
                reindexed.Add(combined[i].Seg with { Seq = i + 1 });
            }

            aligned = reindexed;
            diffs = diffs
                .Where(d => indexMap.ContainsKey(d.Index))
                .Select(d => d with { Index = indexMap[d.Index] })
                .ToList();
        }

        return (aligned, diffs);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();
}
