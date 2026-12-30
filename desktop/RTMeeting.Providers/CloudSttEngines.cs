using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using RTMeeting.Core;

namespace RTMeeting.Providers;

/// <summary>
/// Gemini Transcribe (official /v1beta/interactions endpoint).
/// Respects API contract: custom_vocabulary is INCOMPATIBLE with diarization_mode and
/// timestamp_granularities=["word"], so when diarization or word timestamps are enabled,
/// custom_vocabulary is intentionally omitted here and passed into the LLM arbitration/analysis stages.
/// </summary>
public sealed class GeminiTranscribeEngine : ISttEngine
{
    private readonly HttpClient _http;
    private readonly ISecretStore _secrets;
    private readonly LimitsConfig _cfg;

    public string Id => "gemini_transcribe";
    public bool IsLocal => false;
    public bool AllowedForConfidential => false;

    public GeminiTranscribeEngine(HttpClient http, ISecretStore secrets, LimitsConfig cfg)
    {
        _http = http;
        _secrets = secrets;
        _cfg = cfg;
    }

    public bool IsAvailable() => !string.IsNullOrWhiteSpace(_secrets.Get("GEMINI_API_KEY"));

    public async Task<SttEngineResult> TranscribeAsync(AudioInput input, SttOptions options, CancellationToken ct)
    {
        if (options.IsConfidential)
            throw new InvalidOperationException("Gemini Transcribe is forbidden in Confidential meeting mode.");

        var apiKey = _secrets.Get("GEMINI_API_KEY")
            ?? throw new InvalidOperationException("Missing GEMINI_API_KEY in Windows Credential Manager.");

        var bytes = await File.ReadAllBytesAsync(input.FilePath, ct);
        var b64 = Convert.ToBase64String(bytes);

        var useVerbatimRich = options.EnableDiarization || options.EnableWordTimestamps;
        var modeObj = new Dictionary<string, object> { ["type"] = "verbatim" };
        if (options.EnableDiarization) modeObj["diarization_mode"] = "speaker";
        if (options.EnableWordTimestamps) modeObj["timestamp_granularities"] = new[] { "word" };

        var transcriptionConfig = new Dictionary<string, object> { ["mode"] = modeObj };
        if (!useVerbatimRich && options.CustomVocabulary is { Count: > 0 })
        {
            transcriptionConfig["custom_vocabulary"] = options.CustomVocabulary.Take(1000).ToArray();
        }

        var modelsToTry = _cfg.GeminiTranscribeModel != "gemini-3.5-transcribe"
            ? new[] { _cfg.GeminiTranscribeModel, "gemini-3.5-transcribe" }
            : new[] { _cfg.GeminiTranscribeModel };

        string body = "";
        for (var mi = 0; mi < modelsToTry.Length; mi++)
        {
            var payload = new
            {
                model = $"models/{modelsToTry[mi]}",
                input = new[]
                {
                    new { type = "audio", data = b64, mime_type = input.MimeType }
                },
                generation_config = new { transcription_config = transcriptionConfig }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, _cfg.GeminiTranscribeEndpoint);
            req.Headers.Add("x-goog-api-key", apiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            callCts.CancelAfter(TimeSpan.FromSeconds(90));
            using var resp = await _http.SendAsync(req, callCts.Token);
            if ((int)resp.StatusCode == 429)
            {
                throw new QuotaExceededException(Id, resp.Headers.RetryAfter?.Delta);
            }
            body = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode) break;
            if ((int)resp.StatusCode == 503 && mi + 1 < modelsToTry.Length)
            {
                continue; // transient high demand on primary transcribe model -> try fallback once
            }
            throw new HttpRequestException($"Gemini Transcribe HTTP {(int)resp.StatusCode}: {body}");
        }

        var segments = ParseInteractionResponse(body, input.Channel, input.DurationMs);
        var hasWordTs = segments.Any(s => s.Words is { Count: > 0 });
        return new SttEngineResult(Id, segments, HasWordTimestamps: hasWordTs);
    }

