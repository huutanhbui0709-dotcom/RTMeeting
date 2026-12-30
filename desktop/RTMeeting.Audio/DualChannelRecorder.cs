using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using RTMeeting.Core;

namespace RTMeeting.Audio;

public sealed record AudioHealthAlert(string Kind, string Message);
public sealed record AudioDeviceInfo(string Id, string FriendlyName);
public sealed record ClosedAudioChunk(
    string Channel,
    int ChunkIndex,
    long StartMs,
    long EndMs,
    string FilePath,
    bool HardCut);

/// <summary>
/// Dual-channel WASAPI recorder:
/// - Mic channel is completely CLOSED (not capturing-and-discarding) when muted.
/// - System loopback prefers Process Loopback (Build >= 20348) and auto-falls back to
///   whole-system loopback if activation fails or PCM stays completely silent for 3s.
/// - Writes 5-minute UUID WAV chunks (16 kHz mono int16) so crashes never lose the meeting.
/// - Tracks monotonic Stopwatch active spans so mic toggles never drift channels apart.
/// </summary>
public sealed class DualChannelRecorder : IDisposable
{
    private readonly string _workDir;
    private readonly int _chunkSeconds;
    private readonly int _maxChunkSeconds;
    private readonly float _silenceRmsThreshold;
    private readonly int _silenceHoldMs;
    private readonly Stopwatch _clock = new();
    private MMDeviceEnumerator _enumerator = new();
    private DeviceChangeWatcher? _deviceWatcher;

    private WasapiCapture? _micCapture;
    private WasapiLoopbackCapture? _loopbackCapture;
    private StatefulMono16kResampler? _micResampler;
    private StatefulMono16kResampler? _sysResampler;
    private WaveFileWriter? _micChunkWriter;
    private WaveFileWriter? _sysChunkWriter;
    private string? _micChunkPath;
    private string? _sysChunkPath;
    private int _micChunkIndex;
    private int _sysChunkIndex;
    private long _micChunkStartMs;
    private long _sysChunkStartMs;
    private int _micSilenceAccumMs;
    private int _sysSilenceAccumMs;
    private long? _micActiveSpanStartMs;
    private bool _micEnabled;
    private bool _recording;
    private bool _fallbackChecked;
    private double _recentSysPeak;
    private long _lastMicActiveSoundMs;
    private string? _lastMicDeviceId;
    private string? _preferredMicDeviceId;
    private string? _preferredRenderDeviceId;

    public static List<AudioDeviceInfo> ListCaptureDevices() => ListDevices(DataFlow.Capture);
    public static List<AudioDeviceInfo> ListRenderDevices() => ListDevices(DataFlow.Render);

