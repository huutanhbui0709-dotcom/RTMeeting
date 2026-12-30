using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RTMeeting.Core;

namespace RTMeeting.Providers;

/// <summary>
/// 3-stage meeting analyzer (extract chunks -> synthesize JSON -> verify against transcript)
/// plus deterministic segment-ID timestamp grounding and Vietnamese relative date resolution.
/// </summary>
public static partial class MeetingAnalyzer
{
    private static readonly Dictionary<string, string> MeetingTemplates = new()
    {
        ["standup"] = "Tập trung: việc đã xong, việc hôm nay, vướng mắc cụ thể và ai hỗ trợ.",
        ["project"] = "Tập trung: tiến độ từng hạng mục, mốc ngày/số liệu, rủi ro, phụ thuộc, quyết định lùi/chốt và action items.",
        ["client"] = "Tập trung: yêu cầu khách hàng, cam kết bàn giao, chi phí/điều khoản số cụ thể, câu hỏi chờ khách chốt.",
        ["one_on_one"] = "Tập trung: phản hồi cụ thể, mục tiêu phát triển, điểm vướng, cam kết hành động hai phía.",
        ["brainstorm"] = "Tập trung: các phương án được nêu (ai đề xuất), ưu/nhược điểm cụ thể, ý tưởng được chọn để thử nghiệm.",
        ["general"] = "Tập trung: mục đích, tối đa 5 kết luận chính, từng chủ đề, quyết định, việc cần làm, rủi ro và lịch họp sau."
    };

    public static List<string> ChunkTranscriptLines(
        IReadOnlyList<TranscriptSegment> segments,
        IReadOnlyDictionary<string, string> speakerNames,
        int maxWordsPerChunk = 1300)
    {
        var chunks = new List<string>();
        var sb = new StringBuilder();
        var words = 0;

        foreach (var s in segments.OrderBy(x => x.StartMs))
        {
            var who = speakerNames.GetValueOrDefault(s.SpeakerId, s.Channel == "mic" ? "Tôi" : s.SpeakerId);
            var line = $"[S{s.Seq} {FormatMs(s.StartMs)}-{FormatMs(s.EndMs)} | {s.StartMs}ms-{s.EndMs}ms] {who}: {s.Text}";
            var lineWords = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

            if (words > 0 && words + lineWords > maxWordsPerChunk)
            {
                chunks.Add(sb.ToString().Trim());
                sb.Clear();
                words = 0;
            }
            sb.AppendLine(line);
            words += lineWords;
        }
        if (sb.Length > 0) chunks.Add(sb.ToString().Trim());
        return chunks;
    }

    public static async Task<string?> ExtractSingleChunkAsync(
        MeetingJob job,
        IReadOnlyList<TranscriptSegment> chunkSegments,
        IReadOnlyDictionary<string, string> speakerNames,
        ProviderRouter router,
        int chunkNumber,
        int? totalChunks,
        CancellationToken ct,
        IReadOnlyList<string>? customVocabulary = null)
    {
        if (chunkSegments.Count == 0) return null;
        var chunks = ChunkTranscriptLines(chunkSegments, speakerNames, maxWordsPerChunk: 6000);
        if (chunks.Count == 0) return null;
        var templateHint = MeetingTemplates.GetValueOrDefault(job.MeetingType, MeetingTemplates["general"]);
        var vocabNote = customVocabulary is { Count: > 0 }
            ? $"\nTừ điển tên riêng/thuật ngữ cần viết đúng chính tả: {string.Join(", ", customVocabulary.Take(120))}."
            : "";
        var partLabel = totalChunks.HasValue ? $"{chunkNumber}/{totalChunks.Value}" : $"{chunkNumber}";

        var extractPrompt = $$"""
            Bạn đang trích xuất sự kiện cụ thể từ đoạn {{partLabel}} của cuộc họp ngày {{job.MeetingDateIso}} (loại: {{job.MeetingType}}).
            {{templateHint}}{{vocabNote}}
            Quy tắc bắt buộc:
            - Văn bản gốc có thể viết IN HOA và thiếu dấu câu; viết lại ý trích xuất bằng tiếng Việt chuẩn (viết hoa đầu câu & tên riêng).
            - Mỗi ý phải cụ thể (ai, việc gì, con số, ngày, lý do) và BẮT BUỘC giữ mã đoạn [S...] cùng mốc ms xuất hiện ngay trong nguồn.
            - Không ai nhận hoặc không nêu hạn thì ghi "chưa nêu". Không suy đoán, không viết chung chung.
            - Giữ nguyên văn cụm ngày tương đối (ví dụ "thứ Sáu tuần sau").

            Đoạn hội thoại:
            {{chunks[0]}}
            """;

        var resp = await router.CompleteWithFallbackAsync(
            new LlmRequest(
                Stage: "extract",
                Messages: [new LlmMessage("user", extractPrompt)],
                MaxTokens: 1200,
                ExpectJson: false,
                IsConfidential: job.IsConfidential),
            ct);
        return string.IsNullOrWhiteSpace(resp.Text) ? null : resp.Text.Trim();
    }

