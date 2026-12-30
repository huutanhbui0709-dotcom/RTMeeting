using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using RTMeeting.Core;

namespace RTMeeting.Providers;

public sealed record LiveChunkSignal(
    string Channel,
    int ChunkIndex,
    long StartMs,
    long EndMs,
    string FilePath,
    bool HardCut);

public sealed record LiveChunkResult(
    string Channel,
    int ChunkIndex,
    long StartMs,
    long EndMs,
    string WavFileName,
    long WavBytes,
    string? OpusPath,
    string EngineId,
    bool HasWordTimestamps,
    List<TranscriptSegment> Segments,
    string? ExtractText,
    bool SyncedToCloud);

/// <summary>
/// Two-stage producer-consumer pipeline for ~5-minute silence-cut chunks during live recording:
///   Queue 1 (AI):   WAV -> FLAC/Opus (~0.5s) -> Gemini STT -> Stage-1 Extract -> local preview update
///   Queue 2 (Sync): Pushes finished chunk segments to Cloudflare D1 in parallel while Queue 1 starts chunk N+1.
/// Strictly disabled for Confidential meetings (fail-closed) and never runs local Gipformer during recording.
/// </summary>
public sealed class LiveChunkPipeline
{
    private readonly MeetingJob _job;
    private readonly string _outDir;
    private readonly string _chunksDir;
    private readonly ISttEngine _cloudStt;
    private readonly ProviderRouter _router;
    private readonly IReadOnlyList<string> _customVocab;
    private readonly Func<LiveChunkResult, IReadOnlyList<SpeakerInfo>, Task<bool>> _syncChunkToCloudAsync;
    private readonly Action<int, int, bool, bool> _onLocalUpdate;
    private readonly Action<string> _log;

    private readonly Channel<LiveChunkSignal> _aiChannel = Channel.CreateUnbounded<LiveChunkSignal>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Channel<LiveChunkResult> _syncChannel = Channel.CreateUnbounded<LiveChunkResult>(new UnboundedChannelOptions { SingleReader = true });

    private readonly object _stateLock = new();
    private readonly Dictionary<string, LiveChunkResult> _completed = new(StringComparer.OrdinalIgnoreCase);
    private int _nextSeq = 1;

    private Task? _aiTask;
    private Task? _syncTask;

    public LiveChunkPipeline(
        MeetingJob job,
        string outDir,
        ISttEngine cloudStt,
        ProviderRouter router,
        IReadOnlyList<string> customVocab,
        Func<LiveChunkResult, IReadOnlyList<SpeakerInfo>, Task<bool>> syncChunkToCloudAsync,
        Action<int, int, bool, bool> onLocalUpdate,
        Action<string> log)
    {
        _job = job;
        _outDir = outDir;
        _chunksDir = Path.Combine(outDir, "live_chunks");
        Directory.CreateDirectory(_chunksDir);
        _cloudStt = cloudStt;
        _router = router;
        _customVocab = customVocab;
        _syncChunkToCloudAsync = syncChunkToCloudAsync;
        _onLocalUpdate = onLocalUpdate;
        _log = log;

        // Pre-load any prior checkpoints (supports restart/resume seamlessly)
        foreach (var existing in LoadCompletedChunks(outDir))
        {
            var key = $"{existing.Channel}_{existing.ChunkIndex:D4}";
            _completed[key] = existing;
            foreach (var s in existing.Segments)
            {
                if (s.Seq >= _nextSeq) _nextSeq = s.Seq + 1;
            }
        }
    }

    public void Start(CancellationToken ct = default)
    {
        _aiTask = Task.Run(() => RunAiStageAsync(ct), ct);
        _syncTask = Task.Run(() => RunSyncStageAsync(ct), ct);
    }

    public void EnqueueChunk(LiveChunkSignal signal)
    {
        if (_job.IsConfidential) return;
        _aiChannel.Writer.TryWrite(signal);
    }

    public async Task CompleteAndDrainAsync()
    {
        _aiChannel.Writer.TryComplete();
        if (_aiTask is not null) await _aiTask;
        _syncChannel.Writer.TryComplete();
        if (_syncTask is not null) await _syncTask;
    }

    public IReadOnlyList<LiveChunkResult> GetSnapshot()
    {
        lock (_stateLock)
        {
            return _completed.Values
                .OrderBy(c => c.StartMs)
                .ThenBy(c => c.ChunkIndex)
                .ToList();
        }
    }

    private async Task RunAiStageAsync(CancellationToken ct)
    {
        await foreach (var sig in _aiChannel.Reader.ReadAllAsync(ct))
        {
            try
            {
                await ProcessSingleChunkAsync(sig, ct);
            }
            catch (Exception ex)
            {
                _log($"[Live] Chunk {sig.Channel}_{sig.ChunkIndex:D4} AI stage skipped (final worker will recover): {ex.Message}");
            }
        }
    }

