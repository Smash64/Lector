using System.Runtime.CompilerServices;
using Lector.Core;

namespace Lector.Core.Tests;

public sealed class ChatResponseServiceTests
{
    [Fact]
    public async Task TitleGenerationUsesOnlyTwoBoundedTextExcerptsAndDoesNotSaveAnotherTurn()
    {
        var id = Guid.NewGuid();
        var anchor = Message(id, ChatRole.User, new string('a', 3000)) with
        {
            Attachments = [new ChatAttachment(Guid.NewGuid(), "Page.png", "image/png", [1], null, null)]
        };
        var answer = Message(id, ChatRole.Assistant, "Some answer");
        var provider = new Provider(AiConnectionStatus.Connected, "## **", "Test title**\n");
        var repository = new Repository(anchor, answer) { TitleCanBeClaimed = true };

        Assert.True(await new ChatTitleService(provider, repository).TryGenerateAsync(anchor, answer, "zh-Hans", "model"));

        var request = Assert.IsType<AiRequest>(provider.Request);
        Assert.Equal("title", request.Task);
        Assert.Equal("zh-Hans", request.ResponseLanguage);
        Assert.Equal("model", request.ModelId);
        Assert.Null(request.Image);
        Assert.Empty(request.History.SelectMany(turn => turn.Images));
        Assert.Equal(2400, request.History[0].Text.Length);
        Assert.Equal(answer.Text, request.History[1].Text);
        Assert.Equal("Test title", repository.GeneratedTitle);
        Assert.Empty(repository.Saved);
    }

    [Fact]
    public async Task SendsConfirmedTextAndImageThroughAnchorAndSavesCompletedAssistant()
    {
        var id = Guid.NewGuid();
        var attachment = new ChatAttachment(Guid.NewGuid(), "Attached capture", "image/png",
            [1, 2, 3], "Image text", new ChatContext("capture", "App", "Title", DateTimeOffset.UnixEpoch));
        var anchor = Message(id, ChatRole.User, "Ask now") with { Attachments = [attachment] };
        var repository = new Repository(Message(id, ChatRole.User, "Earlier question"),
            Message(id, ChatRole.Assistant, "Earlier reply"), Message(Guid.NewGuid(), ChatRole.User, "Other conversation"),
            Message(id, ChatRole.User, ""), anchor, Message(id, ChatRole.User, "Later question"));
        var provider = new Provider(AiConnectionStatus.Connected, "Hel", "", "lo");
        var progress = new RecordingProgress();

        var result = await new ChatResponseService(provider, repository)
            .GenerateAsync(anchor, "fr", "zh-Hans", progress, CancellationToken.None, previousMessagesReviewed: true);

        var request = Assert.IsType<AiRequest>(provider.Request);
        Assert.True(request.PreviewConfirmed);
        Assert.Null(request.Image);
        Assert.Equal("Ask now", request.Text);
        Assert.Equal("fr", request.ResponseLanguage);
        Assert.Equal("zh-Hans", request.TranslationLanguage);
        Assert.Equal(["Earlier question", "Earlier reply", "Ask now"], request.History.Select(turn => turn.Text));
        Assert.Empty(request.History[0].Images);
        Assert.Empty(request.History[1].Images);
        var inputImage = Assert.Single(request.History[2].Images);
        Assert.Equal("image/png", inputImage.MediaType);
        Assert.Equal(attachment.Data, inputImage.Data);
        Assert.Equal(["Hel", "Hello"], progress.Values);
        var saved = Assert.Single(repository.Saved);
        Assert.Same(saved, result);
        Assert.Equal(id, saved.ConversationId);
        Assert.Equal(ChatRole.Assistant, saved.Role);
        Assert.Equal("Hello", saved.Text);
        Assert.Empty(saved.Attachments);
    }

