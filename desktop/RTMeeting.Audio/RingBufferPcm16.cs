namespace RTMeeting.Audio;

/// <summary>
/// Thread-safe circular buffer holding the last N seconds (default 60s) of 16 kHz mono int16 PCM.
/// 60s = 960,000 samples = ~1.92 MB RAM per channel (~3.84 MB total for dual channel).
/// Supports instant wipe when user declines or chooses "Chỉ ghi âm thanh máy".
/// </summary>
public sealed class RingBufferPcm16
{
    private readonly short[] _buffer;
    private readonly object _lock = new();
    private int _writePos;
    private int _count;

    public int SampleRate { get; }
    public int CapacitySamples => _buffer.Length;

    public RingBufferPcm16(int seconds = 60, int sampleRate = 16000)
    {
        SampleRate = sampleRate;
        _buffer = new short[Math.Max(1, seconds) * sampleRate];
    }

    public void Write(ReadOnlySpan<short> samples)
    {
        lock (_lock)
        {
            foreach (var s in samples)
            {
                _buffer[_writePos] = s;
                _writePos = (_writePos + 1) % _buffer.Length;
                if (_count < _buffer.Length) _count++;
            }
        }
    }

    public short[] Drain()
    {
        lock (_lock)
        {
            var result = new short[_count];
            var start = (_writePos - _count + _buffer.Length) % _buffer.Length;
            for (var i = 0; i < _count; i++)
            {
                result[i] = _buffer[(start + i) % _buffer.Length];
            }
            Array.Clear(_buffer);
            _writePos = 0;
            _count = 0;
            return result;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            Array.Clear(_buffer);
            _writePos = 0;
            _count = 0;
        }
    }

    public int BufferedSamples
    {
        get { lock (_lock) return _count; }
    }
}
