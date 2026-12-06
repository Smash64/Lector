using System.Text;

namespace Lector.Core;

public sealed class ChatImageUnavailableException() : IOException("A conversation image could not be loaded.");

public sealed class ChatResponseService(IAiProvider provider, IConversationRepository repository)
{
    public static bool HasSendableContent(ChatMessage message) =>
        !string.IsNullOrWhiteSpace(message.Text) || message.Attachments.Any(attachment => AiImage.SupportsMediaType(attachment.MediaType));

    public async Task<ChatMessage?> GenerateAsync(ChatMessage userMessage, string? responseLanguage,
        string? translationLanguage, IProgress<string> progress, CancellationToken ct,
        bool previousMessagesReviewed = false, IReadOnlySet<Guid>? previouslySent = null, string task = "chat",
        string? modelId = null, string? reasoningEffort = null)
    {
        ArgumentNullException.ThrowIfNull(userMessage);
        ArgumentNullException.ThrowIfNull(progress);
        ct.ThrowIfCancellationRequested();
        if (userMessage.Role != ChatRole.User || !HasSendableContent(userMessage))
            return null;

        var connection = await provider.GetStatusAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (connection != AiConnectionStatus.Connected)
            return null;

        var messages = await repository.GetMessagesAsync(userMessage.ConversationId, ct).ConfigureAwait(false);
        var history = new List<AiChatTurn>();
        var confirmed = false;
        foreach (var message in messages)
        {
            ct.ThrowIfCancellationRequested();
            if (message.ConversationId != userMessage.ConversationId)
                continue;

            if (message.Id == userMessage.Id)
            {
                if (message.Role != ChatRole.User || !string.Equals(message.Text, userMessage.Text, StringComparison.Ordinal))
                    return null;
                confirmed = true;
            }

            if (confirmed || previousMessagesReviewed || previouslySent?.Contains(message.Id) == true)
            {
                var images = message.Role == ChatRole.User && message.Attachments.Count > 0
                    ? await ReadImagesAsync(message, ct).ConfigureAwait(false)
                    : [];
                if (!string.IsNullOrWhiteSpace(message.Text) || images.Count > 0)
                {
                    var turn = new AiChatTurn(message.Role, message.Text);
                    history.Add(images.Count > 0 ? turn with { Images = images } : turn);
                }
                else if (confirmed)
                    return null;
            }
            if (confirmed)
                break;
        }

        ct.ThrowIfCancellationRequested();
        if (!confirmed)
            return null;

        var request = new AiRequest(task, userMessage.Text, Image: null, PreviewConfirmed: true)
        {
            History = history.ToArray(),
            ResponseLanguage = responseLanguage,
            TranslationLanguage = translationLanguage,
            ModelId = modelId,
            ReasoningEffort = reasoningEffort
        };

        var response = new StringBuilder();
        var attachments = new List<ChatAttachment>();
        await foreach (var delta in provider.StreamResponseAsync(request, ct).WithCancellation(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(delta.Text))
            {
                response.Append(delta.Text);
                progress.Report(response.ToString());
            }
            if (delta.Image is { Data.Length: > 0 } image && AiImage.SupportsMediaType(image.MediaType))
            {
                var mediaType = image.MediaType.ToLowerInvariant();
                attachments.Add(new ChatAttachment(Guid.NewGuid(), $"chatgpt-image-{attachments.Count + 1}.{mediaType[6..]}",
                    mediaType, image.Data, Text: null, Context: null));
            }
        }

        ct.ThrowIfCancellationRequested();
        var text = response.ToString();
        if (string.IsNullOrWhiteSpace(text) && attachments.Count == 0)
            return null;

        var messageToSave = new ChatMessage(Guid.NewGuid(), userMessage.ConversationId, ChatRole.Assistant,
            text, DateTimeOffset.UtcNow, attachments.ToArray());
        await repository.AppendMessageAsync(messageToSave, ct).ConfigureAwait(false);
        return messageToSave;
    }

    private async Task<IReadOnlyList<AiImage>> ReadImagesAsync(ChatMessage message, CancellationToken ct)
    {
        var images = new List<AiImage>();
        foreach (var reference in message.Attachments)
        {
            if (!AiImage.SupportsMediaType(reference.MediaType))
                continue;

            var image = reference.Data is null
                ? await repository.ReadAttachmentAsync(reference.Id, ct).ConfigureAwait(false)
                : reference;
            if (image?.Id != reference.Id || image.Data is not { Length: > 0 } data ||
                !string.Equals(image.MediaType, reference.MediaType, StringComparison.OrdinalIgnoreCase))
                throw new ChatImageUnavailableException();

            images.Add(new AiImage(image.MediaType.ToLowerInvariant(), data));
        }
        return images;
    }
}
