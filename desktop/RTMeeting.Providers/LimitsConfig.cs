using System.Text.Json;

namespace RTMeeting.Providers;

public sealed class LimitsConfig
{
    public string GeminiTranscribeModel { get; set; } = "gemini-transcribe-1";
    public string GeminiTranscribeEndpoint { get; set; } = "https://generativelanguage.googleapis.com/v1beta/interactions";
    public int GeminiDiarizationMaxMinutes { get; set; } = 12;
    public int GeminiDiarizationOverlapMinutes { get; set; } = 2;

    public string GroqWhisperModel { get; set; } = "whisper-large-v3";
    public string GroqWhisperEndpoint { get; set; } = "https://api.groq.com/openai/v1/audio/transcriptions";
    public long GroqMaxFileBytes { get; set; } = 25_000_000;
    public int GroqTargetChunkSeconds { get; set; } = 240;

    public string GeminiLlmPrimary { get; set; } = "gemini-helium";
    public string GeminiLlmFallback { get; set; } = "gemini-3.5-flash-lite";
    public string GroqLlmModel { get; set; } = "openai/gpt-oss-120b";
    public string GroqLlmEndpoint { get; set; } = "https://api.groq.com/openai/v1/chat/completions";
    public int GroqMaxChunkViWords { get; set; } = 1300;

    public bool GipformerEnabled { get; set; } = true;
    public string GipformerModelDir { get; set; } = "models/gipformer1.5-68M-rnnt";
    public string SileroVadModelPath { get; set; } = "models/silero_vad.onnx";
    public string LocalPyannoteModel { get; set; } = "models/sherpa-onnx-pyannote-segmentation-3-0/model.onnx";
    public string LocalEmbeddingModel { get; set; } = "models/3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx";
    public string OllamaEndpoint { get; set; } = "http://127.0.0.1:11434";
    public string OllamaModel { get; set; } = "qwen2.5:7b";
    public bool OllamaEnabled { get; set; }

    public string CloudApiBaseUrl { get; set; } = "https://rtmeeting.samnach52.workers.dev";

