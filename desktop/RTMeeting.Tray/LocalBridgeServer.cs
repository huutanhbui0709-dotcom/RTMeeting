using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RTMeeting.Core;

namespace RTMeeting.Tray;

/// <summary>
/// Lightweight loopback-only HTTP bridge (127.0.0.1) so the Sổ Họp web app running on this PC
/// can display & stream newly recorded meetings immediately from local disk (Local-First)
/// while RTMeeting.Worker transcribes, analyzes, and syncs to Cloudflare in the background.
/// Strict origin allowlist + Private Network Access headers + constant-time local token auth.
/// Consumes ~0% CPU when idle (blocks on OS IOCP GetContextAsync).
/// </summary>
internal sealed class LocalBridgeServer : IDisposable
{
    private static readonly HashSet<string> AllowedOrigins = new(StringComparer.OrdinalIgnoreCase)
    {
        "https://rtmeeting.samnach52.workers.dev",
        "http://localhost:5173",
        "http://127.0.0.1:5173",
        "http://localhost:8787",
        "http://127.0.0.1:8787"
    };

    private readonly App _app;
    private readonly Action<string> _log;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _tokenBytes;
    private Task? _loopTask;

    public int Port { get; private set; }
    public string Token { get; }
    public bool IsRunning { get; private set; }

    public LocalBridgeServer(App app, Action<string> log)
    {
        _app = app;
        _log = log;
        Token = LoadOrCreateBridgeToken();
        _tokenBytes = Encoding.UTF8.GetBytes(Token);
    }

    private static string LoadOrCreateBridgeToken()
    {
        var store = new WindowsCredentialStore();
        var existing = store.Get("LOCAL_BRIDGE_TOKEN");
        if (!string.IsNullOrWhiteSpace(existing) && existing.Length >= 32) return existing.Trim();
        var fresh = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        store.Set("LOCAL_BRIDGE_TOKEN", fresh);
        return fresh;
    }

    public bool Start(int preferredPort = 47821)
    {
        for (var p = preferredPort; p < preferredPort + 5; p++)
        {
            try
            {
                _listener.Prefixes.Clear();
                _listener.Prefixes.Add($"http://127.0.0.1:{p}/");
                _listener.Start();
                Port = p;
                IsRunning = true;
                _loopTask = Task.Run(() => ListenLoopAsync(_cts.Token));
                return true;
            }
            catch
            {
                // Port busy; try next loopback port
            }
        }
        _log("LocalBridgeServer failed to bind loopback port 47821..47825.");
        return false;
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                _log($"LocalBridge accept error: {ex.Message}");
                continue;
            }