    /// <summary>
    /// Parses official /v1beta/interactions REST transcription output (steps[].content[].annotations[]
    /// where type == "word_info", carrying text, speaker, start_offset, end_offset), with fallback to outputs[].
    /// </summary>
    public static List<TranscriptSegment> ParseInteractionResponse(string json, string channel, long durationMs)
    {
        using var doc = JsonDocument.Parse(json);
        var textParts = new StringBuilder();
        var annotatedWords = new List<(TranscriptWord Word, string Speaker)>();

        void ReadContentArray(JsonElement contents)
        {
            if (contents.ValueKind != JsonValueKind.Array) return;
            foreach (var c in contents.EnumerateArray())
            {
                if (c.TryGetProperty("text", out var ct) && ct.ValueKind == JsonValueKind.String)
                    textParts.Append(ct.GetString());
                if (c.TryGetProperty("annotations", out var anns) && anns.ValueKind == JsonValueKind.Array)
                    CollectWordAnnotations(anns, channel, annotatedWords);
                if (c.TryGetProperty("words", out var cwArr) && cwArr.ValueKind == JsonValueKind.Array)
                    CollectLegacyWords(cwArr, channel, annotatedWords);
            }
        }

        // Official REST format: steps[] -> type == "model_output" -> content[] -> annotations[] (type == "word_info")
        if (doc.RootElement.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
        {
            foreach (var step in steps.EnumerateArray())
            {
                if (step.TryGetProperty("type", out var st) && st.ValueKind == JsonValueKind.String &&
                    st.GetString() != "model_output")
                    continue;
                if (step.TryGetProperty("content", out var contents))
                    ReadContentArray(contents);
            }
        }

        // Fallback compatibility: outputs[]
        if (annotatedWords.Count == 0 && doc.RootElement.TryGetProperty("outputs", out var outputs) && outputs.ValueKind == JsonValueKind.Array)
        {
            foreach (var o in outputs.EnumerateArray())
            {
                if (o.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String && textParts.Length == 0)
                    textParts.Append(t.GetString());
                if (o.TryGetProperty("annotations", out var anns) && anns.ValueKind == JsonValueKind.Array)
                    CollectWordAnnotations(anns, channel, annotatedWords);
                if (o.TryGetProperty("words", out var wArr) && wArr.ValueKind == JsonValueKind.Array)
                    CollectLegacyWords(wArr, channel, annotatedWords);
                if (o.TryGetProperty("content", out var contents))
                    ReadContentArray(contents);
            }
        }

        if (annotatedWords.Count > 0)
        {
            // Group words into timestamped segments on speaker change, >= 500ms pause, >= 6s duration, or sentence end
            var segments = new List<TranscriptSegment>();
            var seq = 1;
            var cur = new List<TranscriptWord>();
            var curSpeaker = annotatedWords[0].Speaker;

            void Flush()
            {
                if (cur.Count == 0) return;
                var joined = string.Join(' ', cur.Select(x => x.Word)).Trim();
                if (!string.IsNullOrEmpty(joined))
                {
                    segments.Add(new TranscriptSegment(
                        seq++, channel, curSpeaker,
                        cur[0].StartMs, cur[^1].EndMs,
                        joined, Words: [.. cur]));
                }
                cur.Clear();
            }

            foreach (var (w, spk) in annotatedWords)
            {
                var speakerChanged = channel != "mic" && cur.Count > 0 && spk != curSpeaker;
                var pauseGap = cur.Count > 0 && w.StartMs - cur[^1].EndMs >= 500;
                var tooLong = cur.Count > 0 && w.StartMs - cur[0].StartMs >= 6000;
                var prevEndedSentence = cur.Count > 0 && cur[^1].Word.Length > 0 &&
                                        ".?!".Contains(cur[^1].Word[^1]);

                if (speakerChanged || pauseGap || tooLong || prevEndedSentence)
                {
                    Flush();
                }
                if (cur.Count == 0) curSpeaker = spk;
                cur.Add(w);
            }
            Flush();
            return segments;
        }

        var text = textParts.ToString().Trim();
        if (string.IsNullOrEmpty(text)) return [];
        return
        [
            new TranscriptSegment(1, channel, channel == "mic" ? "ME" : "SPK_1", 0, durationMs, text)
        ];
    }

    private static void CollectWordAnnotations(JsonElement anns, string channel, List<(TranscriptWord, string)> dest)
    {
        foreach (var a in anns.EnumerateArray())
        {
            if (a.TryGetProperty("type", out var typeEl) && typeEl.GetString() != "word_info") continue;
            var txt = a.TryGetProperty("text", out var t) ? t.GetString()?.Trim() ?? "" : "";
            if (string.IsNullOrEmpty(txt)) continue;
            var sMs = ParseOffsetMs(a, "start_offset", "start_time", "start");
            var eMs = ParseOffsetMs(a, "end_offset", "end_time", "end");
            var rawSpk = a.TryGetProperty("speaker", out var spkEl) && spkEl.ValueKind == JsonValueKind.String
                ? spkEl.GetString()?.Trim()
                : null;
            var spk = NormalizeSpeakerLabel(rawSpk, channel);
            dest.Add((new TranscriptWord(txt, sMs, Math.Max(sMs, eMs)), spk));
        }
    }

    private static void CollectLegacyWords(JsonElement wArr, string channel, List<(TranscriptWord, string)> dest)
    {
        foreach (var w in wArr.EnumerateArray())
        {
            var txt = w.TryGetProperty("text", out var t) ? t.GetString()?.Trim() ?? ""
                : w.TryGetProperty("word", out var wd) ? wd.GetString()?.Trim() ?? "" : "";
            if (string.IsNullOrEmpty(txt)) continue;
            var sMs = ParseOffsetMs(w, "start_offset", "start_time", "start");
            var eMs = ParseOffsetMs(w, "end_offset", "end_time", "end");
            var rawSpk = w.TryGetProperty("speaker", out var spkEl) && spkEl.ValueKind == JsonValueKind.String
                ? spkEl.GetString()?.Trim()
                : null;
            dest.Add((new TranscriptWord(txt, sMs, Math.Max(sMs, eMs)), NormalizeSpeakerLabel(rawSpk, channel)));
        }
    }

    private static string NormalizeSpeakerLabel(string? raw, string channel)
    {
        if (channel == "mic") return "ME";
        if (string.IsNullOrWhiteSpace(raw)) return "SPK_1";
        return raw.ToUpperInvariant();
    }

    private static long ParseOffsetMs(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var el)) continue;
            if (el.ValueKind == JsonValueKind.Number) return (long)(el.GetDouble() * 1000.0);
            if (el.ValueKind == JsonValueKind.String)
            {
                var s = el.GetString()?.Trim() ?? "";
                if (s.EndsWith('s') && double.TryParse(s[..^1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sec))
                    return (long)(sec * 1000.0);
                if (double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sec2))
                    return (long)(sec2 * 1000.0);
            }
        }
        return 0;
    }
}