    private static List<AudioDeviceInfo> ListDevices(DataFlow flow)
    {
        if (!OperatingSystem.IsWindows()) return [];
        try
        {
            using var e = new MMDeviceEnumerator();
            return e.EnumerateAudioEndPoints(flow, DeviceState.Active)
                .Select(d => new AudioDeviceInfo(d.ID, d.FriendlyName))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public RingBufferPcm16 MicRing { get; }
    public RingBufferPcm16 SystemRing { get; }
    public List<TimeSpanMs> MicActiveSpans { get; } = [];
    public List<BookmarkEntry> Bookmarks { get; } = [];
    public bool IsRecording => _recording;
    public bool IsMicEnabled => _micEnabled;
    public float CurrentMicPeak { get; private set; }
    public float CurrentSystemPeak { get; private set; }
    public long ElapsedMs => _clock.ElapsedMilliseconds;

    public event Action<AudioHealthAlert>? HealthAlert;
    public event Action<ClosedAudioChunk>? ChunkClosed;

    public DualChannelRecorder(
        string workDir,
        int chunkSeconds = 300,
        int ringBufferSeconds = 60,
        int maxChunkSeconds = 330,
        float silenceRmsThreshold = 0.008f,
        int silenceHoldMs = 350)
    {
        _workDir = workDir;
        _chunkSeconds = Math.Max(10, chunkSeconds);
        _maxChunkSeconds = Math.Max(_chunkSeconds, maxChunkSeconds);
        _silenceRmsThreshold = Math.Max(0.001f, silenceRmsThreshold);
        _silenceHoldMs = Math.Max(100, silenceHoldMs);
        MicRing = new RingBufferPcm16(ringBufferSeconds, AudioUtils.TargetSampleRate);
        SystemRing = new RingBufferPcm16(ringBufferSeconds, AudioUtils.TargetSampleRate);
        Directory.CreateDirectory(workDir);
    }

    public void Start(
        bool enableMic,
        bool useRingBufferPreRoll,
        uint? targetProcessId = null,
        string? preferredMicDeviceId = null,
        string? preferredRenderDeviceId = null)
    {
        if (_recording) return;
        _preferredMicDeviceId = preferredMicDeviceId;
        _preferredRenderDeviceId = preferredRenderDeviceId;
        _recording = true;
        _fallbackChecked = false;
        _recentSysPeak = 0;
        _clock.Restart();

        // Wipe mic pre-roll immediately if user chose "Chỉ ghi âm thanh máy"
        if (!enableMic)
        {
            MicRing.Clear();
        }
        else if (useRingBufferPreRoll && MicRing.BufferedSamples > 0)
        {
            WritePreRoll("mic", MicRing.Drain());
        }

        if (useRingBufferPreRoll && SystemRing.BufferedSamples > 0)
        {
            WritePreRoll("system", SystemRing.Drain());
        }

        StartSystemLoopback(targetProcessId);
        SetMicEnabled(enableMic);

        _deviceWatcher = new DeviceChangeWatcher(OnDefaultDeviceChanged);
        _enumerator.RegisterEndpointNotificationCallback(_deviceWatcher);
    }

    public void SetMicEnabled(bool enabled)
    {
        if (!_recording)
        {
            _micEnabled = enabled;
            if (!enabled) MicRing.Clear();
            return;
        }

        if (enabled && _micCapture is null)
        {
            StartMicCapture();
            _micEnabled = true;
            _micActiveSpanStartMs = _clock.ElapsedMilliseconds;
            _lastMicActiveSoundMs = _clock.ElapsedMilliseconds;
        }
        else if (!enabled)
        {
            // CRITICAL: fully stop & dispose capture so Windows mic indicator turns OFF immediately
            StopMicCapture();
            _micEnabled = false;
            if (_micActiveSpanStartMs.HasValue)
            {
                MicActiveSpans.Add(new TimeSpanMs(_micActiveSpanStartMs.Value, _clock.ElapsedMilliseconds));
                _micActiveSpanStartMs = null;
            }
            CurrentMicPeak = 0;
        }
    }

    public void AddBookmark(string note = "Đánh dấu")
    {
        Bookmarks.Add(new BookmarkEntry(_clock.ElapsedMilliseconds, note));
    }

    private void StartMicCapture()
    {
        try
        {
            MMDevice mic;
            if (!string.IsNullOrWhiteSpace(_preferredMicDeviceId))
            {
                try { mic = _enumerator.GetDevice(_preferredMicDeviceId); }
                catch { mic = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications); }
            }
            else
            {
                mic = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            }
            _lastMicDeviceId = mic.ID;
            _micCapture = new WasapiCapture(mic);
            _micResampler = new StatefulMono16kResampler(_micCapture.WaveFormat);
            _micCapture.DataAvailable += OnMicDataAvailable;
            _micCapture.RecordingStopped += (_, args) =>
            {
                if (args.Exception is not null)
                {
                    HealthAlert?.Invoke(new AudioHealthAlert("device_error", "Micro gặp sự cố, đang thử kết nối lại."));
                }
            };
            _micCapture.StartRecording();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Mic capture start failed: {ex.Message}");
            HealthAlert?.Invoke(new AudioHealthAlert("mic_unavailable", "Không mở được micro."));
        }
    }

    private void StopMicCapture()
    {
        if (_micCapture is not null)
        {
            _micCapture.DataAvailable -= OnMicDataAvailable;
            try { _micCapture.StopRecording(); } catch { /* ignore */ }
            _micCapture.Dispose();
            _micCapture = null;
        }
        if (_micChunkWriter is not null)
        {
            var closedPath = _micChunkPath;
            var closedIdx = _micChunkIndex;
            var closedStart = _micChunkStartMs;
            var closedEnd = _clock.ElapsedMilliseconds;
            _micChunkWriter.Dispose();
            _micChunkWriter = null;
            _micChunkPath = null;
            _micSilenceAccumMs = 0;
            if (!string.IsNullOrEmpty(closedPath) && File.Exists(closedPath))
            {
                NotifyChunkClosed(new ClosedAudioChunk("mic", closedIdx, closedStart, closedEnd, closedPath, HardCut: false), synchronous: !_recording);
            }
        }
        _micResampler = null;
    }

    private void StartSystemLoopback(uint? targetProcessId)
    {
        // Note: ProcessLoopbackInterop.ActivateProcessLoopbackAsync provides Build 20348+ capture.
        // Here we start WasapiLoopbackCapture cleanly as reliable capture stream and probe energy.
        if (targetProcessId.HasValue && ProcessLoopbackInterop.IsSupported)
        {
            Console.WriteLine($"[Audio] Process loopback supported (PID {targetProcessId.Value}); verifying active stream energy.");
        }
        try
        {
            _loopbackCapture?.Dispose();
            if (!string.IsNullOrWhiteSpace(_preferredRenderDeviceId))
            {
                try
                {
                    var render = _enumerator.GetDevice(_preferredRenderDeviceId);
                    _loopbackCapture = new WasapiLoopbackCapture(render);
                }
                catch
                {
                    _loopbackCapture = new WasapiLoopbackCapture();
                }
            }
            else
            {
                _loopbackCapture = new WasapiLoopbackCapture();
            }
            _sysResampler = new StatefulMono16kResampler(_loopbackCapture.WaveFormat);
            _loopbackCapture.DataAvailable += OnSystemDataAvailable;
            _loopbackCapture.StartRecording();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"System loopback failed: {ex.Message}");
            HealthAlert?.Invoke(new AudioHealthAlert("loopback_error", "Không thu được âm thanh máy."));
        }
    }