    public static async Task<JsonElement?> SynthesizeAndVerifyFromExtractsAsync(
        MeetingJob job,
        IReadOnlyList<string> extracts,
        IReadOnlyList<TranscriptSegment> segments,
        ProviderRouter router,
        CancellationToken ct,
        IReadOnlyList<string>? customVocabulary = null)
    {
        if (extracts.Count == 0 || segments.Count == 0) return null;
        var vocabNote = customVocabulary is { Count: > 0 }
            ? $"\nTừ điển tên riêng/thuật ngữ cần viết đúng chính tả: {string.Join(", ", customVocabulary.Take(120))}."
            : "";

        // Stage 2: Synthesize strict schema JSON with source_segs for deterministic ms grounding
        var synthPrompt = $$"""
            Tổng hợp các ý đã trích xuất dưới đây thành ĐÚNG 1 JSON hợp lệ (không thêm markdown) cho cuộc họp ngày {{job.MeetingDateIso}}.{{vocabNote}}
            Schema:
            {
              "schema_version": 2,
              "meeting_type": "{{job.MeetingType}}",
              "purpose": "string cụ thể",
              "key_conclusions": [{"text":"...", "source_segs":[1], "evidence_start_ms": 0, "evidence_end_ms": 0}],
              "topics": [{"title":"...", "discussion":["..."], "decisions":[{"text":"...", "source_segs":[1], "evidence_start_ms":0, "evidence_end_ms":0}], "unresolved":["..."]}],
              "action_items": [{"title":"...", "assignee_name":"chưa nêu", "due_date_iso": null, "due_text_raw":"chưa nêu", "priority":"medium", "dependency": null, "source_segs":[1], "evidence_start_ms":0, "evidence_end_ms":0, "evidence_quote":"..."}],
              "open_questions": ["..."],
              "risks_and_blockers": ["..."],
              "next_meeting": {"date_iso": null, "date_text_raw": "chưa nêu"}
            }
            Quy tắc: tối đa 5 key_conclusions; mọi kết luận/quyết định/việc phải có source_segs (số thứ tự đoạn từ [S1], [S2]...) và mốc ms thật; không có bằng chứng thì bỏ.

            Các bản trích:
            {{string.Join("\n---\n", extracts)}}
            """;

        var synthResp = await router.CompleteWithFallbackAsync(
            new LlmRequest("synthesize", [new LlmMessage("user", synthPrompt)], MaxTokens: 2200, ExpectJson: true, IsConfidential: job.IsConfidential),
            ct);

        // Stage 3: Independent verify/audit pass against the synthesized draft (falls back to draft if verify blips)
        var finalRawJson = StripCodeFences(synthResp.Text);
        try
        {
            var verifyPrompt = $$"""
                Kiểm tra lại bản JSON nháp sau đối chiếu với các bản trích gốc.{{vocabNote}}
                Xóa mọi ý chung chung không có con số/tên/việc cụ thể, xóa mục không có bằng chứng, giữ nguyên source_segs chính xác, đảm bảo không tự bịa người phụ trách hoặc hạn (nếu không rõ ghi "chưa nêu").
                Chỉ trả về JSON sạch theo đúng schema.

                JSON nháp:
                {{synthResp.Text}}

                Bản trích gốc:
                {{string.Join("\n---\n", extracts)}}
                """;

            var verifyResp = await router.CompleteWithFallbackAsync(
                new LlmRequest("verify", [new LlmMessage("user", verifyPrompt)], MaxTokens: 2200, ExpectJson: true, IsConfidential: job.IsConfidential),
                ct);
            var verifiedCandidate = StripCodeFences(verifyResp.Text);
            using var _ = JsonDocument.Parse(verifiedCandidate);
            finalRawJson = verifiedCandidate;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Keep validated draft JSON rather than losing the entire meeting analysis
        }

        var meetingDate = DateOnly.TryParse(job.MeetingDateIso, out var md) ? md : DateOnly.FromDateTime(DateTime.Now);
        var grounded = GroundTimestampsAndDates(finalRawJson, segments, meetingDate);
        using var doc = JsonDocument.Parse(grounded);
        return doc.RootElement.Clone();
    }