    [Fact]
    public async Task PreviouslyLocalHistoryIsExcludedWithoutReview()
    {
        var id = Guid.NewGuid();
        var anchor = Message(id, ChatRole.User, "Reviewed draft");
        var provider = new Provider(AiConnectionStatus.Connected, "Reply");
        var repository = new Repository(Message(id, ChatRole.User, "Local-only message"), anchor);

        await new ChatResponseService(provider, repository)
            .GenerateAsync(anchor, null, null, new RecordingProgress(), CancellationToken.None);

        var request = Assert.IsType<AiRequest>(provider.Request);
        Assert.Equal(new AiChatTurn(ChatRole.User, "Reviewed draft"), Assert.Single(request.History));
    }

    [Fact]
    public async Task FollowUpIncludesOnlyTurnIdsAlreadySentFromThisSession()
    {
        var id = Guid.NewGuid();
        var local = Message(id, ChatRole.User, "Local-only note");
        var sent = Message(id, ChatRole.User, "Shared question");
        var reply = Message(id, ChatRole.Assistant, "Shared reply");
        var anchor = Message(id, ChatRole.User, "Explain this sentence");
        var provider = new Provider(AiConnectionStatus.Connected, "Explanation");
        var repository = new Repository(local, sent, reply, anchor);

        await new ChatResponseService(provider, repository)
            .GenerateAsync(anchor, null, "fr", new RecordingProgress(), CancellationToken.None,
                previouslySent: new HashSet<Guid> { sent.Id, reply.Id }, task: "explain",
                modelId: "example-model", reasoningEffort: "low");

        var request = Assert.IsType<AiRequest>(provider.Request);
        Assert.Equal("explain", request.Task);
        Assert.Equal("example-model", request.ModelId);
        Assert.Equal("low", request.ReasoningEffort);
        Assert.Equal(new[] { sent.Text, reply.Text, anchor.Text }, request.History.Select(turn => turn.Text));
    }

