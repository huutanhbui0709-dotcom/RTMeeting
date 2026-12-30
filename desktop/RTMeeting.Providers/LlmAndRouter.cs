using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using RTMeeting.Core;

namespace RTMeeting.Providers;

public sealed class WorkersAiLlmEngine : ILlmEngine
{
    private readonly HttpClient _http;
    private readonly ISecretStore _secrets;
    private readonly LimitsConfig _cfg;

    public string Id => "workers_ai_llm";
    public bool AllowedForConfidential => true;

    public WorkersAiLlmEngine(HttpClient http, ISecretStore secrets, LimitsConfig cfg)
    {
        _http = http;
        _secrets = secrets;
        _cfg = cfg;
    }

    public bool IsAvailable() => !string.IsNullOrWhiteSpace(_secrets.Get("CLOUD_SESSION_TOKEN"));

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        var token = _secrets.Get("CLOUD_SESSION_TOKEN")
            ?? throw new InvalidOperationException("Missing CLOUD_SESSION_TOKEN.");

        var payload = new
        {
            stage = request.Stage is "extract" or "synthesize" or "verify" ? request.Stage : "synthesize",
            messages = request.Messages.Select(m => new { role = m.Role, content = m.Content }).ToArray(),
            max_tokens = request.MaxTokens
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_cfg.CloudApiBaseUrl.TrimEnd('/')}/api/ai/workers-ai/chat");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct);
        if ((int)resp.StatusCode == 429) throw new QuotaExceededException(Id, null);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"Workers AI LLM HTTP {(int)resp.StatusCode}: {body}");

        using var doc = JsonDocument.Parse(body);
        var model = doc.RootElement.TryGetProperty("model", out var m) ? m.GetString() ?? "" : "";
        var text = "";
        if (doc.RootElement.TryGetProperty("text", out var topText) && topText.ValueKind == JsonValueKind.String)
        {
            text = topText.GetString() ?? "";
        }
        else if (doc.RootElement.TryGetProperty("result", out var r))
        {
            if (r.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var mc) && mc.ValueKind == JsonValueKind.String)
            {
                text = mc.GetString() ?? "";
            }
            else if (r.TryGetProperty("response", out var rt) && rt.ValueKind == JsonValueKind.String)
            {
                text = rt.GetString() ?? "";
            }
        }
        return new LlmResponse(Id, model, text.Trim());
    }
}

public sealed class GroqLlmEngine : ILlmEngine
{
    private readonly HttpClient _http;
    private readonly ISecretStore _secrets;
    private readonly LimitsConfig _cfg;

    public string Id => "groq_gpt_oss_120b";
    public bool AllowedForConfidential => false;

    public GroqLlmEngine(HttpClient http, ISecretStore secrets, LimitsConfig cfg)
    {
        _http = http;
        _secrets = secrets;
        _cfg = cfg;
    }

    public bool IsAvailable() => !string.IsNullOrWhiteSpace(_secrets.Get("GROQ_API_KEY"));

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        if (request.IsConfidential)
            throw new InvalidOperationException("Groq LLM is forbidden in Confidential meeting mode.");

        var apiKey = _secrets.Get("GROQ_API_KEY")
            ?? throw new InvalidOperationException("Missing GROQ_API_KEY.");

        var payload = new Dictionary<string, object>
        {
            ["model"] = _cfg.GroqLlmModel,
            ["messages"] = request.Messages.Select(m => new { role = m.Role, content = m.Content }).ToArray(),
            ["max_tokens"] = request.MaxTokens,
            ["temperature"] = 0.1
        };
        if (request.ExpectJson)
        {
            payload["response_format"] = new { type = "json_object" };
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, _cfg.GroqLlmEndpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct);
        if ((int)resp.StatusCode == 429) throw new QuotaExceededException(Id, resp.Headers.RetryAfter?.Delta);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"Groq LLM HTTP {(int)resp.StatusCode}: {body}");

        using var doc = JsonDocument.Parse(body);
        var text = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
        return new LlmResponse(Id, _cfg.GroqLlmModel, text);
    }
}

public sealed class GeminiLlmEngine : ILlmEngine
{
    private readonly HttpClient _http;
    private readonly ISecretStore _secrets;
    private readonly LimitsConfig _cfg;
    private readonly string _model;

    public string Id { get; }
    public bool AllowedForConfidential => false;

    public GeminiLlmEngine(HttpClient http, ISecretStore secrets, LimitsConfig cfg, string model, string id)
    {
        _http = http;
        _secrets = secrets;
        _cfg = cfg;
        _model = model;
        Id = id;
    }

