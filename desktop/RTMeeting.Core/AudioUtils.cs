using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Concentus;
using Concentus.Enums;
using Concentus.Oggfile;

namespace RTMeeting.Core;

public static class AudioUtils
{
    public const int TargetSampleRate = 16000;

    public static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken ct = default)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexStringLower(hash);
    }

    public static short[] ReadWavPcm16Mono(string path)
    {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        if (new string(br.ReadChars(4)) != "RIFF") throw new InvalidDataException("Not a RIFF WAV file");
        br.ReadInt32();
        if (new string(br.ReadChars(4)) != "WAVE") throw new InvalidDataException("Not a WAVE file");

        short channels = 1;
        short bitsPerSample = 16;
        byte[]? dataBytes = null;

        while (fs.Position + 8 <= fs.Length)
        {
            var chunkId = new string(br.ReadChars(4));
            var chunkSize = br.ReadInt32();
            if (chunkId == "fmt ")
            {
                br.ReadInt16(); // audio format
                channels = br.ReadInt16();
                br.ReadInt32(); // sample rate
                br.ReadInt32(); // byte rate
                br.ReadInt16(); // block align
                bitsPerSample = br.ReadInt16();
                if (chunkSize > 16) fs.Seek(chunkSize - 16, SeekOrigin.Current);
            }
            else if (chunkId == "data")
            {
                // Recover unclosed WAV chunks (e.g. after unexpected process crash) where header data size is still 0
                var remaining = (int)Math.Max(0, fs.Length - fs.Position);
                var toRead = (chunkSize <= 0 || chunkSize > remaining) ? remaining : chunkSize;
                toRead -= toRead % 2;
                dataBytes = br.ReadBytes(toRead);
            }
            else
            {
                fs.Seek(chunkSize, SeekOrigin.Current);
            }
            if ((chunkSize & 1) == 1 && fs.Position < fs.Length) fs.Seek(1, SeekOrigin.Current);
        }

        if (dataBytes is null || bitsPerSample != 16)
            throw new InvalidDataException("Unsupported WAV data (expected 16-bit PCM)");

        var sampleCount = dataBytes.Length / 2;
        var raw = new short[sampleCount];
        Buffer.BlockCopy(dataBytes, 0, raw, 0, sampleCount * 2);

        if (channels <= 1) return raw;

        var monoCount = sampleCount / channels;
        var mono = new short[monoCount];
        for (var i = 0; i < monoCount; i++)
        {
            int sum = 0;
            for (var c = 0; c < channels; c++) sum += raw[i * channels + c];
            mono[i] = (short)(sum / channels);
        }
        return mono;
    }

    public static void WriteWavPcm16Mono(string path, short[] samples, int sampleRate = TargetSampleRate)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var dataSize = samples.Length * 2;
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataSize);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataSize);

        var bytes = new byte[dataSize];
        Buffer.BlockCopy(samples, 0, bytes, 0, dataSize);
        bw.Write(bytes);
    }

    /// <summary>
    /// Merges `{channel}_{index:D4}_{offsetMs}.wav` chunks while inserting exact silence padding
    /// across mic-mute gaps so mic and system channels stay synchronized on wall-clock time.
    /// Pre-computes exact output length to avoid List&lt;short&gt; doubling spikes on 1-3 hour meetings.
    /// </summary>
    public static short[] MergeChannelWavChunksWithOffsets(string workDir, string channel, int sampleRate = TargetSampleRate)
    {
        var files = Directory.GetFiles(workDir, $"{channel}_*.wav").Order().ToList();
        if (files.Count == 0) return [];

        // Pass 1: estimate exact total length using file sizes & filename offsets
        var chunks = new List<(string Path, long OffsetMs, int EstSamples)>(files.Count);
        long totalLen = 0;
        foreach (var file in files)
        {
            var lenBytes = new FileInfo(file).Length;
            if (lenBytes <= 44) continue;
            var estSamples = (int)((lenBytes - 44) / 2);
            long offsetMs = 0;
            var parts = Path.GetFileNameWithoutExtension(file).Split('_');
            if (parts.Length >= 3) long.TryParse(parts[^1], out offsetMs);

            if (offsetMs > 0)
            {
                var targetSample = offsetMs * sampleRate / 1000L;
                var gap = targetSample - totalLen;
                if (gap > sampleRate / 4 && gap < sampleRate * 7200L) totalLen += gap;
            }
            chunks.Add((file, offsetMs, estSamples));
            totalLen += estSamples;
        }
        if (totalLen <= 0 || totalLen > int.MaxValue / 2) return [];

        // Pass 2: single allocation copy (cuts peak RAM ~50% on 2-hour meetings)
        var merged = new short[totalLen];
        var writePos = 0;
        foreach (var (file, offsetMs, _) in chunks)
        {
            short[] chunk;
            try { chunk = ReadWavPcm16Mono(file); }
            catch { continue; }
            if (chunk.Length == 0) continue;

            if (offsetMs > 0)
            {
                var targetSample = (int)Math.Clamp(offsetMs * sampleRate / 1000L, 0, int.MaxValue);
                var gap = targetSample - writePos;
                if (gap > sampleRate / 4 && gap < sampleRate * 7200) writePos += gap;
            }
            if (writePos + chunk.Length > merged.Length)
            {
                Array.Resize(ref merged, writePos + chunk.Length);
            }
            Array.Copy(chunk, 0, merged, writePos, chunk.Length);
            writePos += chunk.Length;
        }

        if (writePos != merged.Length) Array.Resize(ref merged, writePos);
        return merged;
    }

    private static string? _cachedFfmpegPath;
    private static bool _ffmpegSearched;

    /// <summary>
    /// Locates bundled ffmpeg beside the executable first (portable package), then PATH and standard WinGet directories.
    /// </summary>
    public static string? FindFfmpegPath()
    {
        if (_ffmpegSearched) return _cachedFfmpegPath;
        _ffmpegSearched = true;

        try
        {
            foreach (var bundled in new[]
            {
                Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"),
                Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe")
            })
            {
                if (File.Exists(bundled)) { _cachedFfmpegPath = bundled; return bundled; }
            }
        }
        catch { /* ignore */ }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (File.Exists(candidate)) { _cachedFfmpegPath = candidate; return candidate; }
            }
            catch { /* ignore malformed PATH entry */ }
        }

        try
        {
            var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var wingetPkgs = Path.Combine(localApp, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetPkgs))
            {
                var found = Directory.EnumerateFiles(wingetPkgs, "ffmpeg.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrEmpty(found)) { _cachedFfmpegPath = found; return found; }
            }
            var wingetLinks = Path.Combine(localApp, "Microsoft", "WinGet", "Links", "ffmpeg.exe");
            if (File.Exists(wingetLinks)) { _cachedFfmpegPath = wingetLinks; return wingetLinks; }
        }
        catch { /* ignore */ }

        return null;
    }

    /// <summary>
    /// Encodes 16 kHz mono int16 PCM to standard Ogg Opus (32 kbps default, keeps 3-7 kHz formants
    /// critical for female voices and speaker separation). Uses native ffmpeg libopus when available
    /// (~50x faster on 1-3h meetings) and falls back to pure C# Concentus. Writes atomically via .tmp.
    /// </summary>
    public static void EncodeOggOpus(
        short[] pcm16k,
        string outputPath,
        int bitrateBps = 32000,
        int inputSampleRate = TargetSampleRate)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        var tmpPath = outputPath + ".tmp";
        if (File.Exists(tmpPath)) { try { File.Delete(tmpPath); } catch { } }

        var ffmpeg = FindFfmpegPath();
        if (!string.IsNullOrEmpty(ffmpeg) && TryEncodeOggOpusViaFfmpeg(ffmpeg, pcm16k, tmpPath, bitrateBps, inputSampleRate))
        {
            File.Move(tmpPath, outputPath, overwrite: true);
            return;
        }
        if (File.Exists(tmpPath)) { try { File.Delete(tmpPath); } catch { } }

        var encoder = OpusCodecFactory.CreateEncoder(inputSampleRate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        encoder.Bitrate = bitrateBps;

        using (var outStream = File.Create(tmpPath))
        {
            var tags = new OpusTags();
            var ogg = new OpusOggWriteStream(encoder, outStream, tags, inputSampleRate);
            var frameSize = inputSampleRate * 20 / 1000; // 20 ms

            var offset = 0;
            while (offset < pcm16k.Length)
            {
                var count = Math.Min(frameSize, pcm16k.Length - offset);
                if (count == frameSize)
                {
                    ogg.WriteSamples(pcm16k, offset, count);
                }
                else
                {
                    var padded = new short[frameSize];
                    Array.Copy(pcm16k, offset, padded, 0, count);
                    ogg.WriteSamples(padded, 0, frameSize);
                }
                offset += count;
            }
            ogg.Finish();
        }
        File.Move(tmpPath, outputPath, overwrite: true);
    }

    private static bool TryEncodeOggOpusViaFfmpeg(
        string ffmpegPath,
        short[] pcm,
        string tmpOutputPath,
        int bitrateBps,
        int inputSampleRate)
    {
        try
        {
            var psi = new ProcessStartInfo(ffmpegPath)
            {
                ArgumentList =
                {
                    "-hide_banner", "-loglevel", "error", "-y",
                    "-f", "s16le", "-ar", inputSampleRate.ToString(), "-ac", "1", "-i", "pipe:0",
                    "-c:a", "libopus", "-b:a", bitrateBps.ToString(), "-vbr", "on", "-application", "voip",
                    "-f", "ogg", tmpOutputPath
                },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;

            var stderrTask = proc.StandardError.ReadToEndAsync();
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();

            var chunkBytes = new byte[65536];
            var chunkSamples = chunkBytes.Length / 2;
            var baseStream = proc.StandardInput.BaseStream;
            for (var offset = 0; offset < pcm.Length; offset += chunkSamples)
            {
                var count = Math.Min(chunkSamples, pcm.Length - offset);
                var byteCount = count * 2;
                Buffer.BlockCopy(pcm, offset * 2, chunkBytes, 0, byteCount);
                baseStream.Write(chunkBytes, 0, byteCount);
            }
            baseStream.Flush();
            proc.StandardInput.Close();

            proc.WaitForExit(120_000);
            _ = stderrTask.GetAwaiter().GetResult();
            _ = stdoutTask.GetAwaiter().GetResult();
            return proc.HasExited && proc.ExitCode == 0 && File.Exists(tmpOutputPath) && new FileInfo(tmpOutputPath).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Converts WAV to lossless FLAC using ffmpeg if installed (cuts cloud upload bandwidth ~50%
    /// and avoids Groq's 25 MB upload limit without losing audio quality). Falls back to WAV path.
    /// Reuses existing valid FLAC on checkpoint resume.
    /// </summary>
    public static async Task<(string Path, string MimeType)> ConvertToFlacIfAvailableAsync(
        string wavPath,
        CancellationToken ct = default)
    {
        var flacPath = Path.ChangeExtension(wavPath, ".flac");
        if (File.Exists(flacPath) && new FileInfo(flacPath).Length > 0)
        {
            return (flacPath, "audio/flac");
        }
        var ffmpeg = FindFfmpegPath();
        if (string.IsNullOrEmpty(ffmpeg)) return (wavPath, "audio/wav");

        var tmpFlac = flacPath + ".tmp";
        try
        {
            var psi = new ProcessStartInfo(ffmpeg)
            {
                ArgumentList = { "-hide_banner", "-loglevel", "error", "-y", "-i", wavPath, "-c:a", "flac", "-compression_level", "5", "-f", "flac", tmpFlac },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return (wavPath, "audio/wav");
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            await Task.WhenAll(errTask, outTask);
            if (proc.ExitCode == 0 && File.Exists(tmpFlac) && new FileInfo(tmpFlac).Length > 0)
            {
                File.Move(tmpFlac, flacPath, overwrite: true);
                return (flacPath, "audio/flac");
            }
        }
        catch
        {
            if (File.Exists(tmpFlac)) { try { File.Delete(tmpFlac); } catch { } }
        }
        return (wavPath, "audio/wav");
    }

    /// <summary>
    /// Encodes a WAV file directly to 32 kbps Ogg Opus via ffmpeg (~0.4s per 5-min chunk),
    /// falling back to managed PCM read + EncodeOggOpus. Atomic via .tmp.
    /// </summary>
    public static bool EncodeWavFileToOpus(string wavPath, string opusPath, int bitrateBps = 32000)
    {
        if (File.Exists(opusPath) && new FileInfo(opusPath).Length > 0) return true;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(opusPath))!);
        var tmpPath = opusPath + ".tmp";
        if (File.Exists(tmpPath)) { try { File.Delete(tmpPath); } catch { } }

        var ffmpeg = FindFfmpegPath();
        if (!string.IsNullOrEmpty(ffmpeg))
        {
            try
            {
                var psi = new ProcessStartInfo(ffmpeg)
                {
                    ArgumentList =
                    {
                        "-hide_banner", "-loglevel", "error", "-y",
                        "-i", wavPath,
                        "-c:a", "libopus", "-b:a", bitrateBps.ToString(), "-vbr", "on", "-application", "voip",
                        "-f", "ogg", tmpPath
                    },
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };
                using var proc = Process.Start(psi);
                if (proc is not null)
                {
                    var errTask = proc.StandardError.ReadToEndAsync();
                    var outTask = proc.StandardOutput.ReadToEndAsync();
                    proc.WaitForExit(60_000);
                    _ = errTask.GetAwaiter().GetResult();
                    _ = outTask.GetAwaiter().GetResult();
                    if (proc.HasExited && proc.ExitCode == 0 && File.Exists(tmpPath) && new FileInfo(tmpPath).Length > 0)
                    {
                        File.Move(tmpPath, opusPath, overwrite: true);
                        return true;
                    }
                }
            }
            catch { /* fall back below */ }
            if (File.Exists(tmpPath)) { try { File.Delete(tmpPath); } catch { } }
        }

        try
        {
            var pcm = ReadWavPcm16Mono(wavPath);
            if (pcm.Length == 0) return false;
            EncodeOggOpus(pcm, opusPath, bitrateBps);
            return File.Exists(opusPath) && new FileInfo(opusPath).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Concatenates pre-encoded Ogg Opus chunk files into a single seamless Ogg Opus file using
    /// ffmpeg stream copy (< 0.3s for 2 hours, zero re-encoding). Atomic via .tmp.
    /// </summary>
    public static bool ConcatOggOpusCopy(IReadOnlyList<string> opusPartPaths, string outputPath)
    {
        var valid = opusPartPaths.Where(p => File.Exists(p) && new FileInfo(p).Length > 0).ToList();
        if (valid.Count == 0) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        var tmpOut = outputPath + ".tmp";
        if (File.Exists(tmpOut)) { try { File.Delete(tmpOut); } catch { } }

        if (valid.Count == 1)
        {
            File.Copy(valid[0], tmpOut, overwrite: true);
            File.Move(tmpOut, outputPath, overwrite: true);
            return true;
        }

        var ffmpeg = FindFfmpegPath();
        if (string.IsNullOrEmpty(ffmpeg)) return false;

        var listPath = outputPath + ".concat.txt";
        try
        {
            var lines = valid.Select(p => $"file '{Path.GetFullPath(p).Replace("'", "'\\''")}'");
            File.WriteAllLines(listPath, lines);

            var psi = new ProcessStartInfo(ffmpeg)
            {
                ArgumentList =
                {
                    "-hide_banner", "-loglevel", "error", "-y",
                    "-f", "concat", "-safe", "0", "-i", listPath,
                    "-c", "copy", "-f", "ogg", tmpOut
                },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            var errTask = proc.StandardError.ReadToEndAsync();
            var outTask = proc.StandardOutput.ReadToEndAsync();
            proc.WaitForExit(60_000);
            _ = errTask.GetAwaiter().GetResult();
            _ = outTask.GetAwaiter().GetResult();
            if (proc.HasExited && proc.ExitCode == 0 && File.Exists(tmpOut) && new FileInfo(tmpOut).Length > 0)
            {
                File.Move(tmpOut, outputPath, overwrite: true);
                return true;
            }
        }
        catch
        {
            if (File.Exists(tmpOut)) { try { File.Delete(tmpOut); } catch { } }
        }
        finally
        {
            if (File.Exists(listPath)) { try { File.Delete(listPath); } catch { } }
        }
        return false;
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
        out bool hardCut)
    {
        hardCut = false;
        if (chunkElapsedMs < softMs)
        {
            silenceAccumMs = 0;
            return false;
        }
        if (chunkElapsedMs >= hardMs)
        {
            silenceAccumMs = 0;
            hardCut = true;
            return true;
        }
        if (frameRms < silenceThreshold)
        {
            silenceAccumMs += Math.Max(1, frameDurationMs);
            if (silenceAccumMs >= silenceHoldMs)
            {
                silenceAccumMs = 0;
                return true;
            }
        }
        else
        {
            silenceAccumMs = 0;
        }
        return false;
    }

    /// <summary>
    /// Creates an HttpClient whose SocketsHttpHandler prefers IPv4 (with automatic IPv6 fallback).
    /// Avoids throttled IPv6 routes to *.workers.dev (measured 4-8x faster upload throughput on IPv4).
    /// </summary>
    public static HttpClient CreatePreferredIpv4HttpClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 8,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectCallback = async (ctx, ct) =>
            {
                var addrs = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
                var ordered = addrs
                    .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                    .ToArray();
                Exception? lastErr = null;
                foreach (var ip in ordered)
                {
                    var sock = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await sock.ConnectAsync(ip, ctx.DnsEndPoint.Port, ct);
                        return new NetworkStream(sock, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        sock.Dispose();
                        lastErr = ex;
                    }
                }
                throw lastErr ?? new SocketException((int)SocketError.HostNotFound);
            }
        };
        return new HttpClient(handler, disposeHandler: true) { Timeout = timeout };
    }
}
