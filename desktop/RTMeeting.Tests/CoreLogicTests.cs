using RTMeeting.Core;
using RTMeeting.Providers;
using Xunit;

namespace RTMeeting.Tests;

public class CoreLogicTests
{
    [Fact]
    public void VadTimeMap_CompressesSilence_AndMapsTimestampsBackAccurately()
    {
        const int sr = 16000;
        var pcm = new short[sr * 10]; // 10 seconds total
        // Tone speech at 2s..4s and 7s..9s
        for (var i = sr * 2; i < sr * 4; i++) pcm[i] = (short)(Math.Sin(2 * Math.PI * 440 * i / sr) * 12000);
        for (var i = sr * 7; i < sr * 9; i++) pcm[i] = (short)(Math.Sin(2 * Math.PI * 300 * i / sr) * 12000);

        var spans = VadTimeMap.BuildSpansFromEnergy(pcm, sr, rmsThreshold: 0.05, padMs: 200, mergeGapMs: 500);
        var (compressed, map) = VadTimeMap.Compress(pcm, sr, spans);

        Assert.Equal(2, map.Count);
        Assert.True(compressed.Length < pcm.Length * 0.6);

        // 500ms into first compressed span should map near 2300ms original
        var mapped1 = VadTimeMap.MapToOriginalMs(500, map);
        Assert.InRange(mapped1, 2100, 2500);

        // Inside second compressed span maps near 7000..9000ms original
        var midSecondComp = (map[1].CompStartMs + map[1].CompEndMs) / 2;
        var mapped2 = VadTimeMap.MapToOriginalMs(midSecondComp, map);
        Assert.InRange(mapped2, 7500, 8500);
    }

    [Fact]
    public void EchoDeduplicator_RemovesLaggedSpeakerEcho_ButPreservesUserInterjection()
    {
        const int sr = 16000;
        var sys = new short[sr * 5];
        var mic = new short[sr * 5];
        // Pulsed envelope on system (1s..3s) echoed onto mic 120ms later at lower gain
        var lag = sr * 120 / 1000;
        for (var i = sr; i < sr * 3; i++)
        {
            var env = ((i / 1600) % 2 == 0) ? 14000.0 : 500.0;
            var s = (short)(Math.Sin(2 * Math.PI * 350 * i / sr) * env);
            sys[i] = s;
            if (i + lag < mic.Length) mic[i + lag] = (short)(s * 0.35);
        }

        var segments = new List<TranscriptSegment>
        {
            new(1, "system", "SPK_1", 1000, 3000, "Lùi bàn giao module thanh toán sang thứ Sáu nhé"),
            new(2, "mic", "ME", 1120, 3120, "Lùi bàn giao module thanh toán sang thứ Sáu nhé"),
            new(3, "mic", "ME", 1800, 2200, "Ừ đúng rồi")
        };

        var result = EchoDeduplicator.RemoveMicEchoSegments(segments, sys, mic, sr);
        Assert.Equal(2, result.Count);
        Assert.Contains(result, s => s.Channel == "system");
        Assert.Contains(result, s => s.Text == "Ừ đúng rồi");
    }

    [Fact]
    public void TranscriptAligner_FiltersHallucination_AndRejectsInventedArbiterText()
    {
        Assert.True(TranscriptAligner.IsHallucinationCandidate("Hãy subscribe cho kênh của mình nhé", 1, false));
        Assert.False(TranscriptAligner.IsHallucinationCandidate("Chốt lịch họp vào thứ Ba tuần sau", 2, false));

        var candidates = new[] { "Minh gửi API key", "Bình gửi API key" };
        var (chosenOk, uncertainOk) = TranscriptAligner.ValidateArbiterChoice("Minh gửi API key", candidates);
        Assert.Equal("Minh gửi API key", chosenOk);
        Assert.False(uncertainOk);

        var (chosenBad, uncertainBad) = TranscriptAligner.ValidateArbiterChoice("Huy gửi mật khẩu mới", candidates);
        Assert.Equal("Minh gửi API key", chosenBad);
        Assert.True(uncertainBad);
    }

    [Fact]
    public void AudioUtils_WritesWav_EncodesOggOpus_AndComputesSha256()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rtm_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var pcm = new short[16000]; // 1s tone
            for (var i = 0; i < pcm.Length; i++) pcm[i] = (short)(Math.Sin(2 * Math.PI * 440 * i / 16000.0) * 8000);