    private async Task RunSyncStageAsync(CancellationToken ct)
    {
        await foreach (var chunk in _syncChannel.Reader.ReadAllAsync(ct))
        {
            if (chunk.SyncedToCloud || chunk.Segments.Count == 0) continue;
            try
            {
                var speakers = BuildSpeakersFromCurrentState();
                var ok = await _syncChunkToCloudAsync(chunk, speakers);
                if (ok)
                {
                    var updated = chunk with { SyncedToCloud = true };
                    var key = $"{chunk.Channel}_{chunk.ChunkIndex:D4}";
                    lock (_stateLock) _completed[key] = updated;
                    await WriteAtomicJsonAsync(Path.Combine(_chunksDir, $"{key}.json"), updated);
                    _log($"[Live] Synced {key} ({chunk.Segments.Count} segs) to cloud in parallel.");
                }
            }
            catch (Exception ex)
            {
                _log($"[Live] Cloud sync deferred for {chunk.Channel}_{chunk.ChunkIndex:D4}: {ex.Message}");
            }
        }
    }

    private async Task ProcessSingleChunkAsync(LiveChunkSignal sig, CancellationToken ct)
    {
        if (!File.Exists(sig.FilePath)) return;
        var fi = new FileInfo(sig.FilePath);
        if (fi.Length <= 44) return;

        var key = $"{sig.Channel}_{sig.ChunkIndex:D4}";
        lock (_stateLock)
        {
            if (_completed.TryGetValue(key, out var prior) && prior.WavBytes == fi.Length)
            {
                if (!prior.SyncedToCloud) _syncChannel.Writer.TryWrite(prior);
                return;
            }
        }

        // 1. Fast per-chunk Opus (~0.4s) + FLAC (~0.3s)
        var opusPath = Path.Combine(_chunksDir, $"{key}.opus");
        AudioUtils.EncodeWavFileToOpus(sig.FilePath, opusPath, bitrateBps: 32000);

        // Quick RMS/peak scan without holding full PCM array across network awaits (keeps live Worker RAM < 150 MB)
        var (durationMs, peakRatio) = MeasureWavPeakAndDuration(sig.FilePath);
        if (durationMs <= 0) return;
        var chunkSegs = new List<TranscriptSegment>();
        var hasWordTs = false;
        string? extractText = null;

        if (peakRatio >= 0.012 && !_cloudStt.IsAvailable())
        {
            _log($"[Live] Chunk {key} deferred (cloud STT unavailable; post-meeting worker will transcribe).");
            return;
        }

        if (peakRatio >= 0.012 && _cloudStt.IsAvailable())
        {
            var (sttPath, sttMime) = await AudioUtils.ConvertToFlacIfAvailableAsync(sig.FilePath, ct);
            var sttRes = await _cloudStt.TranscribeAsync(
                new AudioInput(sttPath, sig.Channel, durationMs, sttMime),
                new SttOptions(
                    EnableDiarization: sig.Channel == "system" && _cloudStt.Id == "gemini_transcribe",
                    EnableWordTimestamps: _cloudStt.Id == "gemini_transcribe",
                    CustomVocabulary: _customVocab.Count > 0 ? _customVocab : null,
                    IsConfidential: false),
                ct);
            hasWordTs = sttRes.HasWordTimestamps;

            lock (_stateLock)
            {
                foreach (var seg in sttRes.Segments)
                {
                    var text = seg.Text.Trim();
                    if (string.IsNullOrEmpty(text)) continue;
                    chunkSegs.Add(seg with
                    {
                        Seq = _nextSeq++,
                        Channel = sig.Channel,
                        SpeakerId = sig.Channel == "mic" ? "ME" : seg.SpeakerId,
                        StartMs = seg.StartMs + sig.StartMs,
                        EndMs = seg.EndMs + sig.StartMs,
                        Words = seg.Words?.Select(w => w with
                        {
                            StartMs = w.StartMs + sig.StartMs,
                            EndMs = w.EndMs + sig.StartMs
                        }).ToList()
                    });
                }
            }

            if (chunkSegs.Count > 0)
            {
                var speakerDict = BuildSpeakersFromCurrentState().ToDictionary(s => s.Id, s => s.DisplayName);
                try
                {
                    extractText = await MeetingAnalyzer.ExtractSingleChunkAsync(
                        _job, chunkSegs, speakerDict, _router, sig.ChunkIndex, totalChunks: null, ct, _customVocab);
                }
                catch (Exception ex)
                {
                    _log($"[Live] Chunk {key} extract skipped: {ex.Message}");
                }
            }
        }

        var result = new LiveChunkResult(
            Channel: sig.Channel,
            ChunkIndex: sig.ChunkIndex,
            StartMs: sig.StartMs,
            EndMs: sig.StartMs + durationMs,
            WavFileName: Path.GetFileName(sig.FilePath),
            WavBytes: fi.Length,
            OpusPath: File.Exists(opusPath) ? opusPath : null,
            EngineId: _cloudStt.Id,
            HasWordTimestamps: hasWordTs,
            Segments: chunkSegs,
            ExtractText: extractText,
            SyncedToCloud: false);

        lock (_stateLock) _completed[key] = result;
        await WriteAtomicJsonAsync(Path.Combine(_chunksDir, $"{key}.json"), result);

        // Update Local-First preview files immediately (audio + transcript + rolling extracts)
        await UpdateLocalPreviewFilesAsync();
        _log($"[Live] Chunk {key} ready locally: {chunkSegs.Count} segs, extract={(extractText is not null ? "yes" : "no")}.");

        // Hand off to Queue 2 (cloud sync runs in parallel with AI processing next chunk!)
        _syncChannel.Writer.TryWrite(result);
    }