public sealed class GroqWhisperEngine : ISttEngine
{
    private readonly HttpClient _http;
    private readonly ISecretStore _secrets;
    private readonly LimitsConfig _cfg;

    public string Id => "groq_whisper_v3";
    public bool IsLocal => false;
    public bool AllowedForConfidential => false;

    public GroqWhisperEngine(HttpClient http, ISecretStore secrets, LimitsConfig cfg)
    {
        _http = http;
        _secrets = secrets;
        _cfg = cfg;
    }

    public bool IsAvailable() => !string.IsNullOrWhiteSpace(_secrets.Get("GROQ_API_KEY"));

    public async Task<SttEngineResult> TranscribeAsync(AudioInput input, SttOptions options, CancellationToken ct)
    {
        if (options.IsConfidential)
            throw new InvalidOperationException("Groq Whisper is forbidden in Confidential meeting mode.");

        var apiKey = _secrets.Get("GROQ_API_KEY")
            ?? throw new InvalidOperationException("Missing GROQ_API_KEY in Windows Credential Manager.");

        var fileInfo = new FileInfo(input.FilePath);
        if (fileInfo.Length > _cfg.GroqMaxFileBytes)
        {
            throw new InvalidOperationException($"Audio file {fileInfo.Length} bytes exceeds Groq {_cfg.GroqMaxFileBytes} byte limit. Split into 4-min FLAC chunks first.");
        }

        using var form = new MultipartFormDataContent();
        await using var fs = File.OpenRead(input.FilePath);
        var streamContent = new StreamContent(fs);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue(input.MimeType);
        form.Add(streamContent, "file", Path.GetFileName(input.FilePath));
        form.Add(new StringContent(_cfg.GroqWhisperModel), "model");
        form.Add(new StringContent("verbose_json"), "response_format");
        form.Add(new StringContent("segment"), "timestamp_granularities[]");
        if (!string.IsNullOrWhiteSpace(options.LanguageHint))
        {
            form.Add(new StringContent(options.LanguageHint), "language");
        }
        if (options.CustomVocabulary is { Count: > 0 })
        {
            form.Add(new StringContent(string.Join(", ", options.CustomVocabulary.Take(100))), "prompt");
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, _cfg.GroqWhisperEndpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Content = form;

        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        callCts.CancelAfter(TimeSpan.FromSeconds(90));
        using var resp = await _http.SendAsync(req, callCts.Token);
        if ((int)resp.StatusCode == 429)
        {
            throw new QuotaExceededException(Id, resp.Headers.RetryAfter?.Delta);
        }
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Groq Whisper HTTP {(int)resp.StatusCode}: {body}");
        }

        var segments = new List<TranscriptSegment>();
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("segments", out var segArr) && segArr.ValueKind == JsonValueKind.Array)
        {
            var seq = 1;
            foreach (var s in segArr.EnumerateArray())
            {
                var startMs = (long)(s.GetProperty("start").GetDouble() * 1000);
                var endMs = (long)(s.GetProperty("end").GetDouble() * 1000);
                var txt = s.GetProperty("text").GetString()?.Trim() ?? "";
                if (string.IsNullOrEmpty(txt)) continue;
                double? avgLogProb = s.TryGetProperty("avg_logprob", out var lp) ? lp.GetDouble() : null;
                double? conf = avgLogProb.HasValue ? Math.Clamp(Math.Exp(avgLogProb.Value), 0, 1) : null;
                segments.Add(new TranscriptSegment(seq++, input.Channel, input.Channel == "mic" ? "ME" : "SPK_1", startMs, endMs, txt, conf));
            }
        }