            _ = Task.Run(() => HandleRequestAsync(ctx), ct);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var resp = ctx.Response;
        try
        {
            var origin = req.Headers["Origin"];
            if (!string.IsNullOrEmpty(origin))
            {
                if (!AllowedOrigins.Contains(origin))
                {
                    resp.StatusCode = 403;
                    resp.Close();
                    return;
                }
                resp.Headers["Access-Control-Allow-Origin"] = origin;
                resp.Headers["Access-Control-Allow-Private-Network"] = "true";
                resp.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
                resp.Headers["Access-Control-Allow-Headers"] = "X-Local-Token, Range, Content-Type";
                resp.Headers["Access-Control-Expose-Headers"] = "Content-Range, Accept-Ranges, Content-Length";
                resp.Headers["Vary"] = "Origin";
            }
            resp.Headers["X-Content-Type-Options"] = "nosniff";
            resp.Headers["Cache-Control"] = "private, no-store";

            if (string.Equals(req.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                resp.StatusCode = 204;
                resp.Close();
                return;
            }

            // Require constant-time local token check on every non-preflight request
            var supplied = req.Headers["X-Local-Token"] ?? req.QueryString["lt"];
            if (!IsValidToken(supplied))
            {
                await WriteJsonAsync(resp, 401, new { error = "Không có quyền truy cập cục bộ." });
                return;
            }

            var path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/');
            if (path == "/local/health" && req.HttpMethod == "GET")
            {
                await WriteJsonAsync(resp, 200, new
                {
                    ok = true,
                    pending_count = _app.PendingJobsCount,
                    is_recording = _app.IsRecordingNow
                });
                return;
            }

            if (path == "/local/meetings" && req.HttpMethod == "GET")
            {
                var items = BuildLocalMeetingsList();
                await WriteJsonAsync(resp, 200, new { items });
                return;
            }

            if (path.StartsWith("/local/meetings/", StringComparison.OrdinalIgnoreCase))
            {
                var rest = path["/local/meetings/".Length..];
                var parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0 || !Guid.TryParse(parts[0], out _))
                {
                    await WriteJsonAsync(resp, 400, new { error = "Mã cuộc họp không hợp lệ." });
                    return;
                }
                var meetingId = parts[0];

                if (parts.Length == 1 && req.HttpMethod == "GET")
                {
                    var detail = BuildLocalMeetingDetail(meetingId);
                    if (detail is null)
                    {
                        await WriteJsonAsync(resp, 404, new { error = "Không tìm thấy bản ghi cục bộ." });
                        return;
                    }
                    await WriteJsonAsync(resp, 200, detail);
                    return;
                }

                if (parts.Length == 2 && parts[1] == "audio" && req.HttpMethod == "GET")
                {
                    var ch = string.Equals(req.QueryString["ch"], "mic", StringComparison.OrdinalIgnoreCase) ? "mic" : "system";
                    await StreamLocalAudioAsync(req, resp, meetingId, ch);
                    return;
                }

                if (parts.Length == 2 && parts[1] == "retry" && req.HttpMethod == "POST")
                {
                    _ = _app.Dispatcher.BeginInvoke(() => _app.RetryPendingJobs());
                    await WriteJsonAsync(resp, 200, new { ok = true });
                    return;
                }
            }

            await WriteJsonAsync(resp, 404, new { error = "Không tìm thấy tài nguyên." });
        }
        catch (HttpListenerException) { /* client aborted stream */ }
        catch (IOException) { /* client closed connection mid-seek */ }
        catch (Exception ex)
        {
            _log($"LocalBridge error ({req.Url?.AbsolutePath}): {ex.Message}");
            try { await WriteJsonAsync(resp, 500, new { error = "Lỗi đọc dữ liệu cục bộ." }); } catch { }
        }
        finally
        {
            try { resp.Close(); } catch { }
        }
    }

    private bool IsValidToken(string? supplied)
    {
        if (string.IsNullOrEmpty(supplied)) return false;
        var bytes = Encoding.UTF8.GetBytes(supplied);
        return bytes.Length == _tokenBytes.Length && CryptographicOperations.FixedTimeEquals(bytes, _tokenBytes);
    }

    private List<object> BuildLocalMeetingsList()
    {
        var jobs = _app.GetLocalPendingJobs();
        var list = new List<object>(jobs.Count);
        foreach (var j in jobs.OrderByDescending(x => x.StartedAtUtc, StringComparer.Ordinal))
        {
            var outDir = Path.Combine(j.WorkDir, "out");
            var hasLiveOutput = File.Exists(Path.Combine(outDir, "transcript_preview.json")) ||
                                File.Exists(Path.Combine(outDir, "system.opus")) ||
                                File.Exists(Path.Combine(outDir, "live_extracts.json"));
            if (_app.IsRecordingNow && j.State == "recording" && !hasLiveOutput) continue;
            var progress = ReadProgress(outDir, j);
            var sysOpus = Path.Combine(outDir, "system.opus");
            var micOpus = Path.Combine(outDir, "mic.opus");
            long totalBytes = 0;
            var audioCount = 0;
            if (File.Exists(sysOpus)) { totalBytes += new FileInfo(sysOpus).Length; audioCount++; }
            if (File.Exists(micOpus)) { totalBytes += new FileInfo(micOpus).Length; audioCount++; }

            string? summaryShort = null;
            var analysisPath = Path.Combine(outDir, "analysis.json");
            if (File.Exists(analysisPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(analysisPath));
                    if (doc.RootElement.TryGetProperty("purpose", out var p) && p.ValueKind == JsonValueKind.String)
                        summaryShort = p.GetString();
                }
                catch { }
            }

            list.Add(new
            {
                id = j.MeetingId,
                title = j.Title,
                meeting_date = j.MeetingDateIso,
                started_at = j.StartedAtUtc,
                duration_ms = j.DurationMs,
                meeting_type = j.MeetingType,
                is_confidential = j.IsConfidential ? 1 : 0,
                status = "local_syncing",
                summary_short = summaryShort,
                audio_delete_after = (string?)null,
                deleted_at = (string?)null,
                my_role = "owner",
                total_bytes = totalBytes,
                audio_count = audioCount,
                local_only = true,
                local_stage = progress.Stage,
                local_label = progress.Label,
                local_percent = progress.Percent,
                local_error = progress.Error,
                has_local_audio = audioCount > 0,
                cloud_audio_uploaded = progress.CloudAudioUploaded
            });
        }
        return list;
    }

    private object? BuildLocalMeetingDetail(string meetingId)
    {
        var job = _app.GetLocalPendingJobs().FirstOrDefault(j => string.Equals(j.MeetingId, meetingId, StringComparison.OrdinalIgnoreCase));
        if (job is null) return null;

        var outDir = Path.Combine(job.WorkDir, "out");
        var progress = ReadProgress(outDir, job);

        var assets = new List<object>();
        var sysOpus = Path.Combine(outDir, "system.opus");
        var micOpus = Path.Combine(outDir, "mic.opus");
        long totalBytes = 0;
        if (File.Exists(sysOpus))
        {
            var len = new FileInfo(sysOpus).Length;
            totalBytes += len;
            assets.Add(new { kind = "audio_system", content_type = "audio/ogg", size_bytes = len, sha256 = "" });
        }
        if (File.Exists(micOpus))
        {
            var len = new FileInfo(micOpus).Length;
            totalBytes += len;
            assets.Add(new { kind = "audio_mic", content_type = "audio/ogg", size_bytes = len, sha256 = "" });
        }

        // Load full transcript.json if ready, else interim transcript_preview.json
        TranscriptDocument? tdoc = null;
        var tPath = Path.Combine(outDir, "transcript.json");
        var pPath = Path.Combine(outDir, "transcript_preview.json");
        var chosenTranscript = File.Exists(tPath) ? tPath : (File.Exists(pPath) ? pPath : null);
        if (chosenTranscript is not null)
        {
            try { tdoc = JsonSerializer.Deserialize<TranscriptDocument>(File.ReadAllText(chosenTranscript)); }
            catch { tdoc = null; }
        }

        var speakers = (tdoc?.Speakers ?? []).Select(s => new
        {
            id = s.Id,
            label_raw = s.Id,
            display_name = s.DisplayName,
            is_me = s.IsMe ? 1 : 0
        }).ToList();

        var segments = (tdoc?.Segments ?? []).Select(seg => new
        {
            id = $"local_seg_{seg.Seq}",
            seq = seg.Seq,
            channel = seg.Channel,
            speaker_id = seg.SpeakerId,
            start_ms = seg.StartMs,
            end_ms = seg.EndMs,
            text = seg.Text,
            is_uncertain = seg.IsUncertain ? 1 : 0,
            is_bookmarked = seg.IsBookmarked ? 1 : 0
        }).ToList();

        JsonElement? analysisEl = null;
        var actionItems = new List<object>();
        string? summaryShort = null;
        var analysisPath = Path.Combine(outDir, "analysis.json");
        if (File.Exists(analysisPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(analysisPath));
                analysisEl = doc.RootElement.Clone();
                if (analysisEl.Value.TryGetProperty("purpose", out var p) && p.ValueKind == JsonValueKind.String)
                    summaryShort = p.GetString();
                if (analysisEl.Value.TryGetProperty("action_items", out var acts) && acts.ValueKind == JsonValueKind.Array)
                {
                    var idx = 0;
                    foreach (var a in acts.EnumerateArray())
                    {
                        actionItems.Add(new
                        {
                            id = $"local_act_{++idx}",
                            title = a.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                            assignee_name = a.TryGetProperty("assignee_name", out var an) ? an.GetString() ?? "chưa nêu" : "chưa nêu",
                            due_date_iso = a.TryGetProperty("due_date_iso", out var dd) && dd.ValueKind == JsonValueKind.String ? dd.GetString() : null,
                            due_text_raw = a.TryGetProperty("due_text_raw", out var dt) ? dt.GetString() ?? "chưa nêu" : "chưa nêu",
                            priority = a.TryGetProperty("priority", out var pr) ? pr.GetString() ?? "medium" : "medium",
                            dependency = a.TryGetProperty("dependency", out var dp) && dp.ValueKind == JsonValueKind.String ? dp.GetString() : null,
                            evidence_start_ms = a.TryGetProperty("evidence_start_ms", out var es) && es.ValueKind == JsonValueKind.Number ? es.GetInt64() : 0,
                            evidence_end_ms = a.TryGetProperty("evidence_end_ms", out var ee) && ee.ValueKind == JsonValueKind.Number ? ee.GetInt64() : 0,
                            evidence_quote = a.TryGetProperty("evidence_quote", out var eq) ? eq.GetString() ?? "" : "",
                            status = "open"
                        });
                    }
                }
            }
            catch { analysisEl = null; }
        }
        else
        {
            // Progressive Local-First highlights while 5-min chunks are still streaming in
            var liveExtractsPath = Path.Combine(outDir, "live_extracts.json");
            if (File.Exists(liveExtractsPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(liveExtractsPath));
                    if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                    {
                        var topics = new List<object>();
                        foreach (var item in doc.RootElement.EnumerateArray())
                        {
                            var idx = item.TryGetProperty("chunk", out var c) ? c.GetInt32() : topics.Count + 1;
                            var txt = item.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                            var lines = txt.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                .Select(l => l.TrimStart('-', '*', '•', ' '))
                                .Where(l => !string.IsNullOrWhiteSpace(l))
                                .Take(8)
                                .ToArray();
                            if (lines.Length > 0)
                            {
                                topics.Add(new
                                {
                                    title = $"Tóm tắt nhanh đoạn {idx}",
                                    discussion = lines,
                                    decisions = Array.Empty<object>(),
                                    unresolved = Array.Empty<string>()
                                });
                            }
                        }
                        if (topics.Count > 0)
                        {
                            var previewObj = new
                            {
                                schema_version = 2,
                                meeting_type = job.MeetingType,
                                purpose = "Đang tổng hợp cuốn chiếu từng đoạn 5 phút (bản tổng kết đầy đủ sẽ chốt ngay khi kết thúc cuộc họp).",
                                key_conclusions = Array.Empty<object>(),
                                topics,
                                action_items = Array.Empty<object>(),
                                open_questions = Array.Empty<string>(),
                                risks_and_blockers = Array.Empty<string>(),
                                next_meeting = new { date_iso = (string?)null, date_text_raw = "chưa nêu" }
                            };
                            using var pdoc = JsonDocument.Parse(JsonSerializer.Serialize(previewObj));
                            analysisEl = pdoc.RootElement.Clone();
                        }
                    }
                }
                catch { }
            }
        }

        return new
        {
            meeting = new
            {
                id = job.MeetingId,
                title = job.Title,
                meeting_date = job.MeetingDateIso,
                started_at = job.StartedAtUtc,
                duration_ms = job.DurationMs,
                meeting_type = job.MeetingType,
                is_confidential = job.IsConfidential ? 1 : 0,
                status = "local_syncing",
                summary_short = summaryShort,
                audio_delete_after = (string?)null,
                deleted_at = (string?)null,
                my_role = "owner",
                total_bytes = totalBytes,
                audio_count = assets.Count,
                analysis = analysisEl,
                consent_confirmed_at = job.ConsentConfirmedAtUtc,
                local_only = true,
                local_stage = progress.Stage,
                local_label = progress.Label,
                local_percent = progress.Percent,
                local_error = progress.Error,
                has_local_audio = assets.Count > 0,
                cloud_audio_uploaded = progress.CloudAudioUploaded
            },
            speakers,
            segments,
            action_items = actionItems,
            assets,
            permissions = Array.Empty<object>()
        };
    }

    private async Task StreamLocalAudioAsync(HttpListenerRequest req, HttpListenerResponse resp, string meetingId, string ch)
    {
        var job = _app.GetLocalPendingJobs().FirstOrDefault(j => string.Equals(j.MeetingId, meetingId, StringComparison.OrdinalIgnoreCase));
        if (job is null)
        {
            resp.StatusCode = 404;
            return;
        }
        var filePath = Path.Combine(job.WorkDir, "out", ch == "mic" ? "mic.opus" : "system.opus");
        if (!File.Exists(filePath))
        {
            resp.StatusCode = 404;
            return;
        }

        var fi = new FileInfo(filePath);
        var total = fi.Length;
        resp.ContentType = "audio/ogg";
        resp.Headers["Accept-Ranges"] = "bytes";

        long start = 0;
        long end = total - 1;
        var isRange = false;

        var rangeHeader = req.Headers["Range"];
        if (!string.IsNullOrWhiteSpace(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var spec = rangeHeader["bytes=".Length..].Split(',')[0].Trim();
            var dash = spec.IndexOf('-');
            if (dash >= 0)
            {
                var startStr = spec[..dash].Trim();
                var endStr = spec[(dash + 1)..].Trim();
                if (string.IsNullOrEmpty(startStr) && long.TryParse(endStr, out var suffix) && suffix > 0)
                {
                    start = Math.Max(0, total - suffix);
                    end = total - 1;
                    isRange = true;
                }
                else if (long.TryParse(startStr, out var s))
                {
                    start = s;
                    if (!string.IsNullOrEmpty(endStr) && long.TryParse(endStr, out var e))
                        end = Math.Min(e, total - 1);
                    isRange = true;
                }
            }
        }

        if (start < 0 || start >= total || end < start)
        {
            resp.StatusCode = 416;
            resp.Headers["Content-Range"] = $"bytes */{total}";
            return;
        }

        var length = end - start + 1;
        resp.StatusCode = isRange ? 206 : 200;
        if (isRange)
        {
            resp.Headers["Content-Range"] = $"bytes {start}-{end}/{total}";
        }
        resp.ContentLength64 = length;

        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
        fs.Seek(start, SeekOrigin.Begin);
        var buf = new byte[65536];
        var remaining = length;
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buf.Length, remaining);
            var n = await fs.ReadAsync(buf.AsMemory(0, toRead));
            if (n <= 0) break;
            await resp.OutputStream.WriteAsync(buf.AsMemory(0, n));
            remaining -= n;
        }
    }

    private static LocalProgressInfo ReadProgress(string outDir, MeetingJob job)
    {
        var pPath = Path.Combine(outDir, "progress.json");
        if (File.Exists(pPath))
        {
            try
            {
                var info = JsonSerializer.Deserialize<LocalProgressInfo>(File.ReadAllText(pPath));
                if (info is not null) return info;
            }
            catch { }
        }

        var (stage, label, pct) = job.State switch
        {
            "deferred_battery" => ("deferred_battery", "Đang dùng pin — sẽ tự xử lý tiếp khi cắm sạc", 10),
            "retry_needed" => ("retry_needed", "Đã lưu trên máy — bấm Thử đồng bộ lại", 90),
            _ => ("queued", "Đang chờ xử lý trên máy...", 5)
        };
        return new LocalProgressInfo(job.MeetingId, stage, label, pct, DateTimeOffset.UtcNow.ToString("O"));
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, object payload)
    {
        resp.StatusCode = statusCode;
        resp.ContentType = "application/json; charset=utf-8";
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes);
    }

    public void Dispose()
    {
        IsRunning = false;
        try { _cts.Cancel(); } catch { }
        try { if (_listener.IsListening) _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        _cts.Dispose();
    }
}