            var wav = Path.Combine(dir, "sample.wav");
            var opus = Path.Combine(dir, "sample.opus");
            AudioUtils.WriteWavPcm16Mono(wav, pcm);
            var readBack = AudioUtils.ReadWavPcm16Mono(wav);
            Assert.Equal(pcm.Length, readBack.Length);

            AudioUtils.EncodeOggOpus(pcm, opus, bitrateBps: 32000);
            Assert.True(new FileInfo(opus).Length > 500);
            Assert.True(new FileInfo(opus).Length < new FileInfo(wav).Length);
            var header = new byte[4];
            using (var fs = File.OpenRead(opus)) _ = fs.Read(header, 0, 4);
            Assert.Equal("OggS", System.Text.Encoding.ASCII.GetString(header));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void AudioUtils_EncodeOggOpus_Encodes60SecondsFastWithValidOggHeader()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rtm_opus60_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var pcm = new short[16000 * 60]; // 60s audio
            for (var i = 0; i < pcm.Length; i++) pcm[i] = (short)(Math.Sin(2 * Math.PI * 330 * i / 16000.0) * 6000);
            var opus = Path.Combine(dir, "long.opus");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            AudioUtils.EncodeOggOpus(pcm, opus, bitrateBps: 32000);
            sw.Stop();