    public static async Task<JsonElement?> AnalyzeAsync(
        MeetingJob job,
        IReadOnlyList<TranscriptSegment> segments,
        IReadOnlyDictionary<string, string> speakerNames,
        ProviderRouter router,
        int maxWordsPerChunk,
        CancellationToken ct,
        IReadOnlyList<string>? customVocabulary = null)
    {
        if (segments.Count == 0) return null;

        var chunks = ChunkTranscriptLines(segments, speakerNames, maxWordsPerChunk);
        var templateHint = MeetingTemplates.GetValueOrDefault(job.MeetingType, MeetingTemplates["general"]);
        var vocabNote = customVocabulary is { Count: > 0 }
            ? $"\nTừ điển tên riêng/thuật ngữ cần viết đúng chính tả: {string.Join(", ", customVocabulary.Take(120))}."
            : "";
        var extracts = new List<string>();

        // Stage 1: Extract factual bullets referencing explicit [S{seq}] segment IDs
        // Fault-tolerant on 1-3h multi-chunk meetings: never discard all prior extracts if 1 chunk blips
        Exception? lastExtractErr = null;
        for (var i = 0; i < chunks.Count; i++)
        {
            var extractPrompt = $$"""
                Bạn đang trích xuất sự kiện cụ thể từ đoạn {{i + 1}}/{{chunks.Count}} của cuộc họp ngày {{job.MeetingDateIso}} (loại: {{job.MeetingType}}).
                {{templateHint}}{{vocabNote}}
                Quy tắc bắt buộc:
                - Văn bản gốc có thể viết IN HOA và thiếu dấu câu; viết lại ý trích xuất bằng tiếng Việt chuẩn (viết hoa đầu câu & tên riêng).
                - Mỗi ý phải cụ thể (ai, việc gì, con số, ngày, lý do) và BẮT BUỘC giữ mã đoạn [S...] cùng mốc ms xuất hiện ngay trong nguồn.
                - Không ai nhận hoặc không nêu hạn thì ghi "chưa nêu". Không suy đoán, không viết chung chung.
                - Giữ nguyên văn cụm ngày tương đối (ví dụ "thứ Sáu tuần sau").

                Đoạn hội thoại:
                {{chunks[i]}}
                """;

            try
            {
                var resp = await router.CompleteWithFallbackAsync(
                    new LlmRequest(
                        Stage: "extract",
                        Messages: [new LlmMessage("user", extractPrompt)],
                        MaxTokens: 1200,
                        ExpectJson: false,
                        IsConfidential: job.IsConfidential),
                    ct);
                extracts.Add(resp.Text);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastExtractErr = ex;
                // Continue extracting remaining chunks so 1 transient LLM blip doesn't discard 5 completed chunks
            }
        }

        if (extracts.Count == 0)
        {
            throw lastExtractErr ?? new InvalidOperationException("All extract chunks failed.");
        }

        return await SynthesizeAndVerifyFromExtractsAsync(job, extracts, segments, router, ct, customVocabulary);
    }