        return new SttEngineResult(Id, segments, HasWordTimestamps: false);
    }
}

public sealed class WorkersAiWhisperEngine : ISttEngine
{
    private readonly HttpClient _http;
    private readonly ISecretStore _secrets;
    private readonly LimitsConfig _cfg;

    public string Id => "workers_ai_whisper_turbo";
    public bool IsLocal => false;
    public bool AllowedForConfidential => true;

    public WorkersAiWhisperEngine(HttpClient http, ISecretStore secrets, LimitsConfig cfg)
    {
        _http = http;
        _secrets = secrets;
        _cfg = cfg;
    }

    public bool IsAvailable() => !string.IsNullOrWhiteSpace(_secrets.Get("CLOUD_SESSION_TOKEN"));

    public async Task<SttEngineResult> TranscribeAsync(AudioInput input, SttOptions options, CancellationToken ct)
    {
        var token = _secrets.Get("CLOUD_SESSION_TOKEN")
            ?? throw new InvalidOperationException("Missing CLOUD_SESSION_TOKEN.");

        var bytes = await File.ReadAllBytesAsync(input.FilePath, ct);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_cfg.CloudApiBaseUrl.TrimEnd('/')}/api/ai/workers-ai/transcribe");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("X-Audio-Seconds", (input.DurationMs / 1000.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
        req.Content = new ByteArrayContent(bytes);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        callCts.CancelAfter(TimeSpan.FromSeconds(90));
        using var resp = await _http.SendAsync(req, callCts.Token);
        if ((int)resp.StatusCode == 429)
        {
            throw new QuotaExceededException(Id, null);
        }
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Workers AI STT HTTP {(int)resp.StatusCode}: {body}");
        }

        var segments = new List<TranscriptSegment>();
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("result", out var res) &&
            res.TryGetProperty("segments", out var segArr) &&
            segArr.ValueKind == JsonValueKind.Array)
        {
            var seq = 1;
            foreach (var s in segArr.EnumerateArray())
            {
                var startMs = s.TryGetProperty("start", out var st) ? (long)(st.GetDouble() * 1000) : 0;
                var endMs = s.TryGetProperty("end", out var en) ? (long)(en.GetDouble() * 1000) : input.DurationMs;
                var txt = s.TryGetProperty("text", out var t) ? t.GetString()?.Trim() ?? "" : "";
                if (string.IsNullOrEmpty(txt)) continue;
                segments.Add(new TranscriptSegment(seq++, input.Channel, input.Channel == "mic" ? "ME" : "SPK_1", startMs, endMs, txt));
            }
        }
        else if (doc.RootElement.TryGetProperty("result", out var resText) &&
                 resText.TryGetProperty("text", out var fullText))
        {
            var txt = fullText.GetString()?.Trim() ?? "";
            if (!string.IsNullOrEmpty(txt))
            {
                segments.Add(new TranscriptSegment(1, input.Channel, input.Channel == "mic" ? "ME" : "SPK_1", 0, input.DurationMs, txt));
            }
        }

        // Workers AI whisper-large-v3-turbo returns segment/VTT timing only (no per-word timestamps)
        return new SttEngineResult(Id, segments, HasWordTimestamps: false);
    }
}

public sealed class QuotaExceededException(string engineId, TimeSpan? retryAfter)
    : Exception($"Quota exceeded (HTTP 429) on engine {engineId}")
{
    public string EngineId { get; } = engineId;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