    public static LimitsConfig LoadFromFile(string path)
    {
        var cfg = new LimitsConfig();
        if (!File.Exists(path)) return cfg;

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (doc.RootElement.TryGetProperty("cloud_api_base_url", out var apiUrl))
            cfg.CloudApiBaseUrl = apiUrl.GetString() ?? cfg.CloudApiBaseUrl;
        if (doc.RootElement.TryGetProperty("audio", out var audio) &&
            audio.TryGetProperty("silero_vad_model", out var svm))
            cfg.SileroVadModelPath = svm.GetString() ?? cfg.SileroVadModelPath;

        if (doc.RootElement.TryGetProperty("engines", out var engines))
        {
            if (engines.TryGetProperty("stt", out var stt))
            {
                if (stt.TryGetProperty("gipformer", out var gip))
                {
                    if (gip.TryGetProperty("enabled", out var ge) && (ge.ValueKind == JsonValueKind.True || ge.ValueKind == JsonValueKind.False))
                        cfg.GipformerEnabled = ge.GetBoolean();
                    if (gip.TryGetProperty("model_dir", out var md))
                        cfg.GipformerModelDir = md.GetString() ?? cfg.GipformerModelDir;
                }

                if (stt.TryGetProperty("gemini_transcribe", out var gt))
                {
                    if (gt.TryGetProperty("model", out var m)) cfg.GeminiTranscribeModel = m.GetString() ?? cfg.GeminiTranscribeModel;
                    if (gt.TryGetProperty("api_endpoint", out var ep)) cfg.GeminiTranscribeEndpoint = ep.GetString() ?? cfg.GeminiTranscribeEndpoint;
                    if (gt.TryGetProperty("diarization_max_minutes", out var dm)) cfg.GeminiDiarizationMaxMinutes = dm.GetInt32();
                    if (gt.TryGetProperty("diarization_overlap_minutes", out var ov)) cfg.GeminiDiarizationOverlapMinutes = ov.GetInt32();
                }

                if (stt.TryGetProperty("groq_whisper", out var gw))
                {
                    if (gw.TryGetProperty("model", out var m)) cfg.GroqWhisperModel = m.GetString() ?? cfg.GroqWhisperModel;
                    if (gw.TryGetProperty("api_endpoint", out var ep)) cfg.GroqWhisperEndpoint = ep.GetString() ?? cfg.GroqWhisperEndpoint;
                    if (gw.TryGetProperty("max_file_bytes", out var mb)) cfg.GroqMaxFileBytes = mb.GetInt64();
                    if (gw.TryGetProperty("target_chunk_seconds", out var tc)) cfg.GroqTargetChunkSeconds = tc.GetInt32();
                }
            }

            if (engines.TryGetProperty("diarization", out var diar))
            {
                if (diar.TryGetProperty("local_pyannote_model", out var pm)) cfg.LocalPyannoteModel = pm.GetString() ?? cfg.LocalPyannoteModel;
                if (diar.TryGetProperty("local_embedding_model", out var em)) cfg.LocalEmbeddingModel = em.GetString() ?? cfg.LocalEmbeddingModel;
            }

            if (engines.TryGetProperty("llm", out var llm))
            {
                if (llm.TryGetProperty("gemini_primary", out var gp) && gp.TryGetProperty("model", out var gm))
                    cfg.GeminiLlmPrimary = gm.GetString() ?? cfg.GeminiLlmPrimary;
                if (llm.TryGetProperty("gemini_fallback", out var gf) && gf.TryGetProperty("model", out var gfm))
                    cfg.GeminiLlmFallback = gfm.GetString() ?? cfg.GeminiLlmFallback;
                if (llm.TryGetProperty("groq_fallback", out var gr))
                {
                    if (gr.TryGetProperty("model", out var m)) cfg.GroqLlmModel = m.GetString() ?? cfg.GroqLlmModel;
                    if (gr.TryGetProperty("api_endpoint", out var ep)) cfg.GroqLlmEndpoint = ep.GetString() ?? cfg.GroqLlmEndpoint;
                    if (gr.TryGetProperty("max_chunk_vi_words", out var w)) cfg.GroqMaxChunkViWords = w.GetInt32();
                }
                if (llm.TryGetProperty("ollama_local", out var ol))
                {
                    if (ol.TryGetProperty("enabled", out var en)) cfg.OllamaEnabled = en.GetBoolean();
                    if (ol.TryGetProperty("endpoint", out var ep)) cfg.OllamaEndpoint = ep.GetString() ?? cfg.OllamaEndpoint;
                    if (ol.TryGetProperty("model", out var m)) cfg.OllamaModel = m.GetString() ?? cfg.OllamaModel;
                }
            }
        }

        // Resolve relative model paths against the directory containing limits.config.json (or AppContext.BaseDirectory)
        // so portable bundles work even when launched by Windows Startup (CWD = C:\Windows\System32).
        var baseDir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? AppContext.BaseDirectory;
        cfg.GipformerModelDir = ResolveRelativePath(cfg.GipformerModelDir, baseDir);
        cfg.SileroVadModelPath = ResolveRelativePath(cfg.SileroVadModelPath, baseDir);
        cfg.LocalPyannoteModel = ResolveRelativePath(cfg.LocalPyannoteModel, baseDir);
        cfg.LocalEmbeddingModel = ResolveRelativePath(cfg.LocalEmbeddingModel, baseDir);

        if (!File.Exists(cfg.SileroVadModelPath) && !string.IsNullOrWhiteSpace(cfg.GipformerModelDir))
        {
            var modelsRoot = Path.GetDirectoryName(cfg.GipformerModelDir.TrimEnd('\\', '/'));
            if (!string.IsNullOrWhiteSpace(modelsRoot))
            {
                var sibling = Path.Combine(modelsRoot, "silero_vad.onnx");
                if (File.Exists(sibling)) cfg.SileroVadModelPath = sibling;
            }
        }

        return cfg;
    }

    private static string ResolveRelativePath(string rawPath, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || Path.IsPathRooted(rawPath)) return rawPath;
        var normalized = rawPath.Replace('/', Path.DirectorySeparatorChar);
        var besideConfig = Path.GetFullPath(Path.Combine(baseDir, normalized));
        if (File.Exists(besideConfig) || Directory.Exists(besideConfig)) return besideConfig;
        var besideApp = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, normalized));
        if (File.Exists(besideApp) || Directory.Exists(besideApp)) return besideApp;
        return besideConfig;
    }
}