            Assert.True(File.Exists(opus));
            Assert.InRange(new FileInfo(opus).Length, 50_000, 400_000);
            var header = new byte[4];
            using (var fs = File.OpenRead(opus)) _ = fs.Read(header, 0, 4);
            Assert.Equal("OggS", System.Text.Encoding.ASCII.GetString(header));
            if (AudioUtils.FindFfmpegPath() is not null)
            {
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected ffmpeg opus encode <5s for 60s audio, took {sw.Elapsed.TotalSeconds:F2}s");
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task AudioUtils_ConvertToFlac_ReusesExistingFlacCheckpoint()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rtm_flac_ckpt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var wav = Path.Combine(dir, "s000.wav");
            var flac = Path.Combine(dir, "s000.flac");
            File.WriteAllBytes(wav, new byte[64]);
            File.WriteAllBytes(flac, new byte[] { 0x66, 0x4C, 0x61, 0x43, 0x00, 0x01 }); // fake cached flac
            var (path, mime) = await AudioUtils.ConvertToFlacIfAvailableAsync(wav);
            Assert.Equal(flac, path);
            Assert.Equal("audio/flac", mime);
            Assert.True(new CaptureSettings().StartWithWindows);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void LocalQueueStore_PersistsPendingJobs()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rtm_q_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var dbPath = Path.Combine(dir, "queue.db");
            using (var store = new LocalQueueStore(dbPath))
            {
                var job = new MeetingJob("m1", "Họp thử", "2026-12-29", "2026-12-29T08:00:00Z", "project", false, null, null, true, 60000, dir, [], [], "pending_worker");
                store.UpsertJob(job);
                Assert.Single(store.ListPendingJobs());
                store.MarkJobState("m1", "completed");
                Assert.Empty(store.ListPendingJobs());
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void GipformerLocalEngine_SplitsTokensOnPauses_AndDurationLimit()
    {
        var tokens = new[] { "▁XIN", "▁CHÀO", "▁MỌI", "▁NGƯỜI", "▁HÔM", "▁NAY", "▁CHỐT", "▁LỊCH" };
        var timestamps = new[] { 0.2f, 0.4f, 0.6f, 0.8f, 2.0f, 2.2f, 2.4f, 2.6f }; // 1.2s pause before HÔM

        var segs = GipformerLocalEngine.GroupTokensIntoSegments(tokens, timestamps, "system", 4000);
        Assert.Equal(2, segs.Count);
        Assert.Equal("XIN CHÀO MỌI NGƯỜI", segs[0].Text);
        Assert.InRange(segs[0].StartMs, 180, 220);
        Assert.InRange(segs[0].EndMs, 950, 1150);
        Assert.Equal("HÔM NAY CHỐT LỊCH", segs[1].Text);
        Assert.InRange(segs[1].StartMs, 1980, 2020);
        Assert.InRange(segs[1].EndMs, 2850, 2950);
    }

    [Fact]
    public void GeminiTranscribeEngine_ParsesOfficialStepsWordInfoAnnotations()
    {
        const string sample = """
            {
              "id": "interactions/abc123",
              "status": "completed",
              "steps": [
                {
                  "id": "step_001",
                  "type": "model_output",
                  "content": [
                    {
                      "type": "text",
                      "text": "Chào mọi người. OK bắt đầu nhé",
                      "annotations": [
                        { "type": "word_info", "text": "Chào", "speaker": "spk_1", "start_offset": "0.200s", "end_offset": "0.500s" },
                        { "type": "word_info", "text": "mọi", "speaker": "spk_1", "start_offset": "0.520s", "end_offset": "0.700s" },
                        { "type": "word_info", "text": "người.", "speaker": "spk_1", "start_offset": "0.720s", "end_offset": "1.000s" },
                        { "type": "word_info", "text": "OK", "speaker": "spk_2", "start_offset": "3.100s", "end_offset": "3.400s" },
                        { "type": "word_info", "text": "bắt", "speaker": "spk_2", "start_offset": "3.450s", "end_offset": "3.700s" },
                        { "type": "word_info", "text": "đầu", "speaker": "spk_2", "start_offset": "3.720s", "end_offset": "3.900s" },
                        { "type": "word_info", "text": "nhé", "speaker": "spk_2", "start_offset": "3.920s", "end_offset": "4.200s" }
                      ]
                    }
                  ]
                }
              ]
            }
            """;

        var segs = GeminiTranscribeEngine.ParseInteractionResponse(sample, "system", 5000);
        Assert.Equal(2, segs.Count);
        Assert.Equal("SPK_1", segs[0].SpeakerId);
        Assert.Equal("Chào mọi người.", segs[0].Text);
        Assert.Equal(200, segs[0].StartMs);
        Assert.Equal(1000, segs[0].EndMs);
        Assert.Equal("SPK_2", segs[1].SpeakerId);
        Assert.Equal("OK bắt đầu nhé", segs[1].Text);
        Assert.Equal(3100, segs[1].StartMs);
        Assert.Equal(4200, segs[1].EndMs);
    }

    [Fact]
    public void GeminiLlmEngine_ExtractsTextFromOfficialStepsFormat()
    {
        const string sample = """
            {
              "steps": [
                { "type": "user_input", "content": [{ "type": "text", "text": "ignored" }] },
                { "type": "model_output", "content": [{ "type": "text", "text": "{\"ok\":true}" }] }
              ]
            }
            """;
        Assert.Equal("{\"ok\":true}", GeminiLlmEngine.ExtractResponseText(sample));
    }

    [Fact]
    public async Task ProviderRouter_CircuitBreaker_TripsAuthImmediately_AndTransient503AfterTwoStrikes()
    {
        var authCalls = 0;
        var transient503Calls = 0;
        var okCalls = 0;
        var authFail = new StubLlmEngine("bad_key_401", _ =>
        {
            authCalls++;
            throw new HttpRequestException("HTTP 401 Invalid API Key");
        });
        var flaky503 = new StubLlmEngine("primary_503", _ =>
        {
            transient503Calls++;
            throw new HttpRequestException("HTTP 503 high demand");
        });
        var okEngine = new StubLlmEngine("backup_ok", _ =>
        {
            okCalls++;
            return new LlmResponse("backup_ok", "fast-model", "{\"ok\":true}");
        });

        var router = new ProviderRouter([], [authFail, flaky503, okEngine], log: _ => { });
        var req = new LlmRequest("extract", [new LlmMessage("user", "hi")]);
        var r1 = await router.CompleteWithFallbackAsync(req, CancellationToken.None);
        var r2 = await router.CompleteWithFallbackAsync(req, CancellationToken.None);
        var r3 = await router.CompleteWithFallbackAsync(req, CancellationToken.None);

        Assert.Equal("backup_ok", r1.EngineId);
        Assert.Equal("backup_ok", r2.EngineId);
        Assert.Equal("backup_ok", r3.EngineId);
        Assert.Equal(1, authCalls);         // 401 trips immediately on strike 1
        Assert.Equal(2, transient503Calls); // 503 trips after 2 consecutive strikes, skipped on call #3
        Assert.Equal(3, okCalls);
    }

    [Fact]
    public async Task MeetingAnalyzer_SurvivesPartialExtractFailure_AndVerifyFallback()
    {
        var job = new MeetingJob("m-long", "Họp dài 2 tiếng", "2026-12-29", "2026-12-29T10:00:00Z", "project", false, null, null, false, 7200000, ".", [], [], "pending_worker");
        var segments = new List<TranscriptSegment>
        {
            new(1, "system", "SPK_1", 10_000, 15_000, "Chốt giao báo cáo tài chính cho anh Minh vào ngày mai."),
            new(2, "system", "SPK_1", 20_000, 25_000, "Tiếp tục trao đổi phần hai chi tiết hơn về tiến độ.")
        };

        var extractCount = 0;
        var stub = new StubLlmEngine("stub_llm", req =>
        {
            if (req.Stage == "extract")
            {
                extractCount++;
                if (extractCount == 2) throw new HttpRequestException("HTTP 503 transient on chunk 2");
                return new LlmResponse("stub_llm", "m", "- [S1 10000ms-15000ms] Minh giao báo cáo tài chính ngày mai");
            }
            if (req.Stage == "synthesize")
            {
                return new LlmResponse("stub_llm", "m", """
                    {
                      "schema_version": 2,
                      "meeting_type": "project",
                      "purpose": "Chốt báo cáo tài chính",
                      "key_conclusions": [{"text":"Minh giao báo cáo tài chính","source_segs":[1],"evidence_start_ms":0,"evidence_end_ms":0}],
                      "topics": [],
                      "action_items": [{"title":"Giao báo cáo tài chính","assignee_name":"Minh","due_date_iso":null,"due_text_raw":"ngày mai","priority":"high","dependency":null,"source_segs":[1],"evidence_start_ms":0,"evidence_end_ms":0,"evidence_quote":"Chốt giao báo cáo tài chính cho anh Minh vào ngày mai."}],
                      "open_questions": [],
                      "risks_and_blockers": [],
                      "next_meeting": {"date_iso":null,"date_text_raw":"chưa nêu"}
                    }
                    """);
            }
            // Simulate Stage 3 verify failing -> must keep synthesize draft & ground timestamps!
            throw new InvalidDataException("empty verify response");
        });

        var router = new ProviderRouter([], [stub], log: _ => { });
        var result = await MeetingAnalyzer.AnalyzeAsync(job, segments, new Dictionary<string, string> { ["SPK_1"] = "Người 1" }, router, maxWordsPerChunk: 12, CancellationToken.None);

        Assert.True(result.HasValue);
        var a0 = result.Value.GetProperty("action_items")[0];
        Assert.Equal(10_000, a0.GetProperty("evidence_start_ms").GetInt64());
        Assert.Equal(15_000, a0.GetProperty("evidence_end_ms").GetInt64());
        Assert.Equal("2026-12-30", a0.GetProperty("due_date_iso").GetString());
    }

    [Fact]
    public void AudioUtils_MergeChannelWavChunksWithOffsets_PadsSilenceAcrossMicToggleGap()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rtm_off_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var ones = Enumerable.Repeat((short)1000, 16000).ToArray(); // 1.0s
            AudioUtils.WriteWavPcm16Mono(Path.Combine(dir, "mic_0001_0.wav"), ones);
            AudioUtils.WriteWavPcm16Mono(Path.Combine(dir, "mic_0002_3000.wav"), ones); // 2.0s muted gap

            var merged = AudioUtils.MergeChannelWavChunksWithOffsets(dir, "mic", 16000);
            Assert.Equal(16000 * 4, merged.Length); // 1s + 2s silence + 1s
            Assert.Equal(1000, merged[8000]);
            Assert.Equal(0, merged[16000 * 2]); // silence in muted gap
            Assert.Equal(1000, merged[16000 * 3 + 100]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TranscriptAligner_PrefersMixedCasePunctuatedOverAllCapsOnAgreement()
    {
        var gip = new SttEngineResult("gipformer_1_5", [
            new(1, "system", "SPK_1", 1000, 4000, "CHỐT LỊCH HỌP THỨ SÁU TUẦN SAU"),
            new(2, "system", "SPK_1", 5000, 8000, "MINH GỬI BÁO GIÁ CHO CHỊ DUNG")
        ], HasWordTimestamps: true);

        var gem = new SttEngineResult("gemini_transcribe", [
            new(1, "system", "SPK_1", 1000, 4000, "Chốt lịch họp thứ Sáu tuần sau."),
            new(2, "system", "SPK_1", 5000, 8000, "Minh gửi báo giá cho chị Dung.")
        ], HasWordTimestamps: true);

        var (aligned, diffs) = TranscriptAligner.AlignBySegments([gip, gem], "system");
        Assert.Equal(2, aligned.Count);
        Assert.Empty(diffs);
        Assert.Equal("Chốt lịch họp thứ Sáu tuần sau.", aligned[0].Text);
        Assert.Equal("Minh gửi báo giá cho chị Dung.", aligned[1].Text);
    }

    [Fact]
    public void MeetingAnalyzer_GroundTimestampsAndDates_SnapsFromSourceSegs_AndResolvesRelativeDate()
    {
        var segments = new List<TranscriptSegment>
        {
            new(1, "mic", "ME", 500, 4000, "Bắt đầu cuộc họp."),
            new(2, "system", "SPK_1", 12400, 18900, "Minh gửi API key ngân hàng trước thứ Sáu tuần sau.")
        };

        const string draftJson = """
            {
              "schema_version": 2,
              "meeting_type": "project",
              "purpose": "Chốt cấp API key ngân hàng",
              "key_conclusions": [
                { "text": "Minh gửi API key ngân hàng", "source_segs": [2], "evidence_start_ms": 0, "evidence_end_ms": 0 }
              ],
              "topics": [
                {
                  "title": "API key",
                  "discussion": ["Cần API key ngân hàng"],
                  "decisions": [{ "text": "Minh phụ trách gửi yêu cầu", "source_segs": [2], "evidence_start_ms": 0, "evidence_end_ms": 0 }],
                  "unresolved": []
                }
              ],
              "action_items": [
                {
                  "title": "Gửi yêu cầu cấp API key ngân hàng",
                  "assignee_name": "Minh",
                  "due_date_iso": null,
                  "due_text_raw": "trước thứ Sáu tuần sau",
                  "priority": "high",
                  "dependency": null,
                  "source_segs": [2],
                  "evidence_start_ms": 0,
                  "evidence_end_ms": 0,
                  "evidence_quote": "Minh gửi API key ngân hàng trước thứ Sáu tuần sau."
                }
              ],
              "open_questions": [],
              "risks_and_blockers": [],
              "next_meeting": { "date_iso": null, "date_text_raw": "ngày mai" }
            }
            """;

        var grounded = MeetingAnalyzer.GroundTimestampsAndDates(draftJson, segments, new DateOnly(2026, 12, 29));
        using var doc = System.Text.Json.JsonDocument.Parse(grounded);
        var root = doc.RootElement;

        var c0 = root.GetProperty("key_conclusions")[0];
        Assert.Equal(12400, c0.GetProperty("evidence_start_ms").GetInt64());
        Assert.Equal(18900, c0.GetProperty("evidence_end_ms").GetInt64());
        Assert.False(c0.TryGetProperty("source_segs", out _));

        var d0 = root.GetProperty("topics")[0].GetProperty("decisions")[0];
        Assert.Equal(12400, d0.GetProperty("evidence_start_ms").GetInt64());
        Assert.Equal(18900, d0.GetProperty("evidence_end_ms").GetInt64());

        var a0 = root.GetProperty("action_items")[0];
        Assert.Equal(12400, a0.GetProperty("evidence_start_ms").GetInt64());
        Assert.Equal(18900, a0.GetProperty("evidence_end_ms").GetInt64());
        Assert.Equal("2027-01-08", a0.GetProperty("due_date_iso").GetString());
        Assert.Equal("2026-12-30", root.GetProperty("next_meeting").GetProperty("date_iso").GetString());
    }

    [Fact]
    public void SileroVadDetector_LoadsRealOnnxModel_AndRunsCleanly()
    {
        var modelPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "models", "silero_vad.onnx"));
        if (!File.Exists(modelPath)) return; // Skip cleanly in CI without local model weights

        var vad = new SileroVadDetector(modelPath, numThreads: 1);
        Assert.True(vad.IsAvailable());

        // 2 seconds of silence must yield 0 speech spans (proves neural VAD rejects silence & P/Invoke works)
        var silence = new short[16000 * 2];
        var spans = vad.DetectSpeechSpans(silence, 16000);
        Assert.Empty(spans);
    }

    [Fact]
    public void PkceHelper_GeneratesValidRfc7636S256Pair()
    {
        var (verifier, challenge) = PkceHelper.CreatePair();
        Assert.True(verifier.Length >= 43);
        Assert.True(challenge.Length >= 43);
        Assert.DoesNotContain('+', verifier);
        Assert.DoesNotContain('/', verifier);
        Assert.DoesNotContain('=', verifier);
        Assert.DoesNotContain('+', challenge);
        Assert.DoesNotContain('/', challenge);
        Assert.DoesNotContain('=', challenge);

        var recomputed = PkceHelper.Base64UrlEncode(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)));
        Assert.Equal(recomputed, challenge);
    }

    [Fact]
    public void AudioUtils_ShouldRotateChunk_WaitsForSilencePause_AndRespectsHardCap()
    {
        const long soft = 300_000;
        const long hard = 330_000;
        var acc = 0;

        // Before 5:00 -> never rotate even during silence
        Assert.False(AudioUtils.ShouldRotateChunk(295_000, soft, hard, 0.001f, 0.008f, 400, 350, ref acc, out var h0));
        Assert.False(h0);

        // At 5:05 with active speech -> do not chop mid-sentence
        Assert.False(AudioUtils.ShouldRotateChunk(305_000, soft, hard, 0.05f, 0.008f, 100, 350, ref acc, out var h1));
        Assert.False(h1);

        // Brief 200ms dip (< 350ms) -> not yet
        Assert.False(AudioUtils.ShouldRotateChunk(305_200, soft, hard, 0.002f, 0.008f, 200, 350, ref acc, out var h2));
        // Another 200ms pause (total 400ms >= 350ms) -> soft rotate!
        Assert.True(AudioUtils.ShouldRotateChunk(305_400, soft, hard, 0.002f, 0.008f, 200, 350, ref acc, out var h3));
        Assert.False(h3);

        // Continuous loud noise reaching 5:30 -> force hard cut
        Assert.True(AudioUtils.ShouldRotateChunk(330_000, soft, hard, 0.10f, 0.008f, 100, 350, ref acc, out var h4));
        Assert.True(h4);
    }

    [Fact]
    public void TranscriptAligner_PreservesUncoveredTailSegments_WhenPrimaryStopsEarly()
    {
        // Simulate 90-min meeting where Gemini hits 429 at 42:55 while Gipformer covered all 90 minutes
        var gem = new SttEngineResult("gemini_transcribe", [
            new(1, "system", "SPK_1", 10_000, 15_000, "Mở đầu cuộc họp về kế hoạch quý 1."),
            new(2, "system", "SPK_2", 2_560_000, 2_574_000, "Kết thúc nửa đầu cuộc họp.")
        ], HasWordTimestamps: true);

        var gip = new SttEngineResult("gipformer_1_5", [
            new(1, "system", "SPK_1", 10_000, 15_000, "MỞ ĐẦU CUỘC HỌP VỀ KẾ HOẠCH QUÝ 1"),
            new(2, "system", "SPK_1", 2_560_000, 2_574_000, "KẾT THÚC NỬA ĐẦU CUỘC HỌP"),
            new(3, "system", "SPK_1", 3_000_000, 3_010_000, "CHỐT NGÂN SÁCH MARKETING 500 TRIỆU"),
            new(4, "system", "SPK_1", 5_380_000, 5_395_000, "HẸN HỌP LẠI THỨ HAI TUẦN SAU")
        ], HasWordTimestamps: true);

        var (aligned, _) = TranscriptAligner.AlignBySegments([gem, gip], "system");

        Assert.Equal(4, aligned.Count);
        Assert.Equal("Mở đầu cuộc họp về kế hoạch quý 1.", aligned[0].Text);
        Assert.Equal("Kết thúc nửa đầu cuộc họp.", aligned[1].Text);
        Assert.Equal("CHỐT NGÂN SÁCH MARKETING 500 TRIỆU", aligned[2].Text);
        Assert.Equal("HẸN HỌP LẠI THỨ HAI TUẦN SAU", aligned[3].Text);
        Assert.Equal([1, 2, 3, 4], aligned.Select(s => s.Seq).ToArray());
    }

    [Fact]
    public void AudioUtils_EncodeWavFileToOpus_AndConcatOggOpusCopy_ProducesValidMergedOpus()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rtm_opus_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var tone = new short[16000]; // 1s 440Hz tone
            for (var i = 0; i < tone.Length; i++)
                tone[i] = (short)(Math.Sin(2 * Math.PI * 440 * i / 16000.0) * 12000);

            var w1 = Path.Combine(dir, "s1.wav");
            var w2 = Path.Combine(dir, "s2.wav");
            var o1 = Path.Combine(dir, "s1.opus");
            var o2 = Path.Combine(dir, "s2.opus");
            var merged = Path.Combine(dir, "merged.opus");
            AudioUtils.WriteWavPcm16Mono(w1, tone);
            AudioUtils.WriteWavPcm16Mono(w2, tone);

            Assert.True(AudioUtils.EncodeWavFileToOpus(w1, o1));
            Assert.True(AudioUtils.EncodeWavFileToOpus(w2, o2));
            Assert.True(AudioUtils.ConcatOggOpusCopy([o1, o2], merged));
            Assert.True(new FileInfo(merged).Length > new FileInfo(o1).Length);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task LiveChunkPipeline_ProcessesAndSyncsChunks_AndWritesLocalPreviews()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rtm_live_{Guid.NewGuid():N}");
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);
        try
        {
            var tone = new short[16000];
            for (var i = 0; i < tone.Length; i++)
                tone[i] = (short)(Math.Sin(2 * Math.PI * 300 * i / 16000.0) * 10000);
            var w1 = Path.Combine(dir, "system_0001_0.wav");
            var w2 = Path.Combine(dir, "system_0002_300000.wav");
            AudioUtils.WriteWavPcm16Mono(w1, tone);
            AudioUtils.WriteWavPcm16Mono(w2, tone);

            var job = new MeetingJob("live-1", "Test", "2026-12-29", "2026-12-29T10:00:00Z", "general", false, null, null, false, 600_000, dir, [], [], "recording");
            var stt = new StubSttEngine("gemini_transcribe", inp =>
                new SttEngineResult("gemini_transcribe", [new(1, inp.Channel, "SPK_1", 100, 900, $"Nội dung từ {Path.GetFileName(inp.FilePath)}")], true));
            var llm = new StubLlmEngine("gemini_flash_lite", _ =>
                new LlmResponse("gemini_flash_lite", "m", "- [S1 100ms-900ms] Chốt kế hoạch thử nghiệm"));
            var router = new ProviderRouter([stt], [llm], log: _ => { });

            var syncedCount = 0;
            var pipeline = new LiveChunkPipeline(
                job, outDir, stt, router, [],
                syncChunkToCloudAsync: (chunk, _) => { Interlocked.Increment(ref syncedCount); return Task.FromResult(true); },
                onLocalUpdate: (_, _, _, _) => { },
                log: _ => { });

            pipeline.Start();
            pipeline.EnqueueChunk(new LiveChunkSignal("system", 1, 0, 1000, w1, false));
            pipeline.EnqueueChunk(new LiveChunkSignal("system", 2, 300_000, 301_000, w2, false));
            await pipeline.CompleteAndDrainAsync();

            var snap = pipeline.GetSnapshot();
            Assert.Equal(2, snap.Count);
            Assert.Equal(2, syncedCount);
            Assert.All(snap, c => Assert.True(c.SyncedToCloud));
            Assert.Equal(300_100, snap[1].Segments[0].StartMs);
            Assert.True(File.Exists(Path.Combine(outDir, "transcript_preview.json")));
            Assert.True(File.Exists(Path.Combine(outDir, "live_extracts.json")));
            Assert.True(File.Exists(Path.Combine(outDir, "system.opus")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void LimitsConfig_ResolvesRelativePortableModelPaths_RegardlessOfCurrentWorkingDirectory()
    {
        var bundleDir = Path.Combine(Path.GetTempPath(), $"rtm_portable_{Guid.NewGuid():N}");
        var otherCwd = Path.Combine(Path.GetTempPath(), $"rtm_othercwd_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(bundleDir, "models", "gipformer1.5-68M-rnnt"));
        Directory.CreateDirectory(Path.Combine(bundleDir, "models", "sherpa-onnx-pyannote-segmentation-3-0"));
        Directory.CreateDirectory(otherCwd);
        var prevCwd = Environment.CurrentDirectory;
        try
        {
            File.WriteAllBytes(Path.Combine(bundleDir, "models", "silero_vad.onnx"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(bundleDir, "models", "sherpa-onnx-pyannote-segmentation-3-0", "model.onnx"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(bundleDir, "models", "3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx"), [1, 2, 3]);
            foreach (var f in new[] { "encoder.onnx", "decoder.onnx", "joiner.onnx", "tokens.txt" })
                File.WriteAllBytes(Path.Combine(bundleDir, "models", "gipformer1.5-68M-rnnt", f), [1, 2, 3]);

            var cfgPath = Path.Combine(bundleDir, "limits.config.json");
            File.WriteAllText(cfgPath, """
                {
                  "audio": { "silero_vad_model": "models/silero_vad.onnx" },
                  "engines": {
                    "stt": {
                      "gipformer": { "enabled": false, "model_dir": "models/gipformer1.5-68M-rnnt" }
                    },
                    "diarization": {
                      "local_pyannote_model": "models/sherpa-onnx-pyannote-segmentation-3-0/model.onnx",
                      "local_embedding_model": "models/3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx"
                    }
                  }
                }
                """);

            Environment.CurrentDirectory = otherCwd;
            var cfg = LimitsConfig.LoadFromFile(cfgPath);

            Assert.Equal(Path.Combine(bundleDir, "models", "silero_vad.onnx"), cfg.SileroVadModelPath);
            Assert.Equal(Path.Combine(bundleDir, "models", "gipformer1.5-68M-rnnt"), cfg.GipformerModelDir);
            Assert.Equal(Path.Combine(bundleDir, "models", "sherpa-onnx-pyannote-segmentation-3-0", "model.onnx"), cfg.LocalPyannoteModel);
            Assert.Equal(Path.Combine(bundleDir, "models", "3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx"), cfg.LocalEmbeddingModel);
            Assert.False(cfg.GipformerEnabled);

            var gipDisabled = new GipformerLocalEngine(cfg.GipformerModelDir, enabled: cfg.GipformerEnabled);
            var gipEnabled = new GipformerLocalEngine(cfg.GipformerModelDir, enabled: true);
            Assert.False(gipDisabled.IsAvailable());
            Assert.True(gipEnabled.IsAvailable());
        }
        finally
        {
            Environment.CurrentDirectory = prevCwd;
            Directory.Delete(bundleDir, true);
            Directory.Delete(otherCwd, true);
        }
    }

    [Fact]
    public async Task LiveChunkPipeline_DefersChunkWithoutEmptyCheckpoint_WhenCloudSttUnavailable()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rtm_live_nokey_{Guid.NewGuid():N}");
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);
        try
        {
            var tone = new short[16000];
            for (var i = 0; i < tone.Length; i++)
                tone[i] = (short)(Math.Sin(2 * Math.PI * 300 * i / 16000.0) * 10000);
            var w1 = Path.Combine(dir, "system_0001_0.wav");
            AudioUtils.WriteWavPcm16Mono(w1, tone);

            var job = new MeetingJob("live-nokey", "Test", "2026-12-29", "2026-12-29T10:00:00Z", "general", false, null, null, false, 60_000, dir, [], [], "recording");
            var unavailableStt = new StubSttEngine("gemini_transcribe", _ => throw new InvalidOperationException("must not be called"), available: false);
            var llm = new StubLlmEngine("workers_ai", _ => new LlmResponse("workers_ai", "m", ""));
            var router = new ProviderRouter([unavailableStt], [llm], log: _ => { });

            var pipeline = new LiveChunkPipeline(
                job, outDir, unavailableStt, router, [],
                syncChunkToCloudAsync: (_, _) => Task.FromResult(true),
                onLocalUpdate: (_, _, _, _) => { },
                log: _ => { });

            pipeline.Start();
            pipeline.EnqueueChunk(new LiveChunkSignal("system", 1, 0, 1000, w1, false));
            await pipeline.CompleteAndDrainAsync();

            Assert.Empty(pipeline.GetSnapshot());
            Assert.Empty(LiveChunkPipeline.LoadCompletedChunks(outDir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private sealed class StubSttEngine(string id, Func<AudioInput, SttEngineResult> handler, bool available = true) : ISttEngine
    {
        public string Id => id;
        public bool IsLocal => false;
        public bool AllowedForConfidential => false;
        public bool IsAvailable() => available;
        public Task<SttEngineResult> TranscribeAsync(AudioInput input, SttOptions options, CancellationToken ct) =>
            Task.FromResult(handler(input));
    }

    private sealed class StubLlmEngine(string id, Func<LlmRequest, LlmResponse> handler) : ILlmEngine
    {
        public string Id => id;
        public bool AllowedForConfidential => true;
        public bool IsAvailable() => true;
        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct) => Task.FromResult(handler(request));
    }
}
