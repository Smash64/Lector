using System.Globalization;
using System.Text;

namespace Lector.Core;

public sealed class ChatTitleService(IAiProvider provider, IConversationRepository repository)
{
    private const int MaximumInputLength = 2400;
    private const int MaximumReplyLength = 512;
    private const int MaximumTitleElements = 48;
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(14);

    public async Task<bool> TryGenerateAsync(ChatMessage firstMessage, ChatMessage answer, string? responseLanguage,
        string? modelId, CancellationToken ct = default)
    {
        if (firstMessage.Role != ChatRole.User || answer.Role != ChatRole.Assistant ||
            firstMessage.ConversationId != answer.ConversationId)
            return false;

        var question = Excerpt(firstMessage.Text);
        var response = Excerpt(answer.Text);
        if (question.Length == 0 && response.Length == 0)
            return false;
        if (!await repository.TryClaimAutomaticTitleAsync(firstMessage, ct).ConfigureAwait(false))
            return false;

        if (question.Length == 0)
            question = "The reader sent an attachment.";
        IReadOnlyList<AiChatTurn> history = response.Length == 0
            ? [new(ChatRole.User, question)]
            : [new(ChatRole.User, question), new(ChatRole.Assistant, response)];
        var input = new AiRequest("title", question, Image: null, PreviewConfirmed: true)
        {
            History = history,
            ModelId = modelId,
            ResponseLanguage = responseLanguage
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ReplyTimeout);
        var output = new StringBuilder();
        try
        {
            await foreach (var delta in provider.StreamResponseAsync(input, timeout.Token)
                .WithCancellation(timeout.Token).ConfigureAwait(false))
            {
                if (delta.Text.Length > MaximumReplyLength - output.Length)
                    return false;
                output.Append(delta.Text);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }

        var title = CleanTitle(output.ToString());
        return title is not null &&
            await repository.TrySetAutomaticTitleAsync(firstMessage, title, ct).ConfigureAwait(false);
    }

    private static string Excerpt(string text)
    {
        var trimmed = text.AsSpan().Trim();
        if (trimmed.Length <= MaximumInputLength)
            return trimmed.ToString();

        var length = MaximumInputLength - (char.IsHighSurrogate(trimmed[MaximumInputLength - 1]) ? 1 : 0);
        return trimmed[..length].ToString();
    }

    private static string? CleanTitle(string text)
    {
        var title = text.Trim().TrimStart('#').Trim();
        foreach (var (start, end) in new[] { ("**", "**"), ("\"", "\""), ("“", "”"), ("「", "」") })
        {
            if (title.Length > start.Length + end.Length && title.StartsWith(start, StringComparison.Ordinal) &&
                title.EndsWith(end, StringComparison.Ordinal))
                title = title[start.Length..^end.Length].Trim();
        }
        if (title.Length == 0 || title.Any(char.IsControl))
            return null;

        var elements = StringInfo.ParseCombiningCharacters(title);
        return elements.Length > MaximumTitleElements
            ? title[..elements[MaximumTitleElements - 1]].TrimEnd() + "…"
            : title;
    }
}
