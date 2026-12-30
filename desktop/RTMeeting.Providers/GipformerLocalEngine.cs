using System.Text.Json;
using RTMeeting.Core;
using SherpaOnnx;

namespace RTMeeting.Providers;

/// <summary>
/// Local offline Vietnamese ASR (Gipformer 1.5 68M Zipformer Transducer, CC BY-NC 4.0)
/// and local speaker diarization (pyannote segmentation 3.0 + 3D-Speaker CAM++ embedding).
/// Designed to run inside RTMeeting.Worker.exe so native ONNX memory is 100% reclaimed on exit.
/// </summary>
public sealed class GipformerLocalEngine : ISttEngine
{
    private readonly string _modelDir;
    private readonly int _threads;
    private readonly bool _enabled;
    private readonly Action<int, int>? _onWindowProgress;

    public string Id => "gipformer_1_5";
    public bool IsLocal => true;
    public bool AllowedForConfidential => true;

    public GipformerLocalEngine(string modelDir, int numThreads = 2, Action<int, int>? onWindowProgress = null, bool enabled = true)
    {
        _modelDir = modelDir;
        _threads = Math.Clamp(numThreads, 1, 2); // Enforce max 2 CPU threads budget
        _onWindowProgress = onWindowProgress;
        _enabled = enabled;
    }

    public bool IsAvailable() =>
        _enabled &&
        File.Exists(Path.Combine(_modelDir, "encoder.onnx")) &&
        File.Exists(Path.Combine(_modelDir, "decoder.onnx")) &&
        File.Exists(Path.Combine(_modelDir, "joiner.onnx")) &&
        File.Exists(Path.Combine(_modelDir, "tokens.txt"));

    private sealed record GipformerWindowCheckpoint(int WindowIndex, bool HasWordTs, List<TranscriptSegment> Segments);

    public Task<SttEngineResult> TranscribeAsync(AudioInput input, SttOptions options, CancellationToken ct)
    {
        if (!IsAvailable())
            throw new FileNotFoundException($"Missing Gipformer ONNX files in {_modelDir}");

        // Stream 25-second windows directly from WAV instead of loading whole 1-3h PCM+float arrays into RAM
        using var fs = File.OpenRead(input.FilePath);
        using var br = new BinaryReader(fs);
        if (new string(br.ReadChars(4)) != "RIFF") throw new InvalidDataException("Not a RIFF WAV file");
        br.ReadInt32();
        if (new string(br.ReadChars(4)) != "WAVE") throw new InvalidDataException("Not a WAVE file");

        short channels = 1;
        short bitsPerSample = 16;
        long dataOffset = -1;
        long dataBytes = 0;

        while (fs.Position + 8 <= fs.Length)
        {
            var chunkId = new string(br.ReadChars(4));
            var chunkSize = br.ReadInt32();
            if (chunkId == "fmt ")
            {
                br.ReadInt16();
                channels = br.ReadInt16();
                br.ReadInt32();
                br.ReadInt32();
                br.ReadInt16();
                bitsPerSample = br.ReadInt16();
                if (chunkSize > 16) fs.Seek(chunkSize - 16, SeekOrigin.Current);
            }
            else if (chunkId == "data")
            {
                dataOffset = fs.Position;
                var remaining = Math.Max(0, fs.Length - fs.Position);
                dataBytes = (chunkSize <= 0 || chunkSize > remaining) ? remaining : chunkSize;
                dataBytes -= dataBytes % (Math.Max(1, (int)channels) * 2);
                break;
            }
            else
            {
                fs.Seek(chunkSize, SeekOrigin.Current);
            }
            if ((chunkSize & 1) == 1 && fs.Position < fs.Length) fs.Seek(1, SeekOrigin.Current);
        }

        if (dataOffset < 0 || bitsPerSample != 16 || dataBytes <= 0)
            return Task.FromResult(new SttEngineResult(Id, [], HasWordTimestamps: false));

        var totalMonoSamples = dataBytes / (Math.Max(1, (int)channels) * 2);
        const int chunkSamples = AudioUtils.TargetSampleRate * 25;
        var totalWindows = (int)((totalMonoSamples + chunkSamples - 1) / chunkSamples);

        // Load per-window resume checkpoint if present and matching exact WAV data size
        var ckptPath = input.FilePath + ".gipformer.jsonl";
        var cachedWindows = new Dictionary<int, GipformerWindowCheckpoint>();
        var headerTag = $"#v1:{dataBytes}:{input.Channel}";
        var ckptValid = false;
        if (File.Exists(ckptPath))
        {
            try
            {
                using var sr = new StreamReader(ckptPath);
                var firstLine = sr.ReadLine();
                if (firstLine == headerTag)
                {
                    ckptValid = true;
                    while (sr.ReadLine() is { } line)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        var entry = JsonSerializer.Deserialize<GipformerWindowCheckpoint>(line);
                        if (entry is not null) cachedWindows[entry.WindowIndex] = entry;
                    }
                }
            }
            catch { cachedWindows.Clear(); ckptValid = false; }
        }
        if (!ckptValid)
        {
            try { File.WriteAllText(ckptPath, headerTag + Environment.NewLine); } catch { }
        }