    [Theory]
    [InlineData(AiConnectionStatus.Unavailable)]
    [InlineData(AiConnectionStatus.SignedOut)]
    public async Task DisconnectedProviderCannotReadConversationOrStartStream(AiConnectionStatus status)
    {
        var anchor = Message(Guid.NewGuid(), ChatRole.User, "Ask now");
        var repository = new Repository(anchor);
        var provider = new Provider(status, "Unused response");

        var result = await new ChatResponseService(provider, repository)
            .GenerateAsync(anchor, null, null, new RecordingProgress(), CancellationToken.None);

        Assert.Null(result);
        Assert.Null(provider.Request);
        Assert.Equal(0, repository.Reads);
        Assert.Empty(repository.Saved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrChangedAnchorCannotStartStream(bool changed)
    {
        var anchor = Message(Guid.NewGuid(), ChatRole.User, "Original preview");
        var repository = changed ? new Repository(anchor with { Text = "Changed text" }) : new Repository();
        var provider = new Provider(AiConnectionStatus.Connected, "Unused response");

        var result = await new ChatResponseService(provider, repository)
            .GenerateAsync(anchor, null, null, new RecordingProgress(), CancellationToken.None);

        Assert.Null(result);
        Assert.Null(provider.Request);
        Assert.Empty(repository.Saved);
    }

    [Fact]
    public async Task LocalFileOnlyMessageDoesNotStartRequest()
    {
        var attachment = new ChatAttachment(Guid.NewGuid(), "Text file", "text/plain", [1], "Notes", null);
        var anchor = Message(Guid.NewGuid(), ChatRole.User, "") with { Attachments = [attachment] };
        var repository = new Repository(anchor);
        var provider = new Provider(AiConnectionStatus.Connected, "Unused response");

        var result = await new ChatResponseService(provider, repository)
            .GenerateAsync(anchor, null, null, new RecordingProgress(), CancellationToken.None);

        Assert.Null(result);
        Assert.Null(provider.Request);
        Assert.Equal(0, repository.Reads);
    }

    [Fact]
    public async Task SendsStoredImageWithoutTextAndStoresCompletedImageReply()
    {
        var id = Guid.NewGuid();
        var localOnly = new ChatAttachment(Guid.NewGuid(), "Local image", "image/png", null, null, null);
        var firstSent = new ChatAttachment(Guid.NewGuid(), "Previously sent", "image/jpeg", null, null, null);
        var attached = new ChatAttachment(Guid.NewGuid(), "Capture", "image/png", null, null, null);
        var hiddenMessage = Message(id, ChatRole.User, "") with { Attachments = [localOnly] };
        var sentMessage = Message(id, ChatRole.User, "") with { Attachments = [firstSent] };
        var anchor = Message(id, ChatRole.User, "") with { Attachments = [attached] };
        var repository = new Repository(hiddenMessage, sentMessage, anchor)
        {
            Payloads = [firstSent with { Data = [1] }, attached with { Data = [2, 3] }]
        };
        var output = new AiImage("image/png", [4, 5]);
        var provider = new Provider(AiConnectionStatus.Connected) { OutputImage = output };
        var progress = new RecordingProgress();

        var result = await new ChatResponseService(provider, repository)
            .GenerateAsync(anchor, null, null, progress, CancellationToken.None, previouslySent: new HashSet<Guid> { sentMessage.Id });

        var request = Assert.IsType<AiRequest>(provider.Request);
        Assert.Empty(request.Text);
        Assert.Collection(request.History,
            turn => Assert.Equal(new byte[] { 1 }, Assert.Single(turn.Images).Data),
            turn => Assert.Equal(new byte[] { 2, 3 }, Assert.Single(turn.Images).Data));
        Assert.Equal([firstSent.Id, attached.Id], repository.PayloadReads);
        Assert.Empty(progress.Values);
        var assistant = Assert.Single(repository.Saved);
        Assert.Same(assistant, result);
        Assert.Equal(ChatRole.Assistant, assistant.Role);
        Assert.Empty(assistant.Text);
        var image = Assert.Single(assistant.Attachments);
        Assert.Equal(output.MediaType, image.MediaType);
        Assert.Equal(output.Data, image.Data);
    }

    [Fact]
    public async Task MissingImageDoesNotSilentlySubmitARequest()
    {
        var attached = new ChatAttachment(Guid.NewGuid(), "Capture", "image/png", null, null, null);
        var anchor = Message(Guid.NewGuid(), ChatRole.User, "Read the screenshot") with { Attachments = [attached] };
        var repository = new Repository(anchor);
        var provider = new Provider(AiConnectionStatus.Connected, "Unused response");

        await Assert.ThrowsAsync<ChatImageUnavailableException>(() => new ChatResponseService(provider, repository)
            .GenerateAsync(anchor, null, null, new RecordingProgress(), CancellationToken.None));

        Assert.Null(provider.Request);
        Assert.Empty(repository.Saved);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \n")]
    public async Task EmptyStreamDoesNotSaveAnAssistant(string output)
    {
        var anchor = Message(Guid.NewGuid(), ChatRole.User, "Ask now");
        var repository = new Repository(anchor);
        var provider = new Provider(AiConnectionStatus.Connected, output);

        var result = await new ChatResponseService(provider, repository)
            .GenerateAsync(anchor, null, null, new RecordingProgress(), CancellationToken.None);

        Assert.Null(result);
        Assert.Empty(repository.Saved);
    }

    [Fact]
    public async Task CancellationAfterPartialProgressDoesNotSaveAnAssistant()
    {
        var anchor = Message(Guid.NewGuid(), ChatRole.User, "Ask now");
        var repository = new Repository(anchor);
        var provider = new Provider(AiConnectionStatus.Connected, "Partial");
        using var cancellation = new CancellationTokenSource();
        var progress = new RecordingProgress(cancellation.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ChatResponseService(provider, repository)
            .GenerateAsync(anchor, null, null, progress, cancellation.Token));

        Assert.Equal("Partial", Assert.Single(progress.Values));
        Assert.Empty(repository.Saved);
    }

    [Fact]
    public async Task FailedStreamPropagatesErrorAndDoesNotSavePartialAssistant()
    {
        var anchor = Message(Guid.NewGuid(), ChatRole.User, "Ask now");
        var repository = new Repository(anchor);
        var failure = new InvalidOperationException("Synthetic stream failure");
        var provider = new Provider(AiConnectionStatus.Connected, "Partial")
        {
            Failure = failure,
            OutputImage = new AiImage("image/png", [1])
        };
        var progress = new RecordingProgress();

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => new ChatResponseService(provider, repository)
            .GenerateAsync(anchor, null, null, progress, CancellationToken.None));

        Assert.Same(failure, actual);
        Assert.Equal("Partial", Assert.Single(progress.Values));
        Assert.Empty(repository.Saved);
    }

    private static ChatMessage Message(Guid id, ChatRole role, string text) =>
        new(Guid.NewGuid(), id, role, text, DateTimeOffset.UnixEpoch, []);

    private sealed class RecordingProgress(Action? onReport = null) : IProgress<string>
    {
        public List<string> Values { get; } = [];

        public void Report(string value)
        {
            Values.Add(value);
            onReport?.Invoke();
        }
    }

    private sealed class Provider(AiConnectionStatus status, params string[] deltas) : IAiProvider
    {
        public AiRequest? Request { get; private set; }
        public Exception? Failure { get; init; }
        public AiImage? OutputImage { get; init; }

        public Task<AiConnectionStatus> GetStatusAsync(CancellationToken ct) => Task.FromResult(status);

        public async IAsyncEnumerable<AiStreamEvent> StreamResponseAsync(AiRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Request = request;
            foreach (var delta in deltas)
            {
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                yield return new AiStreamEvent(delta);
            }
            if (OutputImage is not null)
                yield return new AiStreamEvent("", OutputImage);
            if (Failure is not null)
                throw Failure;
        }

        public Task<IReadOnlyList<AiModelInfo>> GetModelsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SignInAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SignOutAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Repository(params ChatMessage[] messages) : IConversationRepository
    {
        public int Reads { get; private set; }
        public List<ChatMessage> Saved { get; } = [];
        public IReadOnlyList<ChatAttachment> Payloads { get; init; } = [];
        public List<Guid> PayloadReads { get; } = [];
        public bool TitleCanBeClaimed { get; init; }
        public string? GeneratedTitle { get; private set; }

        public Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(Guid id, CancellationToken ct = default)
        {
            Reads++;
            return Task.FromResult<IReadOnlyList<ChatMessage>>(messages);
        }

        public Task<ChatConversation> AppendMessageAsync(ChatMessage message, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Saved.Add(message);
            return Task.FromResult(new ChatConversation(message.ConversationId, "", message.CreatedAt, message.CreatedAt, false));
        }

        public Task InitializeAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatConversation>> ListAsync(string query, bool? archived, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<ChatConversation?> GetAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ChatConversation> CreateAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ChatConversation> StartConversationAsync(ChatMessage firstMessage, bool generateTitle = false,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenameAsync(Guid id, string title, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetCategoryAsync(Guid id, string? category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> TryClaimAutomaticTitleAsync(ChatMessage firstMessage, CancellationToken ct = default) =>
            Task.FromResult(TitleCanBeClaimed);
        public Task<bool> TrySetAutomaticTitleAsync(ChatMessage firstMessage, string title, CancellationToken ct = default)
        {
            GeneratedTitle = title;
            return Task.FromResult(true);
        }
        public Task SetArchivedAsync(Guid id, bool archived, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ChatConversation> EditLastUserMessageAsync(Guid conversationId, Guid messageId, string text,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ChatAttachment?> ReadAttachmentAsync(Guid id, CancellationToken ct = default)
        {
            PayloadReads.Add(id);
            return Task.FromResult(Payloads.FirstOrDefault(attachment => attachment.Id == id));
        }
    }
}
