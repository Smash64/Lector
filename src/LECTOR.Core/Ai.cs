namespace Lector.Core;

public enum AiConnectionStatus { Unavailable, SignedOut, Connected }
public enum SentenceQuoteMode { Standard, Endpoints, Verbatim }
public enum AiRequestFailure
{
    Setup, Credentials, Balance, RateLimit, Model, ImageUnsupported, ImageTooLarge, InvalidImage, Network, Service, Interrupted
}

public sealed class AiProviderException(AiRequestFailure failure) : Exception(failure.ToString())
{
    public AiRequestFailure Failure { get; } = failure;
}

public sealed record AiModelInfo(string Id, string Name)
{
    public IReadOnlyList<string> ReasoningEfforts { get; init; } = [];
}
public sealed record AiImage(string MediaType, byte[] Data)
{
    public static bool SupportsMediaType(string mediaType) =>
        mediaType.ToLowerInvariant() is "image/png" or "image/jpeg" or "image/webp" or "image/gif";
}
public sealed record AiChatTurn(ChatRole Role, string Text)
{
    public IReadOnlyList<AiImage> Images { get; init; } = [];
}
public sealed record AiRequest(string Task, string Text, byte[]? Image, bool PreviewConfirmed)
{
    // Chat history includes the confirmed user turn. Text mirrors that turn for single-turn callers.
    public IReadOnlyList<AiChatTurn> History { get; init; } = [];
    public string? ResponseLanguage { get; init; }
    public string? TranslationLanguage { get; init; }
    public string? ModelId { get; init; }
    public string? ReasoningEffort { get; init; }
    public bool SentenceSection { get; init; }
    public SentenceQuoteMode SentenceQuotes { get; init; }
}
public sealed record AiStreamEvent(string Text, AiImage? Image = null)
{
    public string? ModelId { get; init; }
}

public interface IAiProvider
{
    string Name => "ChatGPT";
    bool UsesExtendedAnalysisDeadline => false;
    // Local CLI services retain their process limit. HTTP services may run the matrix
    // and both sides of an explicit pair together, without splitting more passages.
    bool SupportsThreeSentenceSections => false;
    Task<AiConnectionStatus> GetStatusAsync(CancellationToken ct);
    Task<IReadOnlyList<AiModelInfo>> GetModelsAsync(CancellationToken ct);

    // Yield text deltas or images and finish normally only when the response has completed successfully.
    // Report failed or interrupted streams by throwing.
    IAsyncEnumerable<AiStreamEvent> StreamResponseAsync(AiRequest request, CancellationToken ct);
    Task SignInAsync(CancellationToken ct);
    Task SignOutAsync(CancellationToken ct);
}