        OfflineRecognizer? recognizer = null;
        if (cachedWindows.Count < totalWindows)
        {
            var cfg = new OfflineRecognizerConfig();
            cfg.ModelConfig.Transducer.Encoder = Path.Combine(_modelDir, "encoder.onnx");
            cfg.ModelConfig.Transducer.Decoder = Path.Combine(_modelDir, "decoder.onnx");
            cfg.ModelConfig.Transducer.Joiner = Path.Combine(_modelDir, "joiner.onnx");
            cfg.ModelConfig.Tokens = Path.Combine(_modelDir, "tokens.txt");
            cfg.ModelConfig.NumThreads = _threads;
            cfg.ModelConfig.Provider = "cpu";
            cfg.ModelConfig.Debug = 0;
            cfg.DecodingMethod = "greedy_search";
            recognizer = new OfflineRecognizer(cfg);
        }

        var segments = new List<TranscriptSegment>();
        var hasWordTs = false;
        var seq = 1;
        var bytesPerFrame = Math.Max(1, (int)channels) * 2;
        var rawBuf = new byte[chunkSamples * bytesPerFrame];

        try
        {
            for (var w = 0; w < totalWindows; w++)
            {
                ct.ThrowIfCancellationRequested();
                var sampleOffset = (long)w * chunkSamples;
                var count = (int)Math.Min(chunkSamples, totalMonoSamples - sampleOffset);
                if (count <= 0) break;

                if (cachedWindows.TryGetValue(w, out var cached))
                {
                    if (cached.HasWordTs) hasWordTs = true;
                    foreach (var s in cached.Segments) segments.Add(s with { Seq = seq++ });
                    _onWindowProgress?.Invoke(w + 1, totalWindows);
                    continue;
                }

                fs.Seek(dataOffset + sampleOffset * bytesPerFrame, SeekOrigin.Begin);
                var toRead = count * bytesPerFrame;
                var readTotal = 0;
                while (readTotal < toRead)
                {
                    var n = fs.Read(rawBuf, readTotal, toRead - readTotal);
                    if (n <= 0) break;
                    readTotal += n;
                }
                var actualCount = readTotal / bytesPerFrame;
                if (actualCount <= 0) break;

                var slice = new float[actualCount];
                if (channels <= 1)
                {
                    for (var i = 0; i < actualCount; i++)
                    {
                        var sample = (short)(rawBuf[i * 2] | (rawBuf[i * 2 + 1] << 8));
                        slice[i] = sample / 32768f;
                    }
                }
                else
                {
                    for (var i = 0; i < actualCount; i++)
                    {
                        var sum = 0;
                        for (var c = 0; c < channels; c++)
                        {
                            var bi = (i * channels + c) * 2;
                            sum += (short)(rawBuf[bi] | (rawBuf[bi + 1] << 8));
                        }
                        slice[i] = (sum / channels) / 32768f;
                    }
                }

                var chunkStartMs = sampleOffset * 1000L / AudioUtils.TargetSampleRate;
                var chunkDurMs = actualCount * 1000L / AudioUtils.TargetSampleRate;

                using var stream = recognizer!.CreateStream();
                stream.AcceptWaveform(AudioUtils.TargetSampleRate, slice);
                recognizer.Decode(stream);

                var res = stream.Result;
                var text = res.Text?.Trim() ?? "";
                var winSegs = new List<TranscriptSegment>();
                var winHasWordTs = false;

                if (res.Tokens is { Length: > 0 } && res.Timestamps is { Length: > 0 } && res.Tokens.Length == res.Timestamps.Length)
                {
                    winHasWordTs = true;
                    hasWordTs = true;
                    var localSegs = GroupTokensIntoSegments(res.Tokens, res.Timestamps, input.Channel, chunkDurMs);
                    foreach (var seg in localSegs)
                    {
                        var shifted = seg with
                        {
                            Seq = seq++,
                            StartMs = seg.StartMs + chunkStartMs,
                            EndMs = seg.EndMs + chunkStartMs,
                            Words = seg.Words?.Select(wd => wd with
                            {
                                StartMs = wd.StartMs + chunkStartMs,
                                EndMs = wd.EndMs + chunkStartMs
                            }).ToList()
                        };
                        winSegs.Add(shifted);
                        segments.Add(shifted);
                    }
                }
                else if (!string.IsNullOrEmpty(text))
                {
                    var shifted = new TranscriptSegment(
                        Seq: seq++,
                        Channel: input.Channel,
                        SpeakerId: input.Channel == "mic" ? "ME" : "SPK_1",
                        StartMs: chunkStartMs,
                        EndMs: chunkStartMs + chunkDurMs,
                        Text: text);
                    winSegs.Add(shifted);
                    segments.Add(shifted);
                }

                try
                {
                    var ckptLine = JsonSerializer.Serialize(new GipformerWindowCheckpoint(w, winHasWordTs, winSegs));
                    File.AppendAllText(ckptPath, ckptLine + Environment.NewLine);
                }
                catch { /* non-fatal checkpoint write failure */ }

                _onWindowProgress?.Invoke(w + 1, totalWindows);
            }
        }
        finally
        {
            recognizer?.Dispose();
        }

