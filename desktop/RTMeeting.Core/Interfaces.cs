namespace RTMeeting.Core;

public interface ISttEngine
{
    string Id { get; }
    bool IsLocal { get; }
    bool AllowedForConfidential { get; }
    bool IsAvailable();
    Task<SttEngineResult> TranscribeAsync(AudioInput input, SttOptions options, CancellationToken ct);
}

public interface IDiarizationEngine
{
    string Id { get; }
    bool AllowedForConfidential { get; }
    bool IsAvailable();
    Task<IReadOnlyList<SpeakerTurn>> DiarizeAsync(AudioInput input, int? numSpeakersHint, CancellationToken ct);
}

public interface ILlmEngine
{
    string Id { get; }
    bool AllowedForConfidential { get; }
    bool IsAvailable();
    Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct);
}

public interface IBlobStorageClient
{
    Task<PresignedTarget> RequestUploadUrlAsync(
        string meetingId,
        string kind,
        long sizeBytes,
        string contentType,
        string sha256,
        string ext,
        CancellationToken ct);

    Task UploadFileAsync(PresignedTarget target, string localPath, string contentType, CancellationToken ct);
}

public interface ISecretStore
{
    string? Get(string name);
    void Set(string name, string value);
    void Delete(string name);
}
