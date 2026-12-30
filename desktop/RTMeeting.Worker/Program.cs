using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using RTMeeting.Core;
using RTMeeting.Providers;

namespace RTMeeting.Worker;

/// <summary>
/// Isolated post-meeting worker executable.
/// Runs in Efficiency Mode (max 2 CPU threads), skips processing when running on battery
/// if pause-on-battery is enabled, writes stage-by-stage checkpoints + live progress.json
/// for instant Local-First playback on the web UI, uploads audio early to R2 (?commit=1),
/// overlaps local + cloud STT, deletes local temp files ONLY after server confirms checksum,
/// then exits to return 100% RAM.
/// </summary>
internal static class Program
{
    private static readonly string WorkerLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RTMeeting",
        "worker.log");

    private static readonly object LogLock = new();
    private static readonly object ProgressLock = new();

    private static void Log(string msg)
    {
        var line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {msg}";
        Console.WriteLine(line);
        try
        {
            lock (LogLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(WorkerLogPath)!);
                File.AppendAllText(WorkerLogPath, line + Environment.NewLine);
            }
        }
        catch { /* ignore logging failure */ }
    }

    private static void WriteAtomicText(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }

    private static async Task WriteAtomicTextAsync(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, content, Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }

    private sealed record VadCheckpoint(string Sig, List<TimeSpanMs> Spans, List<VadMapEntry> TimeMap, double Peak);
    private sealed record SttEngineCheckpoint(string EngineId, bool HasWordTimestamps, List<TranscriptSegment> Segments);

    private static string ComputeSourceAudioSignature(string workDir)
    {
        var wavs = Directory.GetFiles(workDir, "*.wav")
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(f => $"{Path.GetFileName(f)}:{new FileInfo(f).Length}");
        return string.Join("|", wavs);
    }

    private static async Task<int> Main(string[] args)
    {
        EfficiencyMode.Apply(maxLogicalThreads: 2);

        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: RTMeeting.Worker --job <job.json> [--config <limits.config.json>] [--ignore-battery]");
            return 2;
        }

        string? jobPath = null;
        var configPath = Path.Combine(AppContext.BaseDirectory, "limits.config.json");
        var ignoreBattery = false;
        var liveMode = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--job" && i + 1 < args.Length) jobPath = args[++i];
            else if (args[i] == "--config" && i + 1 < args.Length) configPath = args[++i];
            else if (args[i] == "--ignore-battery") ignoreBattery = true;
            else if (args[i] == "--live") liveMode = true;
        }

        if (string.IsNullOrEmpty(jobPath) || !File.Exists(jobPath))
        {
            Console.Error.WriteLine($"Job file not found: {jobPath}");
            return 2;
        }

        if (!liveMode && !ignoreBattery && EfficiencyMode.IsOnBatteryPower())
        {
            Console.WriteLine("[Worker] Running on battery; deferring post-meeting processing.");
            return 75; // EX_TEMPFAIL: retry later when plugged in
        }

        var job = JsonSerializer.Deserialize<MeetingJob>(await File.ReadAllTextAsync(jobPath))
            ?? throw new InvalidDataException("Invalid job JSON");
        var cfg = LimitsConfig.LoadFromFile(configPath);
        var secrets = new WindowsCredentialStore();
        using var http = AudioUtils.CreatePreferredIpv4HttpClient(TimeSpan.FromMinutes(10));

        var outDir = Path.Combine(job.WorkDir, "out");
        Directory.CreateDirectory(outDir);
        var progressPath = Path.Combine(outDir, "progress.json");
        var uploadedAssetsPath = Path.Combine(outDir, "uploaded_assets.json");

        // Live 5-minute pipelined mode while recording is in progress (cloud-only, zero Gipformer load!)
        if (liveMode && !job.IsConfidential)
        {
            await RunLiveWatchLoopAsync(jobPath, job, outDir, progressPath, http, secrets, cfg);
            // Reload finalized job.json written by Tray on StopRecording()
            try
            {
                var updated = JsonSerializer.Deserialize<MeetingJob>(await File.ReadAllTextAsync(jobPath));
                if (updated is not null) job = updated;
            }
            catch { /* keep existing job snapshot */ }
            if (!ignoreBattery && EfficiencyMode.IsOnBatteryPower())
            {
                Log("[Worker] Live session ended on battery; deferring finalization until plugged in.");
                return 75;
            }
        }

        var audioSig = ComputeSourceAudioSignature(job.WorkDir);
        var audioSigPath = Path.Combine(outDir, "audio_sig.txt");
        var sigMatches = File.Exists(audioSigPath) && File.ReadAllText(audioSigPath).Trim() == audioSig;
        if (!sigMatches)
        {
            WriteAtomicText(audioSigPath, audioSig);
        }

        var uploadedAssets = LoadUploadedAssets(uploadedAssetsPath, sigMatches);
        var uploadedAssetsLock = new object();

        var hasSysAudio = false;
        var hasMicAudio = false;
        var cloudAudioUploaded = uploadedAssets.ContainsKey("audio_system") || uploadedAssets.ContainsKey("audio_mic");
        var segmentsCount = 0;
        var hasAnalysis = false;

        void UpdateProgress(string stage, string label, int percent, string? err = null)
        {
            lock (ProgressLock)
            {
                var info = new LocalProgressInfo(
                    MeetingId: job.MeetingId,
                    Stage: stage,
                    Label: label,
                    Percent: Math.Clamp(percent, 0, 100),
                    UpdatedAt: DateTimeOffset.UtcNow.ToString("O"),
                    HasSystemAudio: hasSysAudio,
                    HasMicAudio: hasMicAudio,
                    SegmentsCount: segmentsCount,
                    HasAnalysis: hasAnalysis,
                    CloudAudioUploaded: cloudAudioUploaded,
                    Error: err);
                try { WriteAtomicText(progressPath, JsonSerializer.Serialize(info)); } catch { }
            }
        }

        var swTotal = Stopwatch.StartNew();
        Log($"[Worker] Start meeting {job.MeetingId} (dur={job.DurationMs}ms, micAny={job.MicEnabledAny}, confidential={job.IsConfidential}, resume={sigMatches})");
        UpdateProgress("preparing_audio", "Đang chuẩn bị âm thanh...", 3);

        // 1. Check audio files & merge/encode Opus (fast native ffmpeg ~5s vs 4m30s Concentus; skips if valid checkpoint exists)
        var sysOpusCandidate = Path.Combine(outDir, "system.opus");
        var micOpusCandidate = Path.Combine(outDir, "mic.opus");
        var hasSysWavs = Directory.GetFiles(job.WorkDir, "system_*.wav").Length > 0;
        var hasMicWavs = Directory.GetFiles(job.WorkDir, "mic_*.wav").Length > 0;
        if (!hasSysWavs && !hasMicWavs)
        {
            Log($"[Worker] No recorded audio chunks found in {job.WorkDir}");
            UpdateProgress("error", "Không tìm thấy tệp âm thanh.", 0, "no_audio");
            return 1;
        }

        var transcriptPath = Path.Combine(outDir, "transcript.json");
        var transcriptSigPath = Path.Combine(outDir, "transcript.sig");
        var canReuseTranscript = sigMatches && File.Exists(transcriptPath) &&
                                 File.Exists(transcriptSigPath) && File.ReadAllText(transcriptSigPath).Trim() == audioSig;

        // Check if 5-minute live chunk pipeline already transcribed & encoded ALL or MOST source WAVs
        var liveChunks = LiveChunkPipeline.LoadCompletedChunks(outDir);
        var allSourceWavs = Directory.GetFiles(job.WorkDir, "*.wav")
            .Where(f => new FileInfo(f).Length > 44)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(f => (FullPath: f, Name: Path.GetFileName(f), Length: new FileInfo(f).Length))
            .ToList();
        var liveChunkByFile = liveChunks.ToDictionary(c => c.WavFileName, StringComparer.OrdinalIgnoreCase);
        var missingLiveWavs = !job.IsConfidential && liveChunks.Count > 0
            ? allSourceWavs.Where(w => !(liveChunkByFile.TryGetValue(w.Name, out var lc) && lc.WavBytes == w.Length)).ToList()
            : allSourceWavs;
        var liveCoversAllWavs = !job.IsConfidential && allSourceWavs.Count > 0 && missingLiveWavs.Count == 0;
        // Also reuse live chunks when >= 50% of chunks are already transcribed live (recover ONLY the 1-N missing chunks!)
        var canRecoverMissingLiveChunks = !job.IsConfidential && !liveCoversAllWavs && liveChunks.Count > 0 &&
                                          liveChunks.Count * 2 >= allSourceWavs.Count;

        var needSysEncode = hasSysWavs && !(sigMatches && File.Exists(sysOpusCandidate) && new FileInfo(sysOpusCandidate).Length > 0);
        var needMicEncode = hasMicWavs && !(sigMatches && File.Exists(micOpusCandidate) && new FileInfo(micOpusCandidate).Length > 0);

        if (liveCoversAllWavs || canRecoverMissingLiveChunks)
        {
            // Pre-encode any missing WAV chunks' per-chunk opus so stream-copy concat stays < 0.3s!
            if (canRecoverMissingLiveChunks)
            {
                var chunksDir = Path.Combine(outDir, "live_chunks");
                Directory.CreateDirectory(chunksDir);
                foreach (var mw in missingLiveWavs)
                {
                    var (mCh, mIdx, _) = ParseWavChunkName(mw.Name);
                    var mOpus = Path.Combine(chunksDir, $"{mCh}_{mIdx:D4}.opus");
                    AudioUtils.EncodeWavFileToOpus(mw.FullPath, mOpus, bitrateBps: 32000);
                }
            }
            var sysParts = allSourceWavs
                .Where(w => w.Name.StartsWith("system_", StringComparison.OrdinalIgnoreCase))
                .Select(w =>
                {
                    if (liveChunkByFile.TryGetValue(w.Name, out var lc) && !string.IsNullOrEmpty(lc.OpusPath)) return lc.OpusPath!;
                    var (mCh, mIdx, _) = ParseWavChunkName(w.Name);
                    return Path.Combine(outDir, "live_chunks", $"{mCh}_{mIdx:D4}.opus");
                })
                .Where(p => File.Exists(p) && new FileInfo(p).Length > 0)
                .ToList();
            var micParts = allSourceWavs
                .Where(w => w.Name.StartsWith("mic_", StringComparison.OrdinalIgnoreCase))
                .Select(w =>
                {
                    if (liveChunkByFile.TryGetValue(w.Name, out var lc) && !string.IsNullOrEmpty(lc.OpusPath)) return lc.OpusPath!;
                    var (mCh, mIdx, _) = ParseWavChunkName(w.Name);
                    return Path.Combine(outDir, "live_chunks", $"{mCh}_{mIdx:D4}.opus");
                })
                .Where(p => File.Exists(p) && new FileInfo(p).Length > 0)
                .ToList();
            if (needSysEncode && sysParts.Count == allSourceWavs.Count(w => w.Name.StartsWith("system_", StringComparison.OrdinalIgnoreCase)) &&
                AudioUtils.ConcatOggOpusCopy(sysParts, sysOpusCandidate))
                needSysEncode = false;
            if (needMicEncode && micParts.Count == allSourceWavs.Count(w => w.Name.StartsWith("mic_", StringComparison.OrdinalIgnoreCase)) &&
                AudioUtils.ConcatOggOpusCopy(micParts, micOpusCandidate))
                needMicEncode = false;
        }

        short[] sysPcm = [];
        short[] micPcm = [];
        if (needSysEncode || (!canReuseTranscript && !liveCoversAllWavs && !canRecoverMissingLiveChunks && hasSysWavs))
        {
            sysPcm = AudioUtils.MergeChannelWavChunksWithOffsets(job.WorkDir, "system", AudioUtils.TargetSampleRate);
        }
        if (needMicEncode || (!canReuseTranscript && !liveCoversAllWavs && !canRecoverMissingLiveChunks && hasMicWavs))
        {
            micPcm = AudioUtils.MergeChannelWavChunksWithOffsets(job.WorkDir, "mic", AudioUtils.TargetSampleRate);
        }

        static double PeakOf(short[] arr)
        {
            var m = 0;
            for (var i = 0; i < arr.Length; i++) { var a = Math.Abs((int)arr[i]); if (a > m) m = a; }
            return m / 32768.0;
        }
        if (sysPcm.Length > 0 || micPcm.Length > 0)
        {
            Log($"[Worker] Audio merged: sys={sysPcm.Length / (double)AudioUtils.TargetSampleRate:F1}s (peak={PeakOf(sysPcm):F3}), mic={micPcm.Length / (double)AudioUtils.TargetSampleRate:F1}s (peak={PeakOf(micPcm):F3})");
        }

        // 2. Encode long-term Ogg Opus 32 kbps mono (reusing checkpoint if already encoded)
        string? sysOpusPath = null;
        string? micOpusPath = null;
        var swOpus = Stopwatch.StartNew();
        if (hasSysWavs)
        {
            sysOpusPath = sysOpusCandidate;
            if (needSysEncode && sysPcm.Length > 0)
            {
                AudioUtils.EncodeOggOpus(sysPcm, sysOpusPath, bitrateBps: 32000);
            }
            if (File.Exists(sysOpusPath) && new FileInfo(sysOpusPath).Length > 0) hasSysAudio = true;
            else sysOpusPath = null;
        }
        if (hasMicWavs)
        {
            micOpusPath = micOpusCandidate;
            if (needMicEncode && micPcm.Length > 0)
            {
                AudioUtils.EncodeOggOpus(micPcm, micOpusPath, bitrateBps: 32000);
            }
            if (File.Exists(micOpusPath) && new FileInfo(micOpusPath).Length > 0) hasMicAudio = true;
            else micOpusPath = null;
        }
        Log($"[Worker] Opus ready in {swOpus.Elapsed.TotalSeconds:F1}s (sys={(sysOpusPath is not null ? new FileInfo(sysOpusPath).Length : 0)}B, mic={(micOpusPath is not null ? new FileInfo(micOpusPath).Length : 0)}B, resumed={!needSysEncode && !needMicEncode})");
        UpdateProgress("audio_ready", "Âm thanh đã sẵn sàng nghe ngay — đang tách lời nói...", 10);

        // 2b. Early cloud create + background audio upload to R2 (?commit=1) while VAD/STT runs!
        var sessionToken = secrets.Get("CLOUD_SESSION_TOKEN");
        var remoteCreated = false;
        Task? earlyAudioUploadTask = null;
        if (!string.IsNullOrWhiteSpace(sessionToken))
        {
            try
            {
                await EnsureRemoteMeetingCreatedAsync(http, cfg.CloudApiBaseUrl, sessionToken, job);
                remoteCreated = true;
            }
            catch (Exception ex)
            {
                Log($"[Worker] Early meeting create warning: {ex.Message}");
            }

            if (remoteCreated)
            {
                earlyAudioUploadTask = Task.Run(async () =>
                {
                    try
                    {
                        var uploadedAny = false;
                        if (sysOpusPath is not null && !HasUploadedAsset(uploadedAssets, uploadedAssetsLock, "audio_system"))
                        {
                            var rec = await UploadSingleAssetAsync(http, cfg.CloudApiBaseUrl, sessionToken, job.MeetingId, "audio_system", sysOpusPath, "audio/ogg", "opus", commitNow: true);
                            SaveUploadedAsset(uploadedAssets, uploadedAssetsLock, uploadedAssetsPath, rec);
                            Log($"[Worker] Early audio_system uploaded & committed ({rec.SizeBytes}B).");
                            uploadedAny = true;
                        }
                        if (micOpusPath is not null && !HasUploadedAsset(uploadedAssets, uploadedAssetsLock, "audio_mic"))
                        {
                            var rec = await UploadSingleAssetAsync(http, cfg.CloudApiBaseUrl, sessionToken, job.MeetingId, "audio_mic", micOpusPath, "audio/ogg", "opus", commitNow: true);
                            SaveUploadedAsset(uploadedAssets, uploadedAssetsLock, uploadedAssetsPath, rec);
                            Log($"[Worker] Early audio_mic uploaded & committed ({rec.SizeBytes}B).");
                            uploadedAny = true;
                        }
                        if (uploadedAny) cloudAudioUploaded = true;
                    }
                    catch (Exception ex)
                    {
                        Log($"[Worker] Early audio upload deferred to final upload: {ex.Message}");
                    }
                });
            }
        }

        // 2c. Fetch user custom dictionary from Cloudflare (for Groq prompt, LLM arbitration & analysis)
        var customVocab = !string.IsNullOrWhiteSpace(sessionToken)
            ? await FetchCustomVocabularyAsync(http, cfg.CloudApiBaseUrl, sessionToken)
            : [];
        if (customVocab.Count > 0)
        {
            Log($"[Worker] Loaded {customVocab.Count} custom dictionary terms.");
        }

        var llmEngines = new List<ILlmEngine>
        {
            new GeminiLlmEngine(http, secrets, cfg, cfg.GeminiLlmFallback, "gemini_flash_lite"),
            new GeminiLlmEngine(http, secrets, cfg, cfg.GeminiLlmPrimary, "gemini_primary"),
            new GroqLlmEngine(http, secrets, cfg),
            new WorkersAiLlmEngine(http, secrets, cfg),
            new OllamaLlmEngine(http, cfg)
        };

        TranscriptDocument? transcriptDoc = null;
        var anySpeechDetected = false;

        if (canReuseTranscript)
        {
            try
            {
                transcriptDoc = JsonSerializer.Deserialize<TranscriptDocument>(await File.ReadAllTextAsync(transcriptPath));
                if (transcriptDoc is not null)
                {
                    segmentsCount = transcriptDoc.Segments.Count;
                    anySpeechDetected = segmentsCount > 0;
                    Log($"[Worker] Resumed transcript from checkpoint: {segmentsCount} segments.");
                }
            }
            catch { transcriptDoc = null; }
        }

        var gipPct = 0;
        var gemPct = 0;
        void ReportSttProgress()
        {
            var combined = 18 + (int)Math.Round(Math.Max(gipPct, (gipPct + gemPct) / 2.0) * 0.57);
            UpdateProgress("transcribing", $"Đang nhận diện giọng nói ({Math.Clamp(combined, 18, 75)}%)...", combined);
        }

        var gipEngine = new GipformerLocalEngine(cfg.GipformerModelDir, numThreads: 2, onWindowProgress: (done, total) =>
        {
            if (total <= 0) return;
            var pct = done * 100 / total;
            if (pct != gipPct && (done == total || pct % 4 == 0))
            {
                gipPct = pct;
                ReportSttProgress();
            }
        }, enabled: cfg.GipformerEnabled);
        var sttEngines = new List<ISttEngine>
        {
            gipEngine,
            new GeminiTranscribeEngine(http, secrets, cfg),
            new GroqWhisperEngine(http, secrets, cfg),
            new WorkersAiWhisperEngine(http, secrets, cfg)
        };
        var router = new ProviderRouter(sttEngines, llmEngines, log: Log, llmCallTimeout: TimeSpan.FromSeconds(60));

        if (transcriptDoc is null && canRecoverMissingLiveChunks)
        {
            Log($"[Worker] Recovering {missingLiveWavs.Count} missing chunk(s) to complement {liveChunks.Count} completed live chunk(s)...");
            UpdateProgress("transcribing", $"Đang hoàn tất {missingLiveWavs.Count} đoạn cuối...", 72);
            var geminiForMissing = sttEngines.FirstOrDefault(e => e.Id == "gemini_transcribe");
            var gemini429 = false;
            var chunksDir = Path.Combine(outDir, "live_chunks");
            Directory.CreateDirectory(chunksDir);
            var nextSeq = liveChunks.SelectMany(c => c.Segments).Select(s => s.Seq).DefaultIfEmpty(0).Max() + 1;

            foreach (var mw in missingLiveWavs)
            {
                var (ch, idx, startMs) = ParseWavChunkName(mw.Name);
                var durMs = Math.Max(1000L, (mw.Length - 44) * 1000L / (AudioUtils.TargetSampleRate * 2));
                var opusPath = Path.Combine(chunksDir, $"{ch}_{idx:D4}.opus");
                List<TranscriptSegment> recoveredSegs = [];
                var usedEngine = "gipformer_1_5";
                var hasWordTs = false;

                if (!gemini429 && geminiForMissing is not null && geminiForMissing.IsAvailable())
                {
                    try
                    {
                        var (flacPath, mime) = await AudioUtils.ConvertToFlacIfAvailableAsync(mw.FullPath);
                        var res = await geminiForMissing.TranscribeAsync(
                            new AudioInput(flacPath, ch, durMs, mime),
                            new SttOptions(EnableDiarization: ch == "system", EnableWordTimestamps: true, IsConfidential: false),
                            CancellationToken.None);
                        usedEngine = geminiForMissing.Id;
                        hasWordTs = res.HasWordTimestamps;
                        recoveredSegs = res.Segments.Select(s => s with
                        {
                            Seq = nextSeq++,
                            Channel = ch,
                            SpeakerId = ch == "mic" ? "ME" : s.SpeakerId,
                            StartMs = s.StartMs + startMs,
                            EndMs = s.EndMs + startMs,
                            Words = s.Words?.Select(w => w with { StartMs = w.StartMs + startMs, EndMs = w.EndMs + startMs }).ToList()
                        }).ToList();
                    }
                    catch (QuotaExceededException)
                    {
                        gemini429 = true;
                        Log($"[Worker] Gemini 429 on missing chunk {mw.Name}; falling back to local Gipformer (~30s).");
                    }
                    catch (Exception ex)
                    {
                        Log($"[Worker] Gemini failed on missing chunk {mw.Name}, falling back to Gipformer: {ex.Message}");
                    }
                }

                if (recoveredSegs.Count == 0 && gipEngine.IsAvailable())
                {
                    var res = await Task.Run(() => gipEngine.TranscribeAsync(
                        new AudioInput(mw.FullPath, ch, durMs, "audio/wav"),
                        new SttOptions(EnableDiarization: false, EnableWordTimestamps: false, IsConfidential: false),
                        CancellationToken.None));
                    usedEngine = gipEngine.Id;
                    hasWordTs = res.HasWordTimestamps;
                    recoveredSegs = res.Segments.Select(s => s with
                    {
                        Seq = nextSeq++,
                        Channel = ch,
                        SpeakerId = ch == "mic" ? "ME" : s.SpeakerId,
                        StartMs = s.StartMs + startMs,
                        EndMs = s.EndMs + startMs,
                        Words = s.Words?.Select(w => w with { StartMs = w.StartMs + startMs, EndMs = w.EndMs + startMs }).ToList()
                    }).ToList();
                }

                string? extractText = null;
                if (recoveredSegs.Count > 0)
                {
                    var spkDict = BuildSpeakers(recoveredSegs).ToDictionary(s => s.Id, s => s.DisplayName);
                    try
                    {
                        extractText = await MeetingAnalyzer.ExtractSingleChunkAsync(
                            job, recoveredSegs, spkDict, router, idx, allSourceWavs.Count, CancellationToken.None, customVocab);
                    }
                    catch (Exception ex)
                    {
                        Log($"[Worker] Extract skipped on recovered chunk {mw.Name}: {ex.Message}");
                    }
                }

                var rec = new LiveChunkResult(
                    Channel: ch,
                    ChunkIndex: idx,
                    StartMs: startMs,
                    EndMs: startMs + durMs,
                    WavFileName: mw.Name,
                    WavBytes: mw.Length,
                    OpusPath: File.Exists(opusPath) ? opusPath : null,
                    EngineId: usedEngine,
                    HasWordTimestamps: hasWordTs,
                    Segments: recoveredSegs,
                    ExtractText: extractText,
                    SyncedToCloud: false);
                await WriteAtomicTextAsync(Path.Combine(chunksDir, $"{ch}_{idx:D4}.json"), JsonSerializer.Serialize(rec));
                liveChunks.Add(rec);
                Log($"[Worker] Recovered missing chunk {mw.Name} via {usedEngine}: {recoveredSegs.Count} segs, extract={(extractText is not null ? "yes" : "no")}.");
            }

            liveChunks = liveChunks.OrderBy(c => c.StartMs).ThenBy(c => c.ChunkIndex).ToList();
            liveCoversAllWavs = true;
        }

        if (transcriptDoc is null && liveCoversAllWavs)
        {
            var mergedLiveSegs = liveChunks
                .SelectMany(c => c.Segments)
                .OrderBy(s => s.StartMs)
                .ThenBy(s => s.Seq)
                .Select((s, i) => s with { Seq = i + 1 })
                .ToList();
            if (mergedLiveSegs.Count > 0)
            {
                var dedupedLive = EchoDeduplicator.RemoveMicEchoSegments(
                    mergedLiveSegs,
                    sysPcm.Length > 0 ? sysPcm : null,
                    micPcm.Length > 0 ? micPcm : null,
                    AudioUtils.TargetSampleRate);
                var liveSpeakers = BuildSpeakers(dedupedLive);
                var liveEngines = liveChunks.Select(c => c.EngineId).Where(id => !string.IsNullOrEmpty(id)).Distinct().Order().ToList();
                transcriptDoc = new TranscriptDocument(
                    SchemaVersion: 2,
                    MeetingId: job.MeetingId,
                    DurationMs: job.DurationMs,
                    SampleRate: AudioUtils.TargetSampleRate,
                    MicActiveSpans: job.MicActiveSpans,
                    Bookmarks: job.Bookmarks,
                    EnginesUsed: liveEngines,
                    VadTimeMap: [],
                    Speakers: liveSpeakers,
                    Segments: dedupedLive);
                await WriteAtomicTextAsync(transcriptPath, JsonSerializer.Serialize(transcriptDoc));
                WriteAtomicText(transcriptSigPath, audioSig);
                segmentsCount = dedupedLive.Count;
                anySpeechDetected = true;
                Log($"[Worker] Reused all {liveChunks.Count} live 5-min chunks: {segmentsCount} segments (skipped redundant full-file STT).");
                UpdateProgress("aligning", "Đã ghép đủ bản ghi chép từ các đoạn 5 phút...", 78);
            }
        }

        if (transcriptDoc is null)
        {
            // 3. Neural Silero VAD silence compression (with checkpoint resume) + exact vad_time_map
            var sileroVad = new SileroVadDetector(cfg.SileroVadModelPath, numThreads: 2);
            var localDiarizer = new SherpaLocalDiarizer(cfg.LocalPyannoteModel, cfg.LocalEmbeddingModel, numThreads: 2);
            var vadMaps = new Dictionary<string, List<VadMapEntry>>();
            var allSegments = new List<TranscriptSegment>();
            var enginesUsed = new HashSet<string>();

            foreach (var (ch, pcm) in new[] { ("system", sysPcm), ("mic", micPcm) })
            {
                if (pcm.Length == 0) continue;
                var chPeak = PeakOf(pcm);
                var vadMetaPath = Path.Combine(outDir, $"{ch}_vad_meta.json");
                var compWavPath = Path.Combine(outDir, $"{ch}_vad.wav");

                List<TimeSpanMs> speechSpans;
                List<VadMapEntry> timeMap;
                long compDurationMs;
                short[]? compressed = null;

                VadCheckpoint? vadCkpt = null;
                if (sigMatches && File.Exists(vadMetaPath))
                {
                    try
                    {
                        var loaded = JsonSerializer.Deserialize<VadCheckpoint>(await File.ReadAllTextAsync(vadMetaPath));
                        if (loaded is not null && loaded.Sig == audioSig &&
                            (loaded.Spans.Count == 0 || (File.Exists(compWavPath) && new FileInfo(compWavPath).Length > 44)))
                        {
                            vadCkpt = loaded;
                        }
                    }
                    catch { vadCkpt = null; }
                }

                if (vadCkpt is not null)
                {
                    speechSpans = vadCkpt.Spans;
                    timeMap = vadCkpt.TimeMap;
                    compDurationMs = timeMap.Count > 0 ? timeMap[^1].CompEndMs : 0;
                    Log($"[Worker] VAD on {ch} resumed from checkpoint: {speechSpans.Count} spans, compressed={compDurationMs / 1000.0:F1}s");
                }
                else
                {
                    UpdateProgress("vad", "Đang tách đoạn lời nói...", 12);
                    string vadKind;
                    if (sileroVad.IsAvailable())
                    {
                        try
                        {
                            speechSpans = sileroVad.DetectSpeechSpans(pcm, AudioUtils.TargetSampleRate);
                            vadKind = "silero_vad";
                            if (speechSpans.Count == 0 && chPeak >= 0.03)
                            {
                                speechSpans = VadTimeMap.BuildSpansFromEnergy(pcm, AudioUtils.TargetSampleRate, rmsThreshold: 0.015);
                                vadKind = "energy_fallback_after_silero";
                            }
                        }
                        catch (Exception ex)
                        {
                            Log($"[Worker] Silero VAD error on {ch}, falling back to energy VAD: {ex.Message}");
                            speechSpans = VadTimeMap.BuildSpansFromEnergy(pcm, AudioUtils.TargetSampleRate);
                            vadKind = "energy_fallback";
                        }
                    }
                    else
                    {
                        speechSpans = VadTimeMap.BuildSpansFromEnergy(pcm, AudioUtils.TargetSampleRate);
                        vadKind = "energy";
                    }

                    (compressed, timeMap) = VadTimeMap.Compress(pcm, AudioUtils.TargetSampleRate, speechSpans);
                    compDurationMs = (long)compressed.Length * 1000 / AudioUtils.TargetSampleRate;
                    Log($"[Worker] VAD on {ch} ({vadKind}): {speechSpans.Count} spans, compressed={compDurationMs / 1000.0:F1}s");
                    if (compressed.Length > 0)
                    {
                        AudioUtils.WriteWavPcm16Mono(compWavPath, compressed);
                    }
                    await WriteAtomicTextAsync(vadMetaPath, JsonSerializer.Serialize(new VadCheckpoint(audioSig, speechSpans, timeMap, chPeak)));
                }

                vadMaps[ch] = timeMap;
                if (compDurationMs <= 0) continue;
                anySpeechDetected = true;

                // Build <= 300s (5-min) FLAC slices for Gemini/Groq (cuts 90-min calls from 48 -> 18, avoiding 30 RPM 429 bursts)
                var cloudSlices = await BuildCloudSttSlicesAsync(compressed, compWavPath, timeMap, outDir, ch, maxSliceMs: 300_000, prefix: $"{ch}_c");
                compressed = null; // Free compressed PCM buffer before STT to lower peak RAM
                Log($"[Worker] Prepared {cloudSlices.Count} cloud STT slice(s) on {ch} (max 300s each).");
                UpdateProgress("transcribing", "Đang nhận diện giọng nói...", 18);

                var eligible = router.EligibleStt(job.IsConfidential).ToList();
                var engineResults = new List<SttEngineResult>();
                var resultsLock = new object();

                // Run Local Gipformer (CPU) + Cloud Gemini Transcribe (network I/O, 3x concurrent slices) IN PARALLEL!
                var localEngine = eligible.FirstOrDefault(e => e.IsLocal);
                var geminiEngine = eligible.FirstOrDefault(e => e.Id == "gemini_transcribe");
                var otherCloudEngines = eligible.Where(e => !e.IsLocal && e.Id != "gemini_transcribe").ToList();

                async Task RunEngineAsync(ISttEngine engine, bool writePreviewOnFinish)
                {
                    var engineCkptPath = Path.Combine(outDir, $"stt_{ch}_{engine.Id}.json");
                    if (sigMatches && File.Exists(engineCkptPath))
                    {
                        try
                        {
                            var ckpt = JsonSerializer.Deserialize<SttEngineCheckpoint>(await File.ReadAllTextAsync(engineCkptPath));
                            if (ckpt is not null && ckpt.Segments.Count > 0)
                            {
                                lock (resultsLock)
                                {
                                    engineResults.Add(new SttEngineResult(engine.Id, ckpt.Segments, ckpt.HasWordTimestamps));
                                    enginesUsed.Add(engine.Id);
                                }
                                Log($"[Worker] STT {engine.Id} on {ch} resumed from checkpoint: {ckpt.Segments.Count} segs");
                                if (engine.Id == "gemini_transcribe") { gemPct = 100; ReportSttProgress(); }
                                if (engine.IsLocal) { gipPct = 100; ReportSttProgress(); }
                                return;
                            }
                        }
                        catch { /* re-run engine if checkpoint corrupt */ }
                    }

                    try
                    {
                        List<TranscriptSegment> rawMergedSegs;
                        bool hasWordTs;

                        if (engine.IsLocal)
                        {
                            // Run synchronous CPU-bound ONNX decoding on thread pool so it NEVER blocks parallel cloud STT!
                            var result = await Task.Run(() => engine.TranscribeAsync(
                                new AudioInput(compWavPath, ch, compDurationMs, "audio/wav"),
                                new SttOptions(
                                    EnableDiarization: false,
                                    EnableWordTimestamps: false,
                                    CustomVocabulary: customVocab.Count > 0 ? customVocab : null,
                                    IsConfidential: job.IsConfidential),
                                CancellationToken.None));
                            rawMergedSegs = [.. result.Segments];
                            hasWordTs = result.HasWordTimestamps;
                            gipPct = 100;
                            ReportSttProgress();
                        }
                        else
                        {
                            // Workers AI Whisper proxy enforces <= 5 MB per request; use <= 150s slices for it only
                            var targetSlices = engine.Id == "workers_ai_whisper_turbo"
                                ? await BuildCloudSttSlicesAsync(null, compWavPath, timeMap, outDir, ch, maxSliceMs: 150_000, prefix: $"{ch}_w")
                                : cloudSlices;
                            var concurrency = engine.Id == "gemini_transcribe" ? 2 : 1;
                            var minSpacingMs = engine.Id == "gemini_transcribe" ? 2200 : 0;
                            (rawMergedSegs, hasWordTs) = await RunCloudSlicesWithCheckpointsAsync(
                                engine, targetSlices, outDir, ch, job.IsConfidential, customVocab, concurrency, minSpacingMs,
                                onSliceDone: (done, total) =>
                                {
                                    if (engine.Id == "gemini_transcribe" && total > 0)
                                    {
                                        gemPct = done * 100 / total;
                                        ReportSttProgress();
                                    }
                                });
                        }

                        if (rawMergedSegs.Count == 0)
                        {
                            Log($"[Worker] STT {engine.Id} on {ch}: 0 segs");
                            return;
                        }

                        var mappedSegments = rawMergedSegs.Select((seg, idx) => seg with
                        {
                            Seq = idx + 1,
                            StartMs = VadTimeMap.MapToOriginalMs(seg.StartMs, timeMap),
                            EndMs = VadTimeMap.MapToOriginalMs(seg.EndMs, timeMap),
                            Words = seg.Words?.Select(w => w with
                            {
                                StartMs = VadTimeMap.MapToOriginalMs(w.StartMs, timeMap),
                                EndMs = VadTimeMap.MapToOriginalMs(w.EndMs, timeMap)
                            }).ToList()
                        }).ToList();

                        await WriteAtomicTextAsync(engineCkptPath, JsonSerializer.Serialize(new SttEngineCheckpoint(engine.Id, hasWordTs, mappedSegments)));

                        lock (resultsLock)
                        {
                            engineResults.Add(new SttEngineResult(engine.Id, mappedSegments, hasWordTs));
                            enginesUsed.Add(engine.Id);
                        }

                        var minMs = mappedSegments.Min(s => s.StartMs);
                        var maxMs = mappedSegments.Max(s => s.EndMs);
                        var spkCount = mappedSegments.Select(s => s.SpeakerId).Distinct().Count();
                        Log($"[Worker] STT {engine.Id} on {ch}: {mappedSegments.Count} segs ({minMs}..{maxMs}ms, speakers={spkCount}, wordTs={hasWordTs})");

                        // Write interim preview transcript so Local-First web UI shows readable text immediately!
                        if (writePreviewOnFinish && mappedSegments.Count > 0)
                        {
                            try
                            {
                                var previewSpeakers = BuildSpeakers(mappedSegments);
                                var previewDoc = new TranscriptDocument(
                                    SchemaVersion: 2, MeetingId: job.MeetingId, DurationMs: job.DurationMs,
                                    SampleRate: AudioUtils.TargetSampleRate, MicActiveSpans: job.MicActiveSpans,
                                    Bookmarks: job.Bookmarks, EnginesUsed: [engine.Id], VadTimeMap: vadMaps,
                                    Speakers: previewSpeakers, Segments: mappedSegments);
                                await WriteAtomicTextAsync(Path.Combine(outDir, "transcript_preview.json"), JsonSerializer.Serialize(previewDoc));
                                segmentsCount = Math.Max(segmentsCount, mappedSegments.Count);
                                ReportSttProgress();
                            }
                            catch { /* non-fatal preview error */ }
                        }
                    }
                    catch (QuotaExceededException qex)
                    {
                        Log($"[Worker] {qex.EngineId} quota reached (429); continuing with remaining engines.");
                    }
                    catch (Exception ex)
                    {
                        Log($"[Worker] Engine {engine.Id} failed on {ch}: {ex.Message}");
                    }
                }

                var primaryTasks = new List<Task>();
                if (geminiEngine is not null) primaryTasks.Add(RunEngineAsync(geminiEngine, writePreviewOnFinish: true));
                if (localEngine is not null) primaryTasks.Add(RunEngineAsync(localEngine, writePreviewOnFinish: geminiEngine is null));
                if (primaryTasks.Count > 0) await Task.WhenAll(primaryTasks);

                foreach (var engine in otherCloudEngines)
                {
                    if (!job.IsConfidential && engine.Id == "workers_ai_whisper_turbo" && engineResults.Count >= 2)
                    {
                        Log($"[Worker] Skipping {engine.Id} on {ch} (already have {engineResults.Count} engines; conserving hosting Neurons).");
                        continue;
                    }
                    await RunEngineAsync(engine, writePreviewOnFinish: engineResults.Count == 0);
                }

                // Preserve deterministic engine order (local first, then cloud) for alignment consistency
                engineResults = engineResults
                    .OrderBy(r => eligible.FindIndex(e => e.Id == r.EngineId))
                    .ToList();

                if (engineResults.Count > 0)
                {
                    UpdateProgress("aligning", "Đang ghép và hiệu chỉnh bản ghi chép...", 76);
                    var (aligned, diffs) = TranscriptAligner.AlignBySegments(engineResults, ch, speechSpans);
                    if (diffs.Count > 0)
                    {
                        await ArbitrateDiffsAsync(aligned, diffs, router, job.IsConfidential, customVocab);
                    }

                    var distinctSysSpeakers = aligned.Select(s => s.SpeakerId).Distinct().Count();
                    if (ch == "system" && aligned.Count > 1 && compDurationMs >= 10_000 && compDurationMs <= 30 * 60_000 &&
                        (job.IsConfidential || distinctSysSpeakers <= 1) && localDiarizer.IsAvailable())
                    {
                        try
                        {
                            var rawTurns = await localDiarizer.DiarizeAsync(
                                new AudioInput(compWavPath, ch, compDurationMs, "audio/wav"), null, CancellationToken.None);
                            var mappedTurns = rawTurns.Select(t => t with
                            {
                                StartMs = VadTimeMap.MapToOriginalMs(t.StartMs, timeMap),
                                EndMs = VadTimeMap.MapToOriginalMs(t.EndMs, timeMap)
                            }).ToList();
                            if (mappedTurns.Count > 0)
                            {
                                ApplySpeakerTurns(aligned, mappedTurns);
                                Log($"[Worker] Local diarization on system: {mappedTurns.Select(t => t.SpeakerId).Distinct().Count()} speakers across {mappedTurns.Count} turns.");
                            }
                        }
                        catch (Exception ex)
                        {
                            Log($"[Worker] Local diarization skipped: {ex.Message}");
                        }
                    }

                    allSegments.AddRange(aligned);
                }
            }

            // 4. Lag-aware echo deduplication (external speaker bleed into mic)
            var deduped = EchoDeduplicator.RemoveMicEchoSegments(
                allSegments,
                sysPcm.Length > 0 ? sysPcm : null,
                micPcm.Length > 0 ? micPcm : null,
                AudioUtils.TargetSampleRate);

            var speakers = BuildSpeakers(deduped);
            transcriptDoc = new TranscriptDocument(
                SchemaVersion: 2,
                MeetingId: job.MeetingId,
                DurationMs: job.DurationMs,
                SampleRate: AudioUtils.TargetSampleRate,
                MicActiveSpans: job.MicActiveSpans,
                Bookmarks: job.Bookmarks,
                EnginesUsed: enginesUsed.Order().ToList(),
                VadTimeMap: vadMaps,
                Speakers: speakers,
                Segments: deduped);

            await WriteAtomicTextAsync(transcriptPath, JsonSerializer.Serialize(transcriptDoc));
            WriteAtomicText(transcriptSigPath, audioSig);
            segmentsCount = deduped.Count;
        }

        // Release large raw PCM buffers before analysis & upload
        sysPcm = [];
        micPcm = [];

        // 4a. Early push transcript segments to D1 so cloud web shows full transcript BEFORE analysis completes
        var segmentsSyncedFlag = Path.Combine(outDir, "segments_synced.flag");
        var segmentsAlreadySynced = sigMatches && File.Exists(segmentsSyncedFlag) &&
                                    File.ReadAllText(segmentsSyncedFlag).Trim() == $"{audioSig}:{transcriptDoc.Segments.Count}";
        if (!string.IsNullOrWhiteSpace(sessionToken) && remoteCreated && !segmentsAlreadySynced && transcriptDoc.Segments.Count > 0)
        {
            UpdateProgress("syncing_transcript", "Đang lưu bản ghi chép và chuẩn bị phân tích...", 80);
            try
            {
                await UploadSegmentsPaginatedAsync(http, cfg.CloudApiBaseUrl, sessionToken, job.MeetingId, transcriptDoc);
                WriteAtomicText(segmentsSyncedFlag, $"{audioSig}:{transcriptDoc.Segments.Count}");
                segmentsAlreadySynced = true;
                Log($"[Worker] Early D1 segments pushed ({transcriptDoc.Segments.Count} segs).");
            }
            catch (Exception ex)
            {
                Log($"[Worker] Early segments push deferred to final upload: {ex.Message}");
            }
        }

        // 4b. 3-stage meeting analysis (extract -> synthesize -> verify) with checkpoint resume
        JsonElement? analysis = null;
        string? analysisPath = Path.Combine(outDir, "analysis.json");
        var analysisSigPath = Path.Combine(outDir, "analysis.sig");
        if (sigMatches && File.Exists(analysisPath) && File.Exists(analysisSigPath) &&
            File.ReadAllText(analysisSigPath).Trim() == audioSig)
        {
            try
            {
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(analysisPath));
                analysis = doc.RootElement.Clone();
                hasAnalysis = true;
                Log("[Worker] Resumed analysis from checkpoint.");
            }
            catch { analysis = null; }
        }

        if (!analysis.HasValue && transcriptDoc.Segments.Count > 0)
        {
            UpdateProgress("analyzing", "Đang phân tích nội dung và việc cần làm...", 84);
            try
            {
                var speakerDict = transcriptDoc.Speakers.ToDictionary(s => s.Id, s => s.DisplayName);
                var preExtracted = liveCoversAllWavs
                    ? liveChunks.Where(c => !string.IsNullOrWhiteSpace(c.ExtractText)).Select(c => c.ExtractText!).ToList()
                    : [];
                if (preExtracted.Count > 0)
                {
                    Log($"[Worker] Synthesizing final analysis from {preExtracted.Count} pre-extracted 5-min chunks.");
                    analysis = await MeetingAnalyzer.SynthesizeAndVerifyFromExtractsAsync(
                        job, preExtracted, transcriptDoc.Segments, router, CancellationToken.None, customVocab);
                }
                else
                {
                    var hasHighContextLlm = llmEngines.Any(e => e.IsAvailable() && e.Id != "groq_gpt_oss_120b" && (!job.IsConfidential || e.AllowedForConfidential));
                    var analysisChunkWords = hasHighContextLlm ? 5500 : cfg.GroqMaxChunkViWords;
                    analysis = await MeetingAnalyzer.AnalyzeAsync(
                        job, transcriptDoc.Segments, speakerDict, router, analysisChunkWords, CancellationToken.None, customVocab);
                }
                if (analysis.HasValue)
                {
                    await WriteAtomicTextAsync(analysisPath, analysis.Value.GetRawText());
                    WriteAtomicText(analysisSigPath, audioSig);
                    hasAnalysis = true;
                }
            }
            catch (QuotaExceededException qex)
            {
                Log($"[Worker] Analysis deferred due to quota on {qex.EngineId}");
            }
            catch (Exception ex)
            {
                Log($"[Worker] Analysis skipped: {ex.Message}");
            }
        }
        if (!analysis.HasValue) analysisPath = null;

        Log($"[Worker] Completed local pipeline in {swTotal.Elapsed.TotalSeconds:F1}s: {transcriptDoc.Segments.Count} segments, analysis={(analysis.HasValue ? "yes" : "no")}, engines=[{string.Join(", ", transcriptDoc.EnginesUsed)}]");

        // 5. Final cloud sync (wait for early audio upload, upload remaining JSONs/segments, commit)
        if (earlyAudioUploadTask is not null)
        {
            await earlyAudioUploadTask;
        }

        var keepTempForRetry = anySpeechDetected && transcriptDoc.Segments.Count == 0;
        if (!string.IsNullOrWhiteSpace(sessionToken))
        {
            UpdateProgress("uploading", "Đang đồng bộ hoàn tất lên máy chủ...", 94);
            try
            {
                await UploadCompletedMeetingAsync(
                    http, cfg.CloudApiBaseUrl, sessionToken, job, transcriptDoc,
                    sysOpusPath, micOpusPath, transcriptPath, analysisPath, analysis,
                    remoteCreated, segmentsAlreadySynced,
                    uploadedAssets, uploadedAssetsLock, uploadedAssetsPath,
                    deleteTempAfterCommit: !keepTempForRetry);

                if (keepTempForRetry)
                {
                    UpdateProgress("retry_needed", "Chưa nhận diện được lời nói — đã giữ bản ghi trên máy.", 100, "stt_empty");
                    Log($"[Worker] All STT engines failed despite detected speech; uploaded audio safely and preserved local temp dir for retry.");
                    return 2;
                }
                Log($"[Worker] Uploaded & verified meeting {job.MeetingId} cleanly in {swTotal.Elapsed.TotalSeconds:F1}s total.");
            }
            catch (Exception ex)
            {
                UpdateProgress("retry_needed", "Đã lưu an toàn trên máy — sẽ tự đồng bộ lại.", 95, ex.Message);
                Log($"[Worker] Upload failed for {job.MeetingId}: {ex.Message}");
                return 1;
            }
        }
        else
        {
            UpdateProgress("local_only", "Đã lưu xong trên máy tính này.", 100);
            Log("[Worker] No cloud session token configured yet; outputs kept in " + outDir);
        }

        return 0;
    }

    private static (string Channel, int ChunkIndex, long StartMs) ParseWavChunkName(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var parts = stem.Split('_');
        var ch = parts.Length > 0 && parts[0].Equals("mic", StringComparison.OrdinalIgnoreCase) ? "mic" : "system";
        var idx = parts.Length >= 2 && int.TryParse(parts[1], out var pIdx) ? pIdx : 1;
        var startMs = parts.Length >= 3 && long.TryParse(parts[^1], out var pMs) ? pMs : 0L;
        return (ch, idx, startMs);
    }

    private static List<SpeakerInfo> BuildSpeakers(List<TranscriptSegment> segs)
    {
        var speakerIndex = 0;
        return segs
            .Select(s => s.SpeakerId)
            .Distinct()
            .OrderBy(id => id == "ME" ? 0 : 1)
            .ThenBy(id => id, StringComparer.Ordinal)
            .Select(id => id == "ME"
                ? new SpeakerInfo(id, "Tôi", IsMe: true)
                : new SpeakerInfo(id, $"Người {++speakerIndex}", IsMe: false))
            .ToList();
    }

    private static Dictionary<string, UploadedAssetRecord> LoadUploadedAssets(string path, bool sigMatches)
    {
        if (!sigMatches || !File.Exists(path)) return new Dictionary<string, UploadedAssetRecord>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, UploadedAssetRecord>>(File.ReadAllText(path));
            return dict is not null
                ? new Dictionary<string, UploadedAssetRecord>(dict, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, UploadedAssetRecord>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, UploadedAssetRecord>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static bool HasUploadedAsset(Dictionary<string, UploadedAssetRecord> map, object sync, string kind)
    {
        lock (sync) return map.ContainsKey(kind);
    }

    private static void SaveUploadedAsset(Dictionary<string, UploadedAssetRecord> map, object sync, string path, UploadedAssetRecord rec)
    {
        lock (sync)
        {
            map[rec.Kind] = rec;
            try { WriteAtomicText(path, JsonSerializer.Serialize(map)); } catch { }
        }
    }

    private static async Task RunLiveWatchLoopAsync(
        string jobPath,
        MeetingJob initialJob,
        string outDir,
        string progressPath,
        HttpClient http,
        WindowsCredentialStore secrets,
        LimitsConfig cfg)
    {
        var sessionToken = secrets.Get("CLOUD_SESSION_TOKEN");
        var remoteCreated = false;
        var customVocab = !string.IsNullOrWhiteSpace(sessionToken)
            ? await FetchCustomVocabularyAsync(http, cfg.CloudApiBaseUrl, sessionToken)
            : [];

        ISttEngine liveStt = new GeminiTranscribeEngine(http, secrets, cfg);
        if (!liveStt.IsAvailable())
        {
            var groqStt = new GroqWhisperEngine(http, secrets, cfg);
            if (groqStt.IsAvailable())
            {
                liveStt = groqStt;
            }
            else
            {
                Log("[Live] No personal Gemini/Groq key saved; deferring STT until recording stops (will run local Gipformer + Workers AI).");
                var stopFlag = Path.Combine(outDir, "recording_stopped.flag");
                while (!File.Exists(stopFlag)) await Task.Delay(1500);
                return;
            }
        }

        var llmEngines = new List<ILlmEngine>
        {
            new GeminiLlmEngine(http, secrets, cfg, cfg.GeminiLlmFallback, "gemini_flash_lite"),
            new GeminiLlmEngine(http, secrets, cfg, cfg.GeminiLlmPrimary, "gemini_primary"),
            new GroqLlmEngine(http, secrets, cfg),
            new WorkersAiLlmEngine(http, secrets, cfg)
        };
        var router = new ProviderRouter([liveStt], llmEngines, log: Log, llmCallTimeout: TimeSpan.FromSeconds(45));

        void WriteLiveProgress(int chunkCount, int segCount, bool hasSys, bool hasMic)
        {
            var info = new LocalProgressInfo(
                MeetingId: initialJob.MeetingId,
                Stage: "live_processing",
                Label: $"Đang ghi & phân tích cuốn chiếu ({chunkCount} đoạn, {segCount} câu)...",
                Percent: Math.Min(72, 10 + chunkCount * 4),
                UpdatedAt: DateTimeOffset.UtcNow.ToString("O"),
                HasSystemAudio: hasSys,
                HasMicAudio: hasMic,
                SegmentsCount: segCount,
                HasAnalysis: false,
                CloudAudioUploaded: false,
                Error: null);
            try { WriteAtomicText(progressPath, JsonSerializer.Serialize(info)); } catch { }
        }

        async Task<bool> SyncChunkToCloudAsync(LiveChunkResult chunk, IReadOnlyList<SpeakerInfo> speakers)
        {
            if (string.IsNullOrWhiteSpace(sessionToken)) return false;
            if (!remoteCreated)
            {
                try
                {
                    await EnsureRemoteMeetingCreatedAsync(http, cfg.CloudApiBaseUrl, sessionToken, initialJob);
                    remoteCreated = true;
                }
                catch { return false; }
            }
            var apiRoot = cfg.CloudApiBaseUrl.TrimEnd('/');
            var omitNulls = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
            var speakerPayload = speakers.Select(s => new { label_raw = s.Id, display_name = s.DisplayName, is_me = s.IsMe }).ToArray();
            var lightSegs = chunk.Segments.Select(s => s with { Words = null }).ToList();
            for (var off = 0; off < lightSegs.Count; off += 200)
            {
                var batch = lightSegs.Skip(off).Take(200).ToList();
                var segJson = JsonSerializer.Serialize(new
                {
                    replace = false,
                    speakers = off == 0 ? speakerPayload : null,
                    segments = batch
                }, omitNulls);
                await SendWithRetryAsync(http, () =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, $"{apiRoot}/api/meetings/{initialJob.MeetingId}/segments");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken);
                    req.Content = new StringContent(segJson, Encoding.UTF8, "application/json");
                    return req;
                }, $"LIVE POST segments[{off}..{off + batch.Count}]");
            }
            return true;
        }

        var pipeline = new LiveChunkPipeline(
            initialJob, outDir, liveStt, router, customVocab,
            SyncChunkToCloudAsync, WriteLiveProgress, Log);
        pipeline.Start();

        var readyListPath = Path.Combine(outDir, "live_chunks_ready.jsonl");
        var stoppedFlagPath = Path.Combine(outDir, "recording_stopped.flag");
        var processedLines = 0;

        Log($"[Live] Watching 5-min closed chunks for {initialJob.MeetingId}...");
        while (true)
        {
            if (File.Exists(readyListPath))
            {
                string[] lines;
                try { lines = File.ReadAllLines(readyListPath, Encoding.UTF8); }
                catch { lines = []; }
                for (var i = processedLines; i < lines.Length; i++)
                {
                    processedLines = i + 1;
                    if (string.IsNullOrWhiteSpace(lines[i])) continue;
                    try
                    {
                        var sig = JsonSerializer.Deserialize<LiveChunkSignal>(lines[i]);
                        if (sig is not null) pipeline.EnqueueChunk(sig);
                    }
                    catch { /* ignore partial line */ }
                }
            }

            if (File.Exists(stoppedFlagPath))
            {
                // One final read pass to catch the last chunk line flushed right before flag creation
                if (File.Exists(readyListPath))
                {
                    try
                    {
                        var lines = File.ReadAllLines(readyListPath, Encoding.UTF8);
                        for (var i = processedLines; i < lines.Length; i++)
                        {
                            processedLines = i + 1;
                            if (string.IsNullOrWhiteSpace(lines[i])) continue;
                            var sig = JsonSerializer.Deserialize<LiveChunkSignal>(lines[i]);
                            if (sig is not null) pipeline.EnqueueChunk(sig);
                        }
                    }
                    catch { }
                }
                break;
            }

            await Task.Delay(1500);
        }

        Log($"[Live] Recording stopped; draining remaining live chunks for {initialJob.MeetingId}...");
        await pipeline.CompleteAndDrainAsync();
        Log($"[Live] Drained {pipeline.GetSnapshot().Count} chunk(s); proceeding to final synthesis & sync.");
    }

    private sealed record CloudSliceCheckpoint(bool HasWordTimestamps, List<TranscriptSegment> Segments);

    private static async Task<(List<TranscriptSegment> Segments, bool HasWordTs)> RunCloudSlicesWithCheckpointsAsync(
        ISttEngine engine,
        List<CloudAudioSlice> cloudSlices,
        string outDir,
        string ch,
        bool isConfidential,
        List<string> customVocab,
        int maxConcurrency,
        int minSpacingMs,
        Action<int, int>? onSliceDone)
    {
        var sliceResults = new ConcurrentDictionary<int, CloudSliceCheckpoint>();
        var sliceFailures = 0;
        var completedCount = 0;
        var authAbort = false;
        var rpmRetriesUsed = 0;
        QuotaExceededException? quotaHit = null;
        var pacingLock = new SemaphoreSlim(1, 1);
        var lastLaunchUtc = DateTimeOffset.MinValue;

        using var sem = new SemaphoreSlim(Math.Max(1, maxConcurrency));
        var tasks = new List<Task>(cloudSlices.Count);

        foreach (var slice in cloudSlices)
        {
            await sem.WaitAsync();
            if (authAbort || quotaHit is not null)
            {
                sem.Release();
                break;
            }

            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    if (authAbort || quotaHit is not null) return;

                    var ckptFile = Path.Combine(outDir, $"stt_{ch}_{engine.Id}_s{slice.Index:D3}.json");
                    if (File.Exists(ckptFile))
                    {
                        try
                        {
                            var loaded = JsonSerializer.Deserialize<CloudSliceCheckpoint>(await File.ReadAllTextAsync(ckptFile));
                            if (loaded is not null)
                            {
                                sliceResults[slice.Index] = loaded;
                                var d = Interlocked.Increment(ref completedCount);
                                onSliceDone?.Invoke(d, cloudSlices.Count);
                                return;
                            }
                        }
                        catch { /* re-run corrupted slice checkpoint */ }
                    }

                    // Gentle RPM spacing (e.g. >= 2.2s for Gemini Transcribe) to stay well under 30 RPM burst limits
                    if (minSpacingMs > 0)
                    {
                        await pacingLock.WaitAsync();
                        try
                        {
                            var since = (DateTimeOffset.UtcNow - lastLaunchUtc).TotalMilliseconds;
                            if (since < minSpacingMs) await Task.Delay((int)(minSpacingMs - since));
                            lastLaunchUtc = DateTimeOffset.UtcNow;
                        }
                        finally { pacingLock.Release(); }
                    }

                    SttEngineResult sliceRes;
                    while (true)
                    {
                        try
                        {
                            sliceRes = await engine.TranscribeAsync(
                                new AudioInput(slice.Path, ch, slice.DurationMs, slice.MimeType),
                                new SttOptions(
                                    EnableDiarization: ch == "system" && engine.Id == "gemini_transcribe",
                                    EnableWordTimestamps: engine.Id == "gemini_transcribe",
                                    CustomVocabulary: customVocab.Count > 0 ? customVocab : null,
                                    IsConfidential: isConfidential),
                                CancellationToken.None);
                            break;
                        }
                        catch (QuotaExceededException qex) when (engine.Id == "gemini_transcribe" && Interlocked.Increment(ref rpmRetriesUsed) <= 2)
                        {
                            var waitSec = (int)Math.Clamp(qex.RetryAfter?.TotalSeconds ?? 62, 15, 70);
                            Log($"[Worker] {engine.Id} hit 429 on slice {slice.Index + 1}/{cloudSlices.Count}; pausing {waitSec}s for RPM window reset...");
                            await Task.Delay(TimeSpan.FromSeconds(waitSec));
                        }
                    }

                    var shifted = sliceRes.Segments.Select(seg => seg with
                    {
                        StartMs = seg.StartMs + slice.CompStartMs,
                        EndMs = seg.EndMs + slice.CompStartMs,
                        Words = seg.Words?.Select(w => w with
                        {
                            StartMs = w.StartMs + slice.CompStartMs,
                            EndMs = w.EndMs + slice.CompStartMs
                        }).ToList()
                    }).ToList();

                    var ckpt = new CloudSliceCheckpoint(sliceRes.HasWordTimestamps, shifted);
                    sliceResults[slice.Index] = ckpt;
                    try { await WriteAtomicTextAsync(ckptFile, JsonSerializer.Serialize(ckpt)); } catch { }
                    var done = Interlocked.Increment(ref completedCount);
                    onSliceDone?.Invoke(done, cloudSlices.Count);
                }
                catch (QuotaExceededException qex)
                {
                    quotaHit = qex;
                }
                catch (Exception sex)
                {
                    var fails = Interlocked.Increment(ref sliceFailures);
                    Log($"[Worker] Engine {engine.Id} slice {slice.Index + 1}/{cloudSlices.Count} on {ch} failed: {sex.Message}");
                    if (sex.Message.Contains("HTTP 401") || sex.Message.Contains("HTTP 403") ||
                        (fails >= 2 && sliceResults.IsEmpty))
                    {
                        authAbort = true;
                    }
                }
                finally
                {
                    sem.Release();
                }
            }));
        }

        await Task.WhenAll(tasks);

        if (quotaHit is not null && sliceResults.IsEmpty)
        {
            throw quotaHit;
        }
        if (quotaHit is not null)
        {
            Log($"[Worker] {engine.Id} hit 429 after {sliceResults.Count}/{cloudSlices.Count} slices; preserving completed slices.");
        }

        var merged = new List<TranscriptSegment>();
        var hasWordTs = false;
        var seq = 1;
        foreach (var slice in cloudSlices.OrderBy(s => s.Index))
        {
            if (!sliceResults.TryGetValue(slice.Index, out var res)) continue;
            if (res.HasWordTimestamps) hasWordTs = true;
            foreach (var seg in res.Segments) merged.Add(seg with { Seq = seq++ });
        }
        return (merged, hasWordTs);
    }

    private sealed record CloudAudioSlice(int Index, string Path, string MimeType, long CompStartMs, long DurationMs);

    private static async Task<List<CloudAudioSlice>> BuildCloudSttSlicesAsync(
        short[]? compressed,
        string compWavPath,
        List<VadMapEntry> timeMap,
        string outDir,
        string channel,
        long maxSliceMs,
        string? prefix = null)
    {
        var filePrefix = prefix ?? $"{channel}_c";
        var ranges = new List<(long StartMs, long EndMs)>();
        var groups = VadTimeMap.GroupIntoChunks(timeMap, maxSliceMs);
        foreach (var g in groups)
        {
            var gStart = g[0].CompStartMs;
            var gEnd = g[^1].CompEndMs;
            for (var cursor = gStart; cursor < gEnd; cursor += maxSliceMs)
            {
                ranges.Add((cursor, Math.Min(gEnd, cursor + maxSliceMs)));
            }
        }

        // Lazy load compressed PCM only if at least one slice file is missing on resume
        short[]? pcm = compressed;
        var slices = new List<CloudAudioSlice>(ranges.Count);
        for (var i = 0; i < ranges.Count; i++)
        {
            var (sMs, eMs) = ranges[i];
            var wavPath = Path.Combine(outDir, $"{filePrefix}{i:D3}.wav");
            var flacPath = Path.ChangeExtension(wavPath, ".flac");
            if (File.Exists(flacPath) && new FileInfo(flacPath).Length > 0)
            {
                slices.Add(new CloudAudioSlice(i, flacPath, "audio/flac", sMs, Math.Max(1, eMs - sMs)));
                continue;
            }
            if (!File.Exists(wavPath) || new FileInfo(wavPath).Length <= 44)
            {
                pcm ??= AudioUtils.ReadWavPcm16Mono(compWavPath);
                var sIdx = (int)Math.Clamp(sMs * AudioUtils.TargetSampleRate / 1000L, 0, pcm.Length);
                var eIdx = (int)Math.Clamp(eMs * AudioUtils.TargetSampleRate / 1000L, sIdx, pcm.Length);
                var len = eIdx - sIdx;
                if (len <= 0) continue;
                var pcmSlice = new short[len];
                Array.Copy(pcm, sIdx, pcmSlice, 0, len);
                AudioUtils.WriteWavPcm16Mono(wavPath, pcmSlice);
            }
            var (path, mime) = await AudioUtils.ConvertToFlacIfAvailableAsync(wavPath);
            slices.Add(new CloudAudioSlice(i, path, mime, sMs, Math.Max(1, eMs - sMs)));
        }
        return slices;
    }

    private static async Task EnsureRemoteMeetingCreatedAsync(
        HttpClient http,
        string baseUrl,
        string token,
        MeetingJob job)
    {
        var apiRoot = baseUrl.TrimEnd('/');
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{apiRoot}/api/meetings");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = new StringContent(JsonSerializer.Serialize(new
        {
            id = job.MeetingId,
            title = job.Title,
            meeting_date = job.MeetingDateIso,
            started_at = job.StartedAtUtc,
            duration_ms = job.DurationMs,
            meeting_type = job.MeetingType,
            is_confidential = job.IsConfidential,
            consent_confirmed_at = job.ConsentConfirmedAtUtc,
            consent_channel = job.ConsentChannel,
            mic_enabled_any = job.MicEnabledAny,
            audio_format = "ogg_opus"
        }), Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req);
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 409)
        {
            throw new HttpRequestException($"Create meeting failed: {resp.StatusCode}");
        }
    }

    private static async Task<List<string>> FetchCustomVocabularyAsync(HttpClient http, string baseUrl, string token)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl.TrimEnd('/')}/api/dictionary");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await http.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return [];
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return [];
            var list = new List<string>();
            foreach (var it in items.EnumerateArray())
            {
                var term = it.TryGetProperty("term", out var t) ? t.GetString()?.Trim() : null;
                if (!string.IsNullOrWhiteSpace(term)) list.Add(term);
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    private static void ApplySpeakerTurns(List<TranscriptSegment> segments, IReadOnlyList<SpeakerTurn> turns)
    {
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            string? bestSpk = null;
            long bestOverlap = 0;
            foreach (var t in turns)
            {
                var ov = Math.Min(seg.EndMs, t.EndMs) - Math.Max(seg.StartMs, t.StartMs);
                if (ov > bestOverlap)
                {
                    bestOverlap = ov;
                    bestSpk = t.SpeakerId;
                }
            }
            if (!string.IsNullOrEmpty(bestSpk))
            {
                segments[i] = seg with { SpeakerId = bestSpk };
            }
        }
    }

    private static async Task ArbitrateDiffsAsync(
        List<TranscriptSegment> aligned,
        List<DiffWindow> diffs,
        ProviderRouter router,
        bool isConfidential,
        IReadOnlyList<string>? customVocab = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Chọn ĐÚNG 1 phương án nghe hợp ngữ cảnh nhất cho mỗi mục (ưu tiên chữ hoa/thường và dấu câu tự nhiên khi nội dung tương đương). KHÔNG tự thêm/bớt từ ngoài phương án. Trả về JSON array dạng [{\"index\":0,\"choice\":\"...\"}].");
        if (customVocab is { Count: > 0 })
        {
            sb.AppendLine($"Từ điển tên riêng/thuật ngữ người dùng: {string.Join(", ", customVocab.Take(120))}");
        }
        foreach (var d in diffs.Take(40))
        {
            sb.AppendLine(JsonSerializer.Serialize(new
            {
                index = d.Index,
                left = d.LeftContext,
                right = d.RightContext,
                candidates = d.Candidates
            }));
        }

        try
        {
            var resp = await router.CompleteWithFallbackAsync(
                new LlmRequest("verify", [new LlmMessage("user", sb.ToString())], MaxTokens: 1500, ExpectJson: true, IsConfidential: isConfidential),
                CancellationToken.None);

            using var doc = JsonDocument.Parse(resp.Text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var idx = item.GetProperty("index").GetInt32();
                var choice = item.GetProperty("choice").GetString();
                var win = diffs.FirstOrDefault(x => x.Index == idx);
                if (win is null || idx < 0 || idx >= aligned.Count) continue;

                var (chosen, uncertain) = TranscriptAligner.ValidateArbiterChoice(choice, win.Candidates);
                aligned[idx] = aligned[idx] with { Text = chosen, IsUncertain = uncertain };
            }
        }
        catch (Exception ex)
        {
            Log($"[Worker] Arbitration skipped: {ex.Message}");
        }
    }

    private sealed record MultipartState(
        string UploadId,
        string ReservationId,
        string R2Key,
        string Sha256,
        int PartSizeBytes,
        Dictionary<int, string> CompletedParts);

    private static async Task<UploadedAssetRecord> UploadSingleAssetAsync(
        HttpClient http,
        string baseUrl,
        string token,
        string meetingId,
        string kind,
        string path,
        string mime,
        string ext,
        bool commitNow)
    {
        var fileLen = new FileInfo(path).Length;
        // Files > 5 MB use resumable R2 Multipart Upload (3 concurrent 5 MB parts over IPv4)
        // so 20-150 MB 1-3h recordings never hit single-stream *.workers.dev timeouts.
        if (fileLen > 5 * 1024 * 1024)
        {
            return await UploadAssetMultipartAsync(http, baseUrl, token, meetingId, kind, path, mime, ext, commitNow);
        }

        var apiRoot = baseUrl.TrimEnd('/');
        var sha = await AudioUtils.ComputeSha256HexAsync(path);
        var url = $"{apiRoot}/api/meetings/{meetingId}/assets/{kind}?ext={ext}" + (commitNow ? "&commit=1" : "");
        var swPut = Stopwatch.StartNew();
        var body = await SendWithRetryAsync(http, () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Put, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var stream = File.OpenRead(path);
            var content = new StreamContent(stream);
            content.Headers.ContentType = new MediaTypeHeaderValue(mime);
            content.Headers.ContentLength = stream.Length;
            content.Headers.Add("X-Content-SHA256", sha);
            req.Content = content;
            return req;
        }, $"PUT {kind}", timeoutSeconds: 180);
        Log($"[Worker] PUT {kind} ok ({fileLen}B in {swPut.Elapsed.TotalSeconds:F1}s)");

        using var doc = JsonDocument.Parse(body);
        var reservationId = doc.RootElement.GetProperty("reservation_id").GetString()!;
        var r2Key = doc.RootElement.GetProperty("r2_key").GetString()!;
        var sizeBytes = doc.RootElement.TryGetProperty("size_bytes", out var sb) ? sb.GetInt64() : fileLen;
        return new UploadedAssetRecord(reservationId, kind, r2Key, mime, sha, sizeBytes);
    }

    private static async Task<UploadedAssetRecord> UploadAssetMultipartAsync(
        HttpClient http,
        string baseUrl,
        string token,
        string meetingId,
        string kind,
        string path,
        string mime,
        string ext,
        bool commitNow)
    {
        var apiRoot = baseUrl.TrimEnd('/');
        var fileLen = new FileInfo(path).Length;
        var sha = await AudioUtils.ComputeSha256HexAsync(path);
        var ckptPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $"mpu_{kind}.json");
        var swMpu = Stopwatch.StartNew();

        MultipartState? state = null;
        if (File.Exists(ckptPath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<MultipartState>(await File.ReadAllTextAsync(ckptPath));
                if (loaded is not null && string.Equals(loaded.Sha256, sha, StringComparison.OrdinalIgnoreCase))
                    state = loaded;
            }
            catch { state = null; }
        }

        if (state is null)
        {
            var startJson = JsonSerializer.Serialize(new { total_bytes = fileLen, content_type = mime, ext });
            var startBody = await SendWithRetryAsync(http, () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, $"{apiRoot}/api/meetings/{meetingId}/assets/{kind}/multipart/start");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Content = new StringContent(startJson, Encoding.UTF8, "application/json");
                return req;
            }, $"MPU start {kind}", timeoutSeconds: 30);

            using var sdoc = JsonDocument.Parse(startBody);
            state = new MultipartState(
                UploadId: sdoc.RootElement.GetProperty("upload_id").GetString()!,
                ReservationId: sdoc.RootElement.GetProperty("reservation_id").GetString()!,
                R2Key: sdoc.RootElement.GetProperty("r2_key").GetString()!,
                Sha256: sha,
                PartSizeBytes: sdoc.RootElement.TryGetProperty("part_size_bytes", out var ps) ? ps.GetInt32() : 5 * 1024 * 1024,
                CompletedParts: new Dictionary<int, string>());
            await WriteAtomicTextAsync(ckptPath, JsonSerializer.Serialize(state));
        }

        var partSize = Math.Max(5 * 1024 * 1024, state.PartSizeBytes);
        var totalParts = (int)Math.Ceiling(fileLen / (double)partSize);
        var stateLock = new object();
        using var sem = new SemaphoreSlim(3); // 3 parallel IPv4 parts (~150-190 KB/s aggregate)

        var partTasks = new List<Task>(totalParts);
        for (var partNum = 1; partNum <= totalParts; partNum++)
        {
            lock (stateLock)
            {
                if (state.CompletedParts.ContainsKey(partNum)) continue;
            }
            var pNum = partNum;
            var offset = (long)(pNum - 1) * partSize;
            var len = (int)Math.Min(partSize, fileLen - offset);

            partTasks.Add(Task.Run(async () =>
            {
                await sem.WaitAsync();
                try
                {
                    var buf = new byte[len];
                    await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
                    {
                        fs.Seek(offset, SeekOrigin.Begin);
                        var readTotal = 0;
                        while (readTotal < len)
                        {
                            var n = await fs.ReadAsync(buf.AsMemory(readTotal, len - readTotal));
                            if (n <= 0) break;
                            readTotal += n;
                        }
                    }

                    var partUrl = $"{apiRoot}/api/meetings/{meetingId}/assets/{kind}/multipart/{Uri.EscapeDataString(state.UploadId)}/part/{pNum}?reservation_id={Uri.EscapeDataString(state.ReservationId)}";
                    var pBody = await SendWithRetryAsync(http, () =>
                    {
                        var req = new HttpRequestMessage(HttpMethod.Put, partUrl);
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        var content = new ByteArrayContent(buf);
                        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                        req.Content = content;
                        return req;
                    }, $"MPU {kind} part {pNum}/{totalParts}", timeoutSeconds: 180);

                    using var pdoc = JsonDocument.Parse(pBody);
                    var etag = pdoc.RootElement.GetProperty("etag").GetString()!;
                    lock (stateLock)
                    {
                        state.CompletedParts[pNum] = etag;
                        try { WriteAtomicText(ckptPath, JsonSerializer.Serialize(state)); } catch { }
                    }
                }
                finally
                {
                    sem.Release();
                }
            }));
        }

        await Task.WhenAll(partTasks);

        var completePayload = JsonSerializer.Serialize(new
        {
            reservation_id = state.ReservationId,
            parts = state.CompletedParts.OrderBy(kv => kv.Key).Select(kv => new { part_number = kv.Key, etag = kv.Value }).ToArray(),
            sha256 = sha,
            content_type = mime,
            commit = commitNow
        });
        var completeBody = await SendWithRetryAsync(http, () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"{apiRoot}/api/meetings/{meetingId}/assets/{kind}/multipart/{Uri.EscapeDataString(state.UploadId)}/complete");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(completePayload, Encoding.UTF8, "application/json");
            return req;
        }, $"MPU complete {kind}", timeoutSeconds: 60);

        if (File.Exists(ckptPath)) { try { File.Delete(ckptPath); } catch { } }
        Log($"[Worker] MPU {kind} ok ({fileLen}B in {totalParts} parts, {swMpu.Elapsed.TotalSeconds:F1}s, {(fileLen / 1024.0 / Math.Max(0.1, swMpu.Elapsed.TotalSeconds)):F1} KB/s)");

        using var cdoc = JsonDocument.Parse(completeBody);
        var sizeBytes = cdoc.RootElement.TryGetProperty("size_bytes", out var sb) ? sb.GetInt64() : fileLen;
        return new UploadedAssetRecord(state.ReservationId, kind, state.R2Key, mime, sha, sizeBytes);
    }

    private static async Task UploadSegmentsPaginatedAsync(
        HttpClient http,
        string baseUrl,
        string token,
        string meetingId,
        TranscriptDocument transcript)
    {
        var apiRoot = baseUrl.TrimEnd('/');
        var omitNulls = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
        var speakerPayload = transcript.Speakers.Select(s => new { label_raw = s.Id, display_name = s.DisplayName, is_me = s.IsMe }).ToArray();
        const int segBatchSize = 200;
        var lightSegs = transcript.Segments.Select(s => s with { Words = null }).ToList();
        for (var offset = 0; offset < lightSegs.Count; offset += segBatchSize)
        {
            var batch = lightSegs.Skip(offset).Take(segBatchSize).ToList();
            var isFirst = offset == 0;
            var segJson = JsonSerializer.Serialize(new
            {
                replace = isFirst,
                speakers = isFirst ? speakerPayload : null,
                segments = batch
            }, omitNulls);
            await SendWithRetryAsync(http, () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, $"{apiRoot}/api/meetings/{meetingId}/segments");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Content = new StringContent(segJson, Encoding.UTF8, "application/json");
                return req;
            }, $"POST segments[{offset}..{offset + batch.Count}]");
        }
    }

    private static async Task UploadCompletedMeetingAsync(
        HttpClient http,
        string baseUrl,
        string token,
        MeetingJob job,
        TranscriptDocument transcript,
        string? sysOpusPath,
        string? micOpusPath,
        string transcriptPath,
        string? analysisPath,
        JsonElement? analysis,
        bool alreadyCreated,
        bool segmentsAlreadySynced,
        Dictionary<string, UploadedAssetRecord> uploadedAssets,
        object uploadedAssetsLock,
        string uploadedAssetsPath,
        bool deleteTempAfterCommit = true)
    {
        var apiRoot = baseUrl.TrimEnd('/');

        if (!alreadyCreated)
        {
            await EnsureRemoteMeetingCreatedAsync(http, baseUrl, token, job);
        }

        var assetsToCommit = new List<object>();
        var uploads = new List<(string Kind, string Path, string Mime, string Ext)>
        {
            ("transcript_json", transcriptPath, "application/json", "json")
        };
        if (analysisPath is not null) uploads.Add(("analysis_json", analysisPath, "application/json", "json"));
        if (sysOpusPath is not null) uploads.Add(("audio_system", sysOpusPath, "audio/ogg", "opus"));
        if (micOpusPath is not null) uploads.Add(("audio_mic", micOpusPath, "audio/ogg", "opus"));

        foreach (var (kind, path, mime, ext) in uploads)
        {
            var localSha = await AudioUtils.ComputeSha256HexAsync(path);
            UploadedAssetRecord? existing = null;
            lock (uploadedAssetsLock)
            {
                if (uploadedAssets.TryGetValue(kind, out var cached) &&
                    string.Equals(cached.Sha256, localSha, StringComparison.OrdinalIgnoreCase))
                {
                    existing = cached;
                }
            }

            var rec = existing ?? await UploadSingleAssetAsync(http, baseUrl, token, job.MeetingId, kind, path, mime, ext, commitNow: false);
            if (existing is null) SaveUploadedAsset(uploadedAssets, uploadedAssetsLock, uploadedAssetsPath, rec);

            assetsToCommit.Add(new
            {
                reservation_id = rec.ReservationId,
                kind = rec.Kind,
                r2_key = rec.R2Key,
                content_type = rec.ContentType,
                sha256 = rec.Sha256
            });
        }

        if (!segmentsAlreadySynced && transcript.Segments.Count > 0)
        {
            await UploadSegmentsPaginatedAsync(http, baseUrl, token, job.MeetingId, transcript);
        }

        var omitNulls = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
        var speakerPayload = transcript.Speakers.Select(s => new { label_raw = s.Id, display_name = s.DisplayName, is_me = s.IsMe }).ToArray();
        var completeJson = JsonSerializer.Serialize(new
        {
            duration_ms = job.DurationMs,
            assets = assetsToCommit,
            speakers = transcript.Segments.Count == 0 ? speakerPayload : null,
            analysis = analysis
        }, omitNulls);
        await SendWithRetryAsync(http, () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"{apiRoot}/api/meetings/{job.MeetingId}/complete");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(completeJson, Encoding.UTF8, "application/json");
            return req;
        }, "POST complete");

        // Only delete local temp folder AFTER server confirmed upload + size/SHA-256 commit (and STT succeeded)!
        if (deleteTempAfterCommit)
        {
            Directory.Delete(job.WorkDir, recursive: true);
            Console.WriteLine($"[Worker] Uploaded, verified, and cleaned up temp dir for {job.MeetingId}");
        }
    }

    private static async Task<string> SendWithRetryAsync(HttpClient http, Func<HttpRequestMessage> buildReq, string label, int timeoutSeconds = 45)
    {
        Exception? lastErr = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            using var req = buildReq();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                using var resp = await http.SendAsync(req, cts.Token);
                var body = await resp.Content.ReadAsStringAsync(cts.Token);
                if (resp.IsSuccessStatusCode) return body;
                var code = (int)resp.StatusCode;
                if ((code == 429 || code >= 500) && attempt < 3)
                {
                    var delayMs = (int)(Math.Pow(2, attempt) * 1000 + Random.Shared.Next(250, 900));
                    Log($"[Worker] {label} HTTP {code} (attempt {attempt}/3), retrying in {delayMs}ms...");
                    await Task.Delay(delayMs);
                    continue;
                }
                throw new HttpRequestException($"{label} failed HTTP {code}: {body}");
            }
            catch (HttpRequestException ex) when (attempt < 3 && !ex.Message.Contains("HTTP 4"))
            {
                lastErr = ex;
                var delayMs = (int)(Math.Pow(2, attempt) * 1000 + Random.Shared.Next(250, 900));
                Log($"[Worker] {label} network error (attempt {attempt}/3), retrying in {delayMs}ms: {ex.Message}");
                await Task.Delay(delayMs);
            }
            catch (TaskCanceledException ex) when (attempt < 3)
            {
                lastErr = ex;
                var delayMs = (int)(Math.Pow(2, attempt) * 1000 + Random.Shared.Next(250, 900));
                Log($"[Worker] {label} timeout after {timeoutSeconds}s (attempt {attempt}/3), retrying in {delayMs}ms...");
                await Task.Delay(delayMs);
            }
        }
        throw lastErr ?? new HttpRequestException($"{label} failed after retries.");
    }
}