    public bool IsAvailable() => !string.IsNullOrWhiteSpace(_secrets.Get("GEMINI_API_KEY"));

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        if (request.IsConfidential)
            throw new InvalidOperationException("Gemini LLM is forbidden in Confidential meeting mode.");

        var apiKey = _secrets.Get("GEMINI_API_KEY")
            ?? throw new InvalidOperationException("Missing GEMINI_API_KEY.");

        var prompt = string.Join("\n\n", request.Messages.Select(m => m.Content));
        var payload = new Dictionary<string, object>
        {
            ["model"] = _model,
            ["input"] = request.ExpectJson
                ? $"{prompt}\n\nQUAN TRỌNG: Chỉ trả về DUY NHẤT JSON hợp lệ, không thêm markdown hay văn bản nào khác."
                : prompt
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, _cfg.GeminiTranscribeEndpoint);
        req.Headers.Add("x-goog-api-key", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct);
        if ((int)resp.StatusCode == 429) throw new QuotaExceededException(Id, resp.Headers.RetryAfter?.Delta);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"Gemini LLM HTTP {(int)resp.StatusCode}: {body}");

        var text = ExtractResponseText(body);
        return new LlmResponse(Id, _model, text);
    }

    /// <summary>
    /// Extracts text from official /v1beta/interactions REST response (steps[].content[].text)
    /// with fallback to legacy outputs[].
    /// </summary>
    public static string ExtractResponseText(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var sb = new StringBuilder();

        if (doc.RootElement.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
        {
            foreach (var step in steps.EnumerateArray())
            {
                if (step.TryGetProperty("type", out var st) && st.ValueKind == JsonValueKind.String &&
                    st.GetString() != "model_output")
                    continue;
                if (step.TryGetProperty("content", out var contents) && contents.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in contents.EnumerateArray())
                    {
                        if (c.TryGetProperty("text", out var ctEl) && ctEl.ValueKind == JsonValueKind.String)
                            sb.Append(ctEl.GetString());
                    }
                }
            }
        }

        if (sb.Length == 0 && doc.RootElement.TryGetProperty("outputs", out var outputs) && outputs.ValueKind == JsonValueKind.Array)
        {
            foreach (var o in outputs.EnumerateArray())
            {
                if (o.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) sb.Append(t.GetString());
                if (o.TryGetProperty("content", out var contents) && contents.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in contents.EnumerateArray())
                    {
                        if (c.TryGetProperty("text", out var ctEl) && ctEl.ValueKind == JsonValueKind.String)
                            sb.Append(ctEl.GetString());
                    }
                }
            }
        }

        return sb.ToString().Trim();
    }
}

public sealed class OllamaLlmEngine : ILlmEngine
{
    private readonly HttpClient _http;
    private readonly LimitsConfig _cfg;

    public string Id => "ollama_local";
    public bool AllowedForConfidential => true;

    public OllamaLlmEngine(HttpClient http, LimitsConfig cfg)
    {
        _http = http;
        _cfg = cfg;
    }

    public bool IsAvailable() => _cfg.OllamaEnabled;

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        var payload = new
        {
            model = _cfg.OllamaModel,
            stream = false,
            format = request.ExpectJson ? "json" : null,
            messages = request.Messages.Select(m => new { role = m.Role, content = m.Content }).ToArray()
        };
        var endpoint = $"{_cfg.OllamaEndpoint.TrimEnd('/')}/api/chat";
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var text = doc.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
        return new LlmResponse(Id, _cfg.OllamaModel, text);
    }
}

/// <summary>
/// Routes STT & LLM calls strictly honoring IsConfidential (fail-closed),
/// enforcing a per-call timeout and per-run circuit breaker so an overloaded/429
/// engine is skipped immediately on subsequent stages instead of stalling for minutes.
/// </summary>
public sealed class ProviderRouter
{
    private readonly IReadOnlyList<ISttEngine> _sttEngines;
    private readonly IReadOnlyList<ILlmEngine> _llmEngines;
    private readonly Action<string> _log;
    private readonly TimeSpan _llmCallTimeout;
    private readonly HashSet<string> _trippedLlm = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _transientStrikes = new(StringComparer.OrdinalIgnoreCase);