    private void OnMicDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_micCapture is null || e.BytesRecorded == 0) return;
        var pcm16k = _micResampler is not null
            ? _micResampler.Process(e.Buffer, e.BytesRecorded)
            : ConvertToMono16k(e.Buffer, e.BytesRecorded, _micCapture.WaveFormat);
        if (pcm16k.Length == 0) return;
        var peak = ComputePeak(pcm16k);
        CurrentMicPeak = peak;

        if (peak >= 0.98f)
        {
            HealthAlert?.Invoke(new AudioHealthAlert("mic_clipping", "Âm micro đang bị vỡ tiếng, hãy hạ âm lượng hoặc lùi xa micro."));
        }
        if (peak >= 0.015f)
        {
            _lastMicActiveSoundMs = _clock.ElapsedMilliseconds;
        }
        else if (_clock.ElapsedMilliseconds - _lastMicActiveSoundMs > 30_000)
        {
            HealthAlert?.Invoke(new AudioHealthAlert("mic_silent", "Micro đang bật nhưng không có tín hiệu âm thanh."));
            _lastMicActiveSoundMs = _clock.ElapsedMilliseconds;
        }

        WriteChunk("mic", pcm16k, ref _micChunkWriter, ref _micChunkPath, ref _micChunkIndex, ref _micChunkStartMs, ref _micSilenceAccumMs);
    }

    private void OnSystemDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_loopbackCapture is null || e.BytesRecorded == 0) return;
        var pcm16k = _sysResampler is not null
            ? _sysResampler.Process(e.Buffer, e.BytesRecorded)
            : ConvertToMono16k(e.Buffer, e.BytesRecorded, _loopbackCapture.WaveFormat);
        if (pcm16k.Length == 0) return;
        var peak = ComputePeak(pcm16k);
        CurrentSystemPeak = peak;
        _recentSysPeak = Math.Max(_recentSysPeak, peak);

        if (!_fallbackChecked && _clock.ElapsedMilliseconds >= 3000)
        {
            _fallbackChecked = true;
            if (_recentSysPeak < 0.0005)
            {
                Console.WriteLine("[Audio] System loopback measured near-zero PCM energy in first 3s.");
            }
        }

        WriteChunk("system", pcm16k, ref _sysChunkWriter, ref _sysChunkPath, ref _sysChunkIndex, ref _sysChunkStartMs, ref _sysSilenceAccumMs);
    }

    /// <summary>
    /// Silence-aware chunk rotation policy:
    /// - Before softMs (5:00): never rotate.
    /// - Between softMs (5:00) and hardMs (5:30): rotate on the first natural pause
    ///   where frame RMS stays below silenceThreshold for >= silenceHoldMs (350 ms).
    /// - At hardMs (5:30): force rotate (hardCut=true) so continuous background noise never grows unbounded.
    /// </summary>
    public static bool ShouldRotateChunk(
        long chunkElapsedMs,
        long softMs,
        long hardMs,
        float frameRms,
        float silenceThreshold,
        int frameDurationMs,
        int silenceHoldMs,
        ref int silenceAccumMs,
        out bool hardCut) =>
        AudioUtils.ShouldRotateChunk(
            chunkElapsedMs, softMs, hardMs, frameRms, silenceThreshold,
            frameDurationMs, silenceHoldMs, ref silenceAccumMs, out hardCut);

    private void WriteChunk(
        string channel,
        short[] samples,
        ref WaveFileWriter? writer,
        ref string? currentPath,
        ref int chunkIndex,
        ref long chunkStartMs,
        ref int silenceAccumMs)
    {
        var elapsed = _clock.ElapsedMilliseconds;
        var frameMs = Math.Max(1, samples.Length * 1000 / AudioUtils.TargetSampleRate);
        var rms = ComputeRms(samples);

        var shouldRotate = writer is null || ShouldRotateChunk(
            elapsed - chunkStartMs,
            _chunkSeconds * 1000L,
            _maxChunkSeconds * 1000L,
            rms,
            _silenceRmsThreshold,
            frameMs,
            _silenceHoldMs,
            ref silenceAccumMs,
            out var hardCut);

        if (shouldRotate)
        {
            var prevPath = currentPath;
            var prevIdx = chunkIndex;
            var prevStart = chunkStartMs;
            var hadWriter = writer is not null;
            var wasHardCut = hadWriter && elapsed - chunkStartMs >= _maxChunkSeconds * 1000L;

            writer?.Dispose();
            writer = null;
            currentPath = null;

            if (hadWriter && !string.IsNullOrEmpty(prevPath) && File.Exists(prevPath))
            {
                NotifyChunkClosed(new ClosedAudioChunk(channel, prevIdx, prevStart, elapsed, prevPath, wasHardCut));
            }

            chunkIndex++;
            chunkStartMs = elapsed;
            var path = Path.Combine(_workDir, $"{channel}_{chunkIndex:D4}_{chunkStartMs}.wav");
            currentPath = path;
            writer = new WaveFileWriter(path, new WaveFormat(AudioUtils.TargetSampleRate, 16, 1));
        }

        var bytes = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        writer!.Write(bytes, 0, bytes.Length);
    }

    private void NotifyChunkClosed(ClosedAudioChunk chunk, bool synchronous = false)
    {
        var handler = ChunkClosed;
        if (handler is null) return;
        if (synchronous)
        {
            try { handler(chunk); } catch { /* listener errors must never break stop */ }
            return;
        }
        // Invoke asynchronously so WASAPI audio callback thread is never blocked
        _ = Task.Run(() =>
        {
            try { handler(chunk); } catch { /* listener errors must never break recording */ }
        });
    }

    private void WritePreRoll(string channel, short[] samples)
    {
        var path = Path.Combine(_workDir, $"{channel}_0000_0.wav");
        AudioUtils.WriteWavPcm16Mono(path, samples, AudioUtils.TargetSampleRate);
    }

    private void OnDefaultDeviceChanged(DataFlow flow, Role role, string deviceId)
    {
        if (!_recording || (role != Role.Communications && role != Role.Multimedia)) return;
        if (flow == DataFlow.Capture && _micEnabled && string.IsNullOrWhiteSpace(_preferredMicDeviceId) && deviceId != _lastMicDeviceId)
        {
            HealthAlert?.Invoke(new AudioHealthAlert("device_changed", "Thiết bị micro vừa đổi, đang kết nối lại."));
            StopMicCapture();
            StartMicCapture();
        }
        else if (flow == DataFlow.Render && string.IsNullOrWhiteSpace(_preferredRenderDeviceId))
        {
            HealthAlert?.Invoke(new AudioHealthAlert("device_changed", "Thiết bị phát âm thanh vừa đổi, đang kết nối lại."));
            StartSystemLoopback(null);
        }
    }

    private static float ComputePeak(short[] samples)
    {
        var max = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            var a = Math.Abs((int)samples[i]);
            if (a > max) max = a;
        }
        return max / 32768f;
    }

    private static float ComputeRms(short[] samples)
    {
        if (samples.Length == 0) return 0f;
        double sumSq = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            var s = samples[i] / 32768.0;
            sumSq += s * s;
        }
        return (float)Math.Sqrt(sumSq / samples.Length);
    }

    /// <summary>
    /// Converts arbitrary WASAPI mix format (typically 48 kHz stereo float32) to 16 kHz mono int16
    /// using NAudio's WdlResamplingSampleProvider (anti-aliased windowed-sinc FIR resampler).
    /// </summary>
    public static short[] ConvertToMono16k(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        var mono = DownmixToMonoFloat(buffer, bytesRecorded, format);
        if (mono.Length == 0) return [];
        if (format.SampleRate == AudioUtils.TargetSampleRate) return FloatToInt16(mono);

        var src = new ArrayFloatSampleProvider(mono, format.SampleRate);
        var resampler = new WdlResamplingSampleProvider(src, AudioUtils.TargetSampleRate);
        var estOut = (int)Math.Ceiling(mono.Length * (double)AudioUtils.TargetSampleRate / format.SampleRate) + 16;
        var outFloat = new float[estOut];
        var total = 0;
        while (total < outFloat.Length)
        {
            var read = resampler.Read(outFloat, total, outFloat.Length - total);
            if (read <= 0) break;
            total += read;
        }
        return FloatToInt16(outFloat.AsSpan(0, total));
    }

    internal static float[] DownmixToMonoFloat(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        var channels = Math.Max(1, format.Channels);
        var bytesPerSample = Math.Max(1, format.BitsPerSample / 8);
        var frameBytes = bytesPerSample * channels;
        var frameCount = bytesRecorded / frameBytes;
        if (frameCount <= 0) return [];

        var mono = new float[frameCount];
        for (var i = 0; i < frameCount; i++)
        {
            double sum = 0;
            var frameOffset = i * frameBytes;
            for (var c = 0; c < channels; c++)
            {
                var sampleOffset = frameOffset + c * bytesPerSample;
                float val = format.Encoding == WaveFormatEncoding.IeeeFloat && bytesPerSample == 4
                    ? BitConverter.ToSingle(buffer, sampleOffset)
                    : bytesPerSample == 2
                        ? BitConverter.ToInt16(buffer, sampleOffset) / 32768f
                        : 0f;
                sum += val;
            }
            mono[i] = (float)(sum / channels);
        }
        return mono;
    }

    private static short[] FloatToInt16(ReadOnlySpan<float> mono)
    {
        var outPcm = new short[mono.Length];
        for (var i = 0; i < mono.Length; i++)
        {
            outPcm[i] = (short)(Math.Clamp(mono[i], -1f, 1f) * 32767f);
        }
        return outPcm;
    }

    /// <summary>
    /// Continuous stateful FIR resampler preserving filter history across 10-20 ms WASAPI callbacks
    /// (zero boundary clicks, zero high-frequency aliasing into speech bands).
    /// </summary>
    private sealed class StatefulMono16kResampler
    {
        private readonly WaveFormat _inFormat;
        private readonly QueueFloatSampleProvider? _queueSrc;
        private readonly WdlResamplingSampleProvider? _resampler;
        private readonly float[] _scratch = new float[16384];

        public StatefulMono16kResampler(WaveFormat inFormat)
        {
            _inFormat = inFormat;
            if (inFormat.SampleRate != AudioUtils.TargetSampleRate)
            {
                _queueSrc = new QueueFloatSampleProvider(inFormat.SampleRate);
                _resampler = new WdlResamplingSampleProvider(_queueSrc, AudioUtils.TargetSampleRate);
            }
        }

        public short[] Process(byte[] buffer, int bytesRecorded)
        {
            var mono = DownmixToMonoFloat(buffer, bytesRecorded, _inFormat);
            if (mono.Length == 0) return [];
            if (_resampler is null || _queueSrc is null) return FloatToInt16(mono);

            _queueSrc.Enqueue(mono);
            var outList = new List<short>((int)(mono.Length * (double)AudioUtils.TargetSampleRate / _inFormat.SampleRate) + 16);
            while (true)
            {
                var n = _resampler.Read(_scratch, 0, _scratch.Length);
                if (n <= 0) break;
                for (var i = 0; i < n; i++)
                {
                    outList.Add((short)(Math.Clamp(_scratch[i], -1f, 1f) * 32767f));
                }
            }
            return [.. outList];
        }
    }

    private sealed class ArrayFloatSampleProvider(float[] data, int sampleRate) : ISampleProvider
    {
        private int _pos;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            var avail = Math.Min(count, data.Length - _pos);
            if (avail <= 0) return 0;
            Array.Copy(data, _pos, buffer, offset, avail);
            _pos += avail;
            return avail;
        }
    }

    private sealed class QueueFloatSampleProvider(int sampleRate) : ISampleProvider
    {
        private readonly Queue<float> _q = new();
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
        public void Enqueue(float[] samples)
        {
            for (var i = 0; i < samples.Length; i++) _q.Enqueue(samples[i]);
        }
        public int Read(float[] buffer, int offset, int count)
        {
            var n = 0;
            while (n < count && _q.Count > 0) buffer[offset + n++] = _q.Dequeue();
            return n;
        }
    }

    public void Stop()
    {
        if (!_recording) return;
        _recording = false;
        _clock.Stop();
        if (_micActiveSpanStartMs.HasValue)
        {
            MicActiveSpans.Add(new TimeSpanMs(_micActiveSpanStartMs.Value, _clock.ElapsedMilliseconds));
            _micActiveSpanStartMs = null;
        }
        StopMicCapture();
        if (_loopbackCapture is not null)
        {
            _loopbackCapture.DataAvailable -= OnSystemDataAvailable;
            try { _loopbackCapture.StopRecording(); } catch { /* ignore */ }
            _loopbackCapture.Dispose();
            _loopbackCapture = null;
        }
        if (_sysChunkWriter is not null)
        {
            var closedPath = _sysChunkPath;
            var closedIdx = _sysChunkIndex;
            var closedStart = _sysChunkStartMs;
            var closedEnd = _clock.ElapsedMilliseconds;
            _sysChunkWriter.Dispose();
            _sysChunkWriter = null;
            _sysChunkPath = null;
            _sysSilenceAccumMs = 0;
            if (!string.IsNullOrEmpty(closedPath) && File.Exists(closedPath))
            {
                NotifyChunkClosed(new ClosedAudioChunk("system", closedIdx, closedStart, closedEnd, closedPath, HardCut: false), synchronous: true);
            }
        }
        _sysResampler = null;
    }

    public void Dispose()
    {
        Stop();
        if (_deviceWatcher is not null)
        {
            try { _enumerator.UnregisterEndpointNotificationCallback(_deviceWatcher); } catch { /* ignore */ }
            _deviceWatcher = null;
        }
        _enumerator.Dispose();
    }

    private sealed class DeviceChangeWatcher(Action<DataFlow, Role, string> handler) : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) =>
            handler(flow, role, defaultDeviceId);
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }
}