    private async Task UpdateLocalPreviewFilesAsync()
    {
        var snap = GetSnapshot();
        var allSegs = snap.SelectMany(c => c.Segments).OrderBy(s => s.StartMs).ThenBy(s => s.Seq).ToList();
        var speakers = BuildSpeakers(allSegs);

        // Fast stream-copy concat of per-chunk Opus files (< 0.2s, zero re-encoding)
        var sysParts = snap.Where(c => c.Channel == "system" && !string.IsNullOrEmpty(c.OpusPath)).Select(c => c.OpusPath!).ToList();
        var micParts = snap.Where(c => c.Channel == "mic" && !string.IsNullOrEmpty(c.OpusPath)).Select(c => c.OpusPath!).ToList();
        var hasSys = sysParts.Count > 0 && AudioUtils.ConcatOggOpusCopy(sysParts, Path.Combine(_outDir, "system.opus"));
        var hasMic = micParts.Count > 0 && AudioUtils.ConcatOggOpusCopy(micParts, Path.Combine(_outDir, "mic.opus"));

        var maxEnd = snap.Count > 0 ? snap.Max(c => c.EndMs) : _job.DurationMs;
        var previewDoc = new TranscriptDocument(
            SchemaVersion: 2,
            MeetingId: _job.MeetingId,
            DurationMs: Math.Max(_job.DurationMs, maxEnd),
            SampleRate: AudioUtils.TargetSampleRate,
            MicActiveSpans: _job.MicActiveSpans,
            Bookmarks: _job.Bookmarks,
            EnginesUsed: [_cloudStt.Id],
            VadTimeMap: [],
            Speakers: speakers,
            Segments: allSegs);
        await WriteAtomicJsonAsync(Path.Combine(_outDir, "transcript_preview.json"), previewDoc);

        var extracts = snap
            .Where(c => !string.IsNullOrWhiteSpace(c.ExtractText))
            .Select(c => new { chunk = c.ChunkIndex, start_ms = c.StartMs, end_ms = c.EndMs, text = c.ExtractText! })
            .ToList();
        if (extracts.Count > 0)
        {
            await WriteAtomicJsonAsync(Path.Combine(_outDir, "live_extracts.json"), extracts);
        }

        _onLocalUpdate(snap.Count, allSegs.Count, hasSys, hasMic);
    }

    private List<SpeakerInfo> BuildSpeakersFromCurrentState()
    {
        var segs = GetSnapshot().SelectMany(c => c.Segments).ToList();
        return BuildSpeakers(segs);
    }

    public static List<SpeakerInfo> BuildSpeakers(IReadOnlyList<TranscriptSegment> segs)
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

    public static List<LiveChunkResult> LoadCompletedChunks(string outDir)
    {
        var dir = Path.Combine(outDir, "live_chunks");
        if (!Directory.Exists(dir)) return [];
        var list = new List<LiveChunkResult>();
        foreach (var file in Directory.GetFiles(dir, "*.json").OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var item = JsonSerializer.Deserialize<LiveChunkResult>(File.ReadAllText(file));
                if (item is not null) list.Add(item);
            }
            catch { /* ignore corrupt checkpoint */ }
        }
        return list.OrderBy(c => c.StartMs).ThenBy(c => c.ChunkIndex).ToList();
    }

    private static (long DurationMs, double PeakRatio) MeasureWavPeakAndDuration(string wavPath)
    {
        var pcm = AudioUtils.ReadWavPcm16Mono(wavPath);
        if (pcm.Length == 0) return (0, 0);
        var peak = 0;
        for (var i = 0; i < pcm.Length; i++)
        {
            var a = Math.Abs((int)pcm[i]);
            if (a > peak) peak = a;
        }
        return (Math.Max(1000L, pcm.Length * 1000L / AudioUtils.TargetSampleRate), peak / 32768.0);
    }

    private static async Task WriteAtomicJsonAsync<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(value), Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }
}