    public ProviderRouter(
        IReadOnlyList<ISttEngine> sttEngines,
        IReadOnlyList<ILlmEngine> llmEngines,
        Action<string>? log = null,
        TimeSpan? llmCallTimeout = null)
    {
        _sttEngines = sttEngines;
        _llmEngines = llmEngines;
        _log = log ?? Console.Error.WriteLine;
        _llmCallTimeout = llmCallTimeout ?? TimeSpan.FromSeconds(30);
    }

    public List<ISttEngine> EligibleStt(bool isConfidential) =>
        _sttEngines
            .Where(e => e.IsAvailable() && (!isConfidential || e.AllowedForConfidential))
            .ToList();

    private void RecordTransientFailure(string engineId, string reason)
    {
        var strikes = _transientStrikes.GetValueOrDefault(engineId, 0) + 1;
        _transientStrikes[engineId] = strikes;
        if (strikes >= 2)
        {
            _trippedLlm.Add(engineId);
            _log($"[Router] {engineId} {reason} (tripped after {strikes} consecutive errors), failing over.");
        }
        else
        {
            _log($"[Router] {engineId} {reason} (strike {strikes}/2), failing over for this call.");
        }
    }

    public async Task<LlmResponse> CompleteWithFallbackAsync(LlmRequest request, CancellationToken ct)
    {
        var eligible = _llmEngines
            .Where(e => e.IsAvailable() &&
                        (!request.IsConfidential || e.AllowedForConfidential) &&
                        !_trippedLlm.Contains(e.Id))
            .ToList();

        Exception? lastErr = null;
        foreach (var engine in eligible)
        {
            // Allow 1 brief retry on transient 429/503/empty responses so a single blip during a 1-3h meeting
            // does not permanently knock out a healthy primary engine. Auth errors (401/403) trip immediately.
            var maxAttempts = engine.Id is "gemini_flash_lite" or "workers_ai_llm" ? 2 : 1;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                callCts.CancelAfter(_llmCallTimeout);
                try
                {
                    var resp = await engine.CompleteAsync(request, callCts.Token);
                    if (string.IsNullOrWhiteSpace(resp.Text))
                    {
                        if (attempt < maxAttempts)
                        {
                            _log($"[Router] {engine.Id} returned empty text for {request.Stage} (attempt {attempt}), retrying in 2000ms...");
                            await Task.Delay(2000, ct);
                            continue;
                        }
                        _log($"[Router] {engine.Id} returned empty text for {request.Stage}, failing over.");
                        lastErr = new InvalidDataException($"{engine.Id} returned empty response");
                        break;
                    }
                    _transientStrikes[engine.Id] = 0;
                    _log($"[Router] {request.Stage} ok via {engine.Id} ({resp.Model}) in {sw.ElapsedMilliseconds}ms");
                    return resp;
                }
                catch (QuotaExceededException ex)
                {
                    if (attempt < maxAttempts)
                    {
                        var waitMs = (int)Math.Clamp((ex.RetryAfter?.TotalMilliseconds ?? 6000), 2000, 12000);
                        _log($"[Router] {engine.Id} hit 429 (attempt {attempt}), waiting {waitMs}ms before retry...");
                        await Task.Delay(waitMs, ct);
                        continue;
                    }
                    _trippedLlm.Add(engine.Id);
                    _log($"[Router] {engine.Id} hit 429 (tripped for this run), failing over.");
                    lastErr = ex;
                    break;
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    RecordTransientFailure(engine.Id, $"timed out after {_llmCallTimeout.TotalSeconds:F0}s");
                    lastErr = new TimeoutException($"{engine.Id} timed out", ex);
                    break;
                }
                catch (HttpRequestException ex)
                {
                    var isAuthErr = ex.Message.Contains("HTTP 401") || ex.Message.Contains("HTTP 403");
                    var isTransient5xx = ex.Message.Contains("HTTP 503") || ex.Message.Contains("HTTP 502") || ex.Message.Contains("HTTP 500");
                    if (!isAuthErr && isTransient5xx && attempt < maxAttempts)
                    {
                        _log($"[Router] {engine.Id} transient 5xx (attempt {attempt}), retrying in 2500ms...");
                        await Task.Delay(2500, ct);
                        continue;
                    }
                    if (isAuthErr || !isTransient5xx)
                    {
                        _trippedLlm.Add(engine.Id);
                        _log($"[Router] {engine.Id} HTTP error (tripped for this run): {ex.Message}");
                    }
                    else
                    {
                        RecordTransientFailure(engine.Id, $"HTTP error ({ex.Message})");
                    }
                    lastErr = ex;
                    break;
                }
            }
        }

        throw lastErr ?? new InvalidOperationException("No eligible LLM engine configured.");
    }
}