        return Task.FromResult(new SttEngineResult(Id, segments, HasWordTimestamps: hasWordTs));
    }

    /// <summary>
    /// Groups subword tokens into natural timestamped utterances (split on >= 700ms inter-token gap or >= 5s span).
    /// Note: estimates each token's end time capped at +300ms so pauses before silence are preserved accurately.
    /// </summary>
    public static List<TranscriptSegment> GroupTokensIntoSegments(
        string[] tokens,
        float[] timestampsSec,
        string channel,
        long durationMs)
    {
        var segments = new List<TranscriptSegment>();
        var currentTokens = new List<string>();
        var currentWords = new List<TranscriptWord>();
        long segStartMs = -1;
        long lastTokenStartMs = -1;
        long lastEndMs = 0;
        var seq = 1;
        var speakerId = channel == "mic" ? "ME" : "SPK_1";

        void FlushSegment()
        {
            if (currentTokens.Count == 0) return;
            var joined = string.Concat(currentTokens).Replace("▁", " ").Trim();
            while (joined.Contains("  ")) joined = joined.Replace("  ", " ");
            if (!string.IsNullOrWhiteSpace(joined))
            {
                segments.Add(new TranscriptSegment(
                    Seq: seq++,
                    Channel: channel,
                    SpeakerId: speakerId,
                    StartMs: Math.Max(0, segStartMs),
                    EndMs: Math.Max(segStartMs, lastEndMs),
                    Text: joined,
                    Words: [.. currentWords]));
            }
            currentTokens.Clear();
            currentWords.Clear();
            segStartMs = -1;
        }

        var count = Math.Min(tokens.Length, timestampsSec.Length);
        for (var i = 0; i < count; i++)
        {
            var tok = tokens[i];
            var sMs = (long)(timestampsSec[i] * 1000f);
            var nextStartMs = i + 1 < count ? (long)(timestampsSec[i + 1] * 1000f) : durationMs;
            var eMs = Math.Min(Math.Max(sMs, nextStartMs), sMs + 300);

            var isWordStart = tok.StartsWith(' ') || tok.StartsWith('▁');
            var pauseGap = lastTokenStartMs >= 0 && sMs - lastTokenStartMs >= 700;
            var maxLen = segStartMs >= 0 && sMs - segStartMs >= 5000;
            if (segStartMs >= 0 && ((pauseGap && (isWordStart || sMs - lastTokenStartMs >= 1000)) || (maxLen && isWordStart)))
            {
                FlushSegment();
            }

            if (segStartMs < 0) segStartMs = sMs;
            currentTokens.Add(tok);
            currentWords.Add(new TranscriptWord(tok.Replace("▁", "").Trim(), sMs, eMs));
            lastTokenStartMs = sMs;
            lastEndMs = eMs;
        }
        FlushSegment();
        return segments;
    }
}

public sealed class SherpaLocalDiarizer : IDiarizationEngine
{
    private readonly string _segmentationModel;
    private readonly string _embeddingModel;
    private readonly int _threads;

    public string Id => "sherpa_pyannote_campplus";
    public bool AllowedForConfidential => true;

    public SherpaLocalDiarizer(string segmentationModel, string embeddingModel, int numThreads = 2)
    {
        _segmentationModel = segmentationModel;
        _embeddingModel = embeddingModel;
        _threads = Math.Clamp(numThreads, 1, 2);
    }

