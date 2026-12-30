using System.Text.Json.Serialization;

namespace RTMeeting.Core;

public sealed record TimeSpanMs(
    [property: JsonPropertyName("start_ms")] long StartMs,
    [property: JsonPropertyName("end_ms")] long EndMs
);

public sealed record VadMapEntry(
    [property: JsonPropertyName("orig_start_ms")] long OrigStartMs,
    [property: JsonPropertyName("orig_end_ms")] long OrigEndMs,
    [property: JsonPropertyName("comp_start_ms")] long CompStartMs,
    [property: JsonPropertyName("comp_end_ms")] long CompEndMs
);

public sealed record TranscriptWord(
    [property: JsonPropertyName("w")] string Word,
    [property: JsonPropertyName("start_ms")] long StartMs,
    [property: JsonPropertyName("end_ms")] long EndMs,
    [property: JsonPropertyName("confidence")] double? Confidence = null
);

public sealed record TranscriptSegment(
    [property: JsonPropertyName("seq")] int Seq,
    [property: JsonPropertyName("channel")] string Channel,
    [property: JsonPropertyName("speaker_id")] string SpeakerId,
    [property: JsonPropertyName("start_ms")] long StartMs,
    [property: JsonPropertyName("end_ms")] long EndMs,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("confidence")] double? Confidence = null,
    [property: JsonPropertyName("is_uncertain")] bool IsUncertain = false,
    [property: JsonPropertyName("is_bookmarked")] bool IsBookmarked = false,
    [property: JsonPropertyName("engine_agreement")] double? EngineAgreement = null,
    [property: JsonPropertyName("words")] List<TranscriptWord>? Words = null
);

public sealed record SpeakerInfo(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("is_me")] bool IsMe = false
);

public sealed record SpeakerTurn(
    string SpeakerId,
    long StartMs,
    long EndMs,
    bool IsUncertain = false
);

public sealed record BookmarkEntry(
    [property: JsonPropertyName("at_ms")] long AtMs,
    [property: JsonPropertyName("note")] string Note
);

public sealed record SttEngineResult(
    string EngineId,
    List<TranscriptSegment> Segments,
    bool HasWordTimestamps
);

public sealed record AudioInput(
    string FilePath,
    string Channel,
    long DurationMs,
    string MimeType = "audio/flac"
);

public sealed record SttOptions(
    string LanguageHint = "vi",
    bool EnableDiarization = false,
    bool EnableWordTimestamps = true,
    IReadOnlyList<string>? CustomVocabulary = null,
    bool IsConfidential = false
);

public sealed record LlmMessage(string Role, string Content);

public sealed record LlmRequest(
    string Stage,
    IReadOnlyList<LlmMessage> Messages,
    int MaxTokens = 1800,
    bool ExpectJson = true,
    bool IsConfidential = false
);

public sealed record LlmResponse(string EngineId, string Model, string Text);

public sealed record MeetingJob(
    string MeetingId,
    string Title,
    string MeetingDateIso,
    string StartedAtUtc,
    string MeetingType,
    bool IsConfidential,
    string? ConsentConfirmedAtUtc,
    string? ConsentChannel,
    bool MicEnabledAny,
    long DurationMs,
    string WorkDir,
    List<TimeSpanMs> MicActiveSpans,
    List<BookmarkEntry> Bookmarks,
    string State
);

public sealed record PresignedTarget(
    string ReservationId,
    string R2Key,
    string Url,
    Dictionary<string, string> Headers
);

public sealed record TranscriptDocument(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("meeting_id")] string MeetingId,
    [property: JsonPropertyName("duration_ms")] long DurationMs,
    [property: JsonPropertyName("sample_rate")] int SampleRate,
    [property: JsonPropertyName("mic_active_spans")] List<TimeSpanMs> MicActiveSpans,
    [property: JsonPropertyName("bookmarks")] List<BookmarkEntry> Bookmarks,
    [property: JsonPropertyName("engines_used")] List<string> EnginesUsed,
    [property: JsonPropertyName("vad_time_map")] Dictionary<string, List<VadMapEntry>> VadTimeMap,
    [property: JsonPropertyName("speakers")] List<SpeakerInfo> Speakers,
    [property: JsonPropertyName("segments")] List<TranscriptSegment> Segments
);

public sealed record CaptureSettings(
    bool AutoRecord = false,
    bool EnableRingBuffer = true,
    bool DefaultMicEnabled = true,
    bool ContinuousMicListen = false,
    int SilencePromptSeconds = 120,
    int AudioRetentionDays = 30,
    bool PauseOnBattery = true,
    string? PreferredMicDeviceId = null,
    string? PreferredRenderDeviceId = null,
    List<string>? AllowApps = null,
    List<string>? BlockApps = null,
    Dictionary<string, bool>? AppMicPreferences = null,
    bool StartWithWindows = true
);

public sealed record LocalProgressInfo(
    [property: JsonPropertyName("meeting_id")] string MeetingId,
    [property: JsonPropertyName("stage")] string Stage,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("percent")] int Percent,
    [property: JsonPropertyName("updated_at")] string UpdatedAt,
    [property: JsonPropertyName("has_system_audio")] bool HasSystemAudio = false,
    [property: JsonPropertyName("has_mic_audio")] bool HasMicAudio = false,
    [property: JsonPropertyName("segments_count")] int SegmentsCount = 0,
    [property: JsonPropertyName("has_analysis")] bool HasAnalysis = false,
    [property: JsonPropertyName("cloud_audio_uploaded")] bool CloudAudioUploaded = false,
    [property: JsonPropertyName("error")] string? Error = null
);

public sealed record UploadedAssetRecord(
    [property: JsonPropertyName("reservation_id")] string ReservationId,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("r2_key")] string R2Key,
    [property: JsonPropertyName("content_type")] string ContentType,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("size_bytes")] long SizeBytes
);