    /// <summary>
    /// Deterministically snaps evidence_start_ms/evidence_end_ms from source_segs (eliminating LLM
    /// arithmetic errors or [00:00] timestamps) and resolves Vietnamese relative dates offline too.
    /// </summary>
    public static string GroundTimestampsAndDates(
        string cleanJson,
        IReadOnlyList<TranscriptSegment> segments,
        DateOnly meetingDate)
    {
        if (segments.Count == 0) return cleanJson;
        var root = JsonNode.Parse(cleanJson) as JsonObject;
        if (root is null) return cleanJson;

        var segBySeq = segments.ToDictionary(s => s.Seq);

        void GroundEvidenceObj(JsonObject obj)
        {
            var matched = new List<TranscriptSegment>();
            if (obj["source_segs"] is JsonArray arr)
            {
                foreach (var n in arr)
                {
                    if (n is not null && n.GetValue<int?>() is int seq && segBySeq.TryGetValue(seq, out var seg))
                    {
                        matched.Add(seg);
                    }
                }
            }
            if (matched.Count > 0)
            {
                obj["evidence_start_ms"] = matched.Min(s => s.StartMs);
                obj["evidence_end_ms"] = matched.Max(s => s.EndMs);
            }
            obj.Remove("source_segs");
        }

        if (root["key_conclusions"] is JsonArray conclusions)
        {
            foreach (var item in conclusions.OfType<JsonObject>()) GroundEvidenceObj(item);
        }

        if (root["topics"] is JsonArray topics)
        {
            foreach (var t in topics.OfType<JsonObject>())
            {
                if (t["decisions"] is JsonArray decisions)
                {
                    foreach (var d in decisions.OfType<JsonObject>()) GroundEvidenceObj(d);
                }
            }
        }

        if (root["action_items"] is JsonArray actions)
        {
            foreach (var a in actions.OfType<JsonObject>())
            {
                GroundEvidenceObj(a);
                var raw = a["due_text_raw"]?.GetValue<string>() ?? "";
                var resolved = ResolveVietnameseRelativeDate(raw, meetingDate);
                if (resolved.HasValue) a["due_date_iso"] = resolved.Value.ToString("yyyy-MM-dd");
            }
        }

        if (root["next_meeting"] is JsonObject nm)
        {
            var raw = nm["date_text_raw"]?.GetValue<string>() ?? "";
            var resolved = ResolveVietnameseRelativeDate(raw, meetingDate);
            if (resolved.HasValue) nm["date_iso"] = resolved.Value.ToString("yyyy-MM-dd");
        }

        return root.ToJsonString();
    }

    public static DateOnly? ResolveVietnameseRelativeDate(string rawText, DateOnly meetingDate)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;
        var norm = TranscriptAligner.NormalizeForCompare(rawText);
        if (string.IsNullOrEmpty(norm) || norm == "chua neu") return null;

        var full = FullDateRegex().Match(rawText);
        if (full.Success &&
            int.TryParse(full.Groups[1].Value, out var d1) &&
            int.TryParse(full.Groups[2].Value, out var m1) &&
            int.TryParse(full.Groups[3].Value, out var y1))
        {
            try { return new DateOnly(y1, m1, d1); } catch { /* ignore invalid */ }
        }

        if (norm.Contains("hom nay")) return meetingDate;
        if (norm.Contains("ngay mai") || norm == "mai") return meetingDate.AddDays(1);
        if (norm.Contains("ngay kia") || norm.Contains("ngay mot")) return meetingDate.AddDays(2);

        (string Pattern, int IsoDay)[] weekdays =
        [
            (@"\b(thu hai|thu 2|t2)\b", 1),
            (@"\b(thu ba|thu 3|t3)\b", 2),
            (@"\b(thu tu|thu 4|t4)\b", 3),
            (@"\b(thu nam|thu 5|t5)\b", 4),
            (@"\b(thu sau|thu 6|t6)\b", 5),
            (@"\b(thu bay|thu 7|t7)\b", 6),
            (@"\b(chu nhat|cn)\b", 7),
        ];

        foreach (var (pat, iso) in weekdays)
        {
            if (!Regex.IsMatch(norm, pat)) continue;
            var curIso = meetingDate.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)meetingDate.DayOfWeek;
            var monday = meetingDate.AddDays(1 - curIso);
            if (norm.Contains("tuan sau") || norm.Contains("tuan toi")) return monday.AddDays(7 + (iso - 1));
            if (norm.Contains("tuan nay")) return monday.AddDays(iso - 1);
            var diff = iso - curIso;
            if (diff < 0) diff += 7;
            return meetingDate.AddDays(diff);
        }

        return null;
    }

    private static string StripCodeFences(string text)
    {
        var trimmed = Regex.Replace(text.Trim(), @"<think>[\s\S]*?</think>", "", RegexOptions.IgnoreCase).Trim();
        if (trimmed.StartsWith("```"))
        {
            var firstNl = trimmed.IndexOf('\n');
            if (firstNl > 0) trimmed = trimmed[(firstNl + 1)..];
            if (trimmed.EndsWith("```")) trimmed = trimmed[..^3];
        }
        var fb = trimmed.IndexOf('{');
        var lb = trimmed.LastIndexOf('}');
        if (fb >= 0 && lb > fb) trimmed = trimmed[fb..(lb + 1)];
        return trimmed.Trim();
    }

    private static string FormatMs(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    [GeneratedRegex(@"\b(\d{1,2})[/.-](\d{1,2})[/.-](\d{4})\b")]
    private static partial Regex FullDateRegex();
}
