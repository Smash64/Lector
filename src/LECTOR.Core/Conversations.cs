namespace Lector.Core;

public enum ChatRole { User, Assistant }

public sealed record ChatConversation(Guid Id, string Title, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, bool IsArchived)
{
    public string? Preview { get; init; }
    public string? Category { get; init; }
}

public sealed record ChatContext(string Method, string? ProcessName, string? WindowTitle,
    DateTimeOffset CapturedAt, string? SourceUri = null);

public sealed record ChatAttachment(Guid Id, string Name, string MediaType, byte[]? Data,
    string? Text, ChatContext? Context);

public sealed record ChatMessage(Guid Id, Guid ConversationId, ChatRole Role, string Text,
    DateTimeOffset CreatedAt, IReadOnlyList<ChatAttachment> Attachments);

public sealed record ConversationCategory(Guid Id, string Name);

public interface IConversationArchiveRepository
{
    Task<IReadOnlyList<ConversationCategory>> ListCategoriesAsync();
    Task<ConversationCategory> CreateCategoryAsync(string name);
    Task RenameCategoryAsync(Guid id, string name);
    Task DeleteCategoryAsync(Guid id);
    Task SetCategoryAsync(IReadOnlyList<Guid> conversationIds, Guid? categoryId);
}

public interface IConversationRepository
{
    Task InitializeAsync(CancellationToken ct = default);
    Task<IReadOnlyList<ChatConversation>> ListAsync(string query, bool? archived, CancellationToken ct = default);
    Task<ChatConversation?> GetAsync(Guid id, CancellationToken ct = default);
    Task<ChatConversation> CreateAsync(CancellationToken ct = default);
    Task<ChatConversation> StartConversationAsync(ChatMessage firstMessage, bool generateTitle = false, CancellationToken ct = default);
    Task RenameAsync(Guid id, string title, CancellationToken ct = default);
    Task SetCategoryAsync(Guid id, string? category, CancellationToken ct = default);
    Task<bool> TryClaimAutomaticTitleAsync(ChatMessage firstMessage, CancellationToken ct = default);
    Task<bool> TrySetAutomaticTitleAsync(ChatMessage firstMessage, string title, CancellationToken ct = default);
    Task SetArchivedAsync(Guid id, bool archived, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
    Task DeleteManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    // History includes attachment labels and source metadata. Load attachment contents by ID when needed.
    Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(Guid id, CancellationToken ct = default);
    Task<ChatConversation> AppendMessageAsync(ChatMessage message, CancellationToken ct = default);
    Task<ChatConversation> EditLastUserMessageAsync(Guid conversationId, Guid messageId, string text, CancellationToken ct = default);
    Task<ChatAttachment?> ReadAttachmentAsync(Guid id, CancellationToken ct = default);
}