    public bool IsAvailable() => File.Exists(_segmentationModel) && File.Exists(_embeddingModel);

    public Task<IReadOnlyList<SpeakerTurn>> DiarizeAsync(AudioInput input, int? numSpeakersHint, CancellationToken ct)
    {
        if (!IsAvailable())
            throw new FileNotFoundException("Missing sherpa-onnx diarization models (pyannote / CAM++).");

        var pcm16 = AudioUtils.ReadWavPcm16Mono(input.FilePath);
        var floats = new float[pcm16.Length];
        for (var i = 0; i < pcm16.Length; i++) floats[i] = pcm16[i] / 32768f;

        var cfg = new OfflineSpeakerDiarizationConfig();
        cfg.Segmentation.Pyannote.Model = _segmentationModel;
        cfg.Segmentation.NumThreads = _threads;
        cfg.Embedding.Model = _embeddingModel;
        cfg.Embedding.NumThreads = _threads;
        cfg.Clustering.NumClusters = numSpeakersHint ?? 0; // 0 = auto-estimate

        using var diar = new OfflineSpeakerDiarization(cfg);
        var raw = diar.Process(floats);
        IReadOnlyList<SpeakerTurn> turns = raw
            .Select(seg => new SpeakerTurn(
                SpeakerId: $"SPK_{seg.Speaker + 1}",
                StartMs: (long)(seg.Start * 1000f),
                EndMs: (long)(seg.End * 1000f)))
            .ToList();

        return Task.FromResult(turns);
    }
}

/// <summary>
/// Neural Voice Activity Detection powered by Silero VAD ONNX via SherpaOnnx.
/// Filters out keyboard typing, fan noise, and room hum far better than raw RMS energy,
/// while preserving 400ms speech padding & 800ms merge gaps via VadTimeMap.PadAndMerge.
/// </summary>
public sealed class SileroVadDetector
{
    private readonly string _modelPath;
    private readonly int _threads;

    public SileroVadDetector(string modelPath, int numThreads = 1)
    {
        _modelPath = modelPath;
        _threads = Math.Clamp(numThreads, 1, 2);
    }

    public bool IsAvailable() => !string.IsNullOrWhiteSpace(_modelPath) && File.Exists(_modelPath);

    public List<TimeSpanMs> DetectSpeechSpans(
        short[] pcm16k,
        int sampleRate = AudioUtils.TargetSampleRate,
        float threshold = 0.45f,
        int padMs = 400,
        int mergeGapMs = 800,
        int minSpeechMs = 200)
    {
        if (!IsAvailable() || pcm16k.Length == 0) return [];

        var cfg = new VadModelConfig();
        cfg.SileroVad.Model = _modelPath;
        cfg.SileroVad.Threshold = threshold;
        cfg.SileroVad.MinSilenceDuration = 0.40f;
        cfg.SileroVad.MinSpeechDuration = Math.Max(0.15f, minSpeechMs / 1000f);
        cfg.SileroVad.WindowSize = 512;
        cfg.SileroVad.MaxSpeechDuration = 30.0f;
        cfg.SampleRate = sampleRate;
        cfg.NumThreads = _threads;
        cfg.Provider = "cpu";
        cfg.Debug = 0;

        const int win = 512;
        var durationMs = (long)pcm16k.Length * 1000 / sampleRate;
        var raw = new List<TimeSpanMs>();

        using var vad = new VoiceActivityDetector(cfg, bufferSizeInSeconds: 60.0f);
        var frame = new float[win];
        for (var offset = 0; offset < pcm16k.Length; offset += win)
        {
            var count = Math.Min(win, pcm16k.Length - offset);
            for (var i = 0; i < count; i++) frame[i] = pcm16k[offset + i] / 32768f;
            if (count < win) Array.Clear(frame, count, win - count);
            vad.AcceptWaveform(frame);
            Drain(vad, sampleRate, raw);
        }
        vad.Flush();
        Drain(vad, sampleRate, raw);

        return VadTimeMap.PadAndMerge(raw, durationMs, padMs, mergeGapMs, minSpeechMs);
    }

    private static void Drain(VoiceActivityDetector vad, int sampleRate, List<TimeSpanMs> dest)
    {
        while (!vad.IsEmpty())
        {
            var seg = vad.Front();
            var startMs = seg.Start * 1000L / sampleRate;
            var endMs = (seg.Start + seg.Samples.Length) * 1000L / sampleRate;
            if (endMs > startMs) dest.Add(new TimeSpanMs(startMs, endMs));
            vad.Pop();
        }
    }
}
