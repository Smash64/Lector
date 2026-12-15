using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Lector.Core;
using Lector.Core.SentenceStudio;
using Lector.App.SentenceStudio;
using Lector.Infrastructure.ChatGpt;

namespace Lector.App;

internal sealed class ConversationManager(IConversationRepository repository, IAiProvider provider,
    Func<LectorSettings> readSettings, Action<Exception> log)
    : INotifyPropertyChanged, IDisposable
{
    private sealed class Draft
    {
        public readonly ChatDraftText Content = new();
        public readonly ObservableCollection<AttachmentChip> Attachments = [];
    }

    private readonly Dictionary<Guid, Draft> drafts = [];
    private Draft newDraft = new();
    private readonly ResettableObservableCollection<ChatMessage> messages = [];
    private ChatConversation? active;
    private AiConnectionStatus connection;
    private readonly HashSet<Guid> connectedTurns = [];
    private CancellationTokenSource? generation;
    private CancellationTokenSource titleRequests = new();
    private long recentRefresh;
    private long appliedRecentRefresh;
    private Guid? generatingChat;
    private ChatMessage? retryAnchor;
    private string? requestErrorKey;
    private string? requestReference;
    private string responseTask = "chat";
    private string streamingText = "";
    private bool awaitingReply;
    private bool busy;
    private string statusKey = "Chat.LocalReady";
    private Draft Composer => active is null ? newDraft : drafts[active.Id];
    internal Func<LectorSettings, IAiProvider>? SelectAiService { get; init; }

    private IAiProvider ResolveService(LectorSettings settings) => SelectAiService?.Invoke(settings) ?? provider;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? ConversationsChanged;
    public ObservableCollection<ChatMessage> Messages => messages;
    public ObservableCollection<AttachmentChip> DraftAttachments => Composer.Attachments;
    public IReadOnlyList<ConversationRow> Recent { get; private set; } = [];
    public ChatConversation? Active => active;
    public Guid? ActiveId => active?.Id;
    public string Title => ConversationRow.DisplayTitle(active);
    public bool HasConversation => active is not null;
    public bool HasLocalOperation => busy;
    public bool IsArchived => active?.IsArchived == true;
    public bool CanManage => !busy && HasConversation && generatingChat != ActiveId;
    public bool CanDeleteMany => !busy && generation is null;
    public bool CanEditDraft => !busy && !IsArchived;
    public bool CanUseReadingActions => CanEditDraft && !IsGenerating;
    public bool CanEditLast => CanManage && !IsArchived && LastUserMessage is not null;
    public ChatMessage? LastUserMessage => Messages.LastOrDefault(message => message.Role == ChatRole.User);
    public bool CanPost => !busy && generation is null && !IsArchived &&
        (!string.IsNullOrWhiteSpace(DraftText) || Composer.Attachments.Count > 0);
    public bool IsGenerating => generation is not null;
    public bool ShowStreaming => awaitingReply && generatingChat == ActiveId;
    public string StreamingText => streamingText;
    private bool CanRetryTurn => retryAnchor is not null && retryAnchor.ConversationId == ActiveId &&
        retryAnchor.Id == LastUserMessage?.Id;
    public bool CanRetry => connection == AiConnectionStatus.Connected && CanManage && !IsArchived &&
        !IsGenerating && CanRetryTurn;
    public bool HasRequestError => requestErrorKey is not null && CanRetryTurn;
    public string? RequestError => HasRequestError ? Localizer.Text(requestErrorKey!) : null;
    public string? RequestReference => HasRequestError ? requestReference : null;
    public string ConversationStatus => HasRequestError || statusKey is
        "Chat.LocalReady" or "Chat.Created" or "Chat.SavedLocally" or "Chat.ResponseSaved" or "Chat.Saved" or
        "Chat.Restored" or "Chat.Deleted" or "Chat.AttachmentAttached" or "Chat.SelectionReady" or "Chat.CaptureAttached" or
        "Chat.ImageSaved" or "Chat.ImageCopied" or "Chat.Generating" or "Chat.GenerationCancelled"
        ? "" : Localizer.Text(statusKey);
    public string PostLabel => Localizer.Text(connection == AiConnectionStatus.Connected
        ? "Chat.Send" : "Chat.SaveMessage");
    public string ArchiveLabel => Localizer.Text(IsArchived ? "Chat.Unarchive" : "Chat.Archive");

    public string DraftText => Composer.Content.Text;

    public void EditDraftText(string text, IEnumerable<DraftTextEdit> edits)
    {
        if (!CanEditDraft || DraftText == text)
            return;
        Composer.Content.Edit(text, edits);
        Raise(nameof(DraftText));
        Raise(nameof(CanPost));
    }

    public async Task InitializeAsync()
    {
        await repository.InitializeAsync();
        await RefreshRecentAsync();
        var previous = Recent.FirstOrDefault();
        if (previous is not null)
            await SelectAsync(previous.Id);
        Localizer.Changed += LanguageChanged;
        await RefreshConnectionAsync();
    }

    public async Task RefreshConnectionAsync(bool accountChanged = false)
    {
        if (accountChanged) sentenceSession.Clear();
        if (accountChanged)
        {
            CancelGeneration();
            titleRequests.Cancel();
            titleRequests.Dispose();
            titleRequests = new CancellationTokenSource();
            connectedTurns.Clear();
        }
        try
        {
            connection = await ResolveService(readSettings()).GetStatusAsync(CancellationToken.None);
        }
        catch (Exception error) { log(error); }
        Raise(nameof(PostLabel));
        Raise(nameof(CanRetry));
    }

    internal bool StartNewDraft()
    {
        if (busy)
            return false;

        ResetUnassignedDraft();
        LoadConversation(null, []);
        SetStatus("Chat.Created");
        return true;
    }

    public Task SelectAsync(Guid id) => active?.Id == id ? Task.CompletedTask : RunAsync(async () =>
    {
        var next = await repository.GetAsync(id);
        if (next is null)
        {
            await RefreshRecentAsync();
            SetStatus("Chat.Missing");
            return;
        }

        var items = await repository.GetMessagesAsync(id);
        LoadConversation(next, items);
        SetStatus(next.IsArchived ? "Chat.ArchivedStatus" : "Chat.LocalReady");
    });

    public Task RenameAsync(string title) => ActiveId is { } id ? RenameAsync(id, title) : Task.CompletedTask;

    public Task RenameAsync(Guid id, string title) => RunAsync(async () =>
    {
        await repository.RenameAsync(id, title);
        if (ActiveId == id)
        {
            active = await repository.GetAsync(id);
            UpdateActive();
        }
        await RefreshRecentAsync();
        SetStatus("Chat.Saved");
    });

    internal ConversationArchive? OpenArchive() => repository is IConversationArchiveRepository categories
        ? new(this, categories) : null;

    public Task ToggleArchiveAsync() => RunAsync(async () =>
    {
        if (active is null)
            return;
        var archived = !active.IsArchived;
        await repository.SetArchivedAsync(active.Id, archived);
        active = await repository.GetAsync(active.Id);
        UpdateActive();
        await RefreshRecentAsync();
        SetStatus(archived ? "Chat.ArchivedStatus" : "Chat.Restored");
    });

    public Task DeleteAsync() => RunAsync(async () =>
    {
        if (active is null)
            return;
        var id = active.Id;
        await repository.DeleteAsync(id);
        drafts.Remove(id);
        LoadConversation(null, []);
        await RefreshRecentAsync();
        SetStatus("Chat.Deleted");
    });

    public async Task<IReadOnlyList<ConversationRow>> SearchAsync(string query, bool? archived, CancellationToken cancellationToken)
    {
        var chats = await repository.ListAsync(query, archived, cancellationToken);
        return chats.Select(chat => new ConversationRow(chat)).ToArray();
    }

    public async Task<bool> DeleteManyAsync(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0 || !CanDeleteMany)
            return false;
        var deleted = false;
        await RunAsync(async () =>
        {
            await repository.DeleteManyAsync(ids);
            foreach (var id in ids)
                drafts.Remove(id);
            if (active is not null && ids.Contains(active.Id))
                LoadConversation(null, []);
            if (retryAnchor is not null && ids.Contains(retryAnchor.ConversationId))
                retryAnchor = null;
            await RefreshRecentAsync();
            SetStatus("Chat.Deleted");
            deleted = true;
        });
        return deleted;
    }

    public async Task<ChatAttachment?> ReadAttachmentAsync(Guid id, bool reportFailure = true, CancellationToken ct = default)
    {
        try { return await repository.ReadAttachmentAsync(id, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            log(error);
            if (reportFailure)
                SetStatus("Chat.AttachmentFailed");
            return null;
        }
    }

    public bool AddAttachments(IEnumerable<ChatAttachment> attachments)
    {
        if (!CanEditDraft)
        {
            if (IsArchived)
                SetStatus("Chat.ArchivedStatus");
            return false;
        }

        foreach (var attachment in attachments)
            Composer.Attachments.Add(new AttachmentChip(attachment));
        Raise(nameof(CanPost));
        return true;
    }

    public bool AddSelection(ChatAttachment attachment)
    {
        if (!CanEditDraft || attachment.Text is not { Length: > 0 } text)
            return false;

        var draft = Composer;
        if (!draft.Content.TryAppendSelection(attachment.Id, text, 131072))
        {
            SetStatus("Chat.DraftTooLong");
            return false;
        }
        draft.Attachments.Add(new AttachmentChip(attachment));
        Raise(nameof(DraftText));
        Raise(nameof(CanPost));
        return true;
    }

    public void RemoveAttachment(AttachmentChip chip)
    {
        var draft = Composer;
        if (!CanEditDraft || !draft.Attachments.Remove(chip))
            return;

        if (draft.Content.RemoveSelection(chip.Attachment.Id))
            Raise(nameof(DraftText));
        Raise(nameof(CanPost));
    }

    public Task PostAsync() => CanPost ? PostAsync(DraftText.Trim()) : Task.CompletedTask;

    public IReadOnlyList<ReadingAction> GetReadingActions() => ReadingAction.FromSettings(readSettings());

    internal SentenceAnalysisOptions GetSentenceAnalysisOptions()
    {
        var settings = readSettings();
        var language = Localizer.Culture.Name;
        var (model, effort) = settings.ActiveModel();
        return new(settings.ResponseLanguage ?? language, settings.TranslationLanguage ?? language,
            model, effort, settings.Service);
    }

    private readonly SentenceAnalysisSession sentenceSession = new();

    internal Task<SentenceAnalysisResult?> AnalyzeSentenceAsync(string source, SentenceAnalysisOptions options, CancellationToken ct,
        IProgress<SentenceSpinePreview> preview) =>
        Task.Run(() =>
        {
            var service = ResolveService(readSettings() with { Service = options.Service });
            return new SentenceAnalysisService(service)
            {
                Session = sentenceSession,
                IsTransient = error => error is ChatGptServiceException { Code: "timeout" or "transport_failure" or "interrupted" }
            }.AnalyzeAsync(source, options.ResponseLanguage, options.TranslationLanguage,
                options.ModelId, options.ReasoningEffort, ct, preview);
        }, ct);

    public Task SubmitQuickActionAsync(ReadingAction action, string? selectedText = null)
    {
        if (!CanUseReadingActions)
            return Task.CompletedTask;
        var text = string.IsNullOrWhiteSpace(selectedText) ? DraftText.Trim() : selectedText.Trim();
        var useFullDraft = string.IsNullOrWhiteSpace(selectedText) || text == DraftText.Trim();
        var hasImage = useFullDraft && Composer.Attachments.Any(chip => AiImage.SupportsMediaType(chip.Attachment.MediaType));
        if (text.Length == 0 && !hasImage)
            text = string.Join("\n\n", Composer.Attachments.Select(chip => chip.Attachment.Text)
                .Where(value => !string.IsNullOrWhiteSpace(value)));
        var hasContent = text.Length > 0 || hasImage || action.Prompt is not null;
        if (!hasContent || connection != AiConnectionStatus.Connected)
        {
            SetStatus(hasContent ? "Chat.ConnectForActions" : "Chat.SelectTextForActions");
            return Task.CompletedTask;
        }
        var prompt = action.Prompt ?? ReadingAction.DefaultPrompt(action.Preset!.Value, hasImage);
        var task = (action.Preset, action.Prompt) switch
        {
            (ReadingQuickAction.Explain, null) => "explain",
            (ReadingQuickAction.Expand, null) => "expand",
            _ => "chat"
        };
        return PostAsync(text.Length > 0 ? $"{prompt}\n\n{text}" : prompt, useFullDraft,
            task);
    }

    private async Task PostAsync(string text, bool useFullDraft = true, string task = "chat")
    {
        ChatMessage? posted = null;
        await RunAsync(async () =>
        {
            var draft = Composer;
            var chips = useFullDraft ? draft.Attachments.ToArray() : [];
            var firstMessage = active is null;
            var message = new ChatMessage(Guid.NewGuid(), ActiveId ?? Guid.NewGuid(), ChatRole.User, text,
                DateTimeOffset.UtcNow, chips.Select(chip => chip.Attachment).ToArray());
            var saved = firstMessage
                ? await repository.StartConversationAsync(message, generateTitle: connection == AiConnectionStatus.Connected &&
                    ChatResponseService.HasSendableContent(message))
                : await repository.AppendMessageAsync(message);
            if (firstMessage)
            {
                drafts.Add(saved.Id, draft);
                ResetUnassignedDraft();
            }
            active = saved;
            posted = message;
            Messages.Add(WithoutAttachmentContents(message));
            if (useFullDraft)
            {
                draft.Content.Clear();
                draft.Attachments.Clear();
            }
            UpdateActive();
            await RefreshRecentAsync();
            SetStatus("Chat.SavedLocally");
        });
        if (posted is not null && connection == AiConnectionStatus.Connected && ChatResponseService.HasSendableContent(posted))
            await GenerateAsync(posted, task);
    }

    private static ChatMessage WithoutAttachmentContents(ChatMessage message) =>
        message.Attachments.Count == 0 ? message : message with
        {
            Attachments = message.Attachments.Select(item => item with { Data = null, Text = null }).ToArray()
        };

    public void CancelGeneration() => generation?.Cancel();

    public Task RetryAsync() => CanRetry ? GenerateAsync(LastUserMessage!, responseTask) : Task.CompletedTask;

    public Task EditLastAsync(string text) => RunAsync(async () =>
    {
        var previous = LastUserMessage;
        if (active is null || active.IsArchived || previous is null)
            return;

        active = await repository.EditLastUserMessageAsync(active.Id, previous.Id, text);
        var index = Messages.IndexOf(previous);
        if (index >= 0)
            Messages[index] = previous with { Text = text };
        UpdateActive();
        await RefreshRecentAsync();
        SetStatus("Chat.Saved");
    });

    public void SetStatus(string key)
    {
        statusKey = key;
        Raise(nameof(ConversationStatus));
    }

    public void Dispose()
    {
        Localizer.Changed -= LanguageChanged;
        CancelGeneration();
        titleRequests.Cancel();
        titleRequests.Dispose();
    }

    private async Task GenerateAsync(ChatMessage anchor, string task)
    {
        if (generation is not null)
            return;
        using var request = new CancellationTokenSource();
        generation = request;
        generatingChat = anchor.ConversationId;
        retryAnchor = null;
        requestErrorKey = null;
        requestReference = null;
        responseTask = task;
        streamingText = "";
        awaitingReply = true;
        RaiseState();
        Raise(nameof(StreamingText));
        if (ActiveId == generatingChat)
            SetStatus("Chat.Generating");
        try
        {
            var preferences = readSettings();
            var service = ResolveService(preferences);
            var (model, effort) = preferences.ActiveModel();
            var progress = new Progress<string>(text =>
            {
                if (ReferenceEquals(generation, request) && awaitingReply)
                {
                    streamingText = text;
                    Raise(nameof(StreamingText));
                }
            });
            var translationLanguage = preferences.TranslationLanguage ?? (task == "explain" ? Localizer.Culture.Name : null);
            var answer = await new ChatResponseService(service, repository).GenerateAsync(anchor, preferences.ResponseLanguage, translationLanguage,
                progress, request.Token, previouslySent: connectedTurns.ToHashSet(), task: task,
                modelId: model, reasoningEffort: effort);
            if (answer is null)
            {
                retryAnchor = anchor;
                requestErrorKey = "Chat.NoResponse";
                if (ActiveId == anchor.ConversationId)
                    SetStatus("Chat.LocalReady");
                return;
            }

            var updated = await repository.GetAsync(anchor.ConversationId);
            if (!request.IsCancellationRequested)
            {
                connectedTurns.Add(anchor.Id);
                connectedTurns.Add(answer.Id);
            }
            awaitingReply = false;
            if (ActiveId == anchor.ConversationId)
            {
                active = updated ?? active;
                Messages.Add(WithoutAttachmentContents(answer));
                UpdateActive();
                SetStatus("Chat.ResponseSaved");
            }
            await RefreshRecentAsync();
            if (!request.IsCancellationRequested)
                _ = GenerateTitleAsync(anchor, answer, service, preferences.ResponseLanguage, model, titleRequests.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            retryAnchor = anchor;
            if (ActiveId == anchor.ConversationId)
                SetStatus("Chat.GenerationCancelled");
        }
        catch (Exception error)
        {
            log(error);
            retryAnchor = anchor;
            var failure = error as ChatGptServiceException;
            requestErrorKey = error is ChatImageUnavailableException ? "Chat.RequestImageRead" : RequestErrorResource(error);
            requestReference = LocalLogger.RequestDiagnostic(failure);
            if (RequiresSignIn(failure) || failure?.Code == "plan_not_enabled")
            {
                connectedTurns.Clear();
                await RefreshConnectionAsync();
            }
            if (ActiveId == anchor.ConversationId)
                SetStatus("Chat.LocalReady");
        }
        finally
        {
            awaitingReply = false;
            generation = null;
            generatingChat = null;
            streamingText = "";
            Raise(nameof(StreamingText));
            RaiseState();
        }
    }

    private static bool RequiresSignIn(ChatGptServiceException? error) =>
        error is { Code: "signed_out" or "account_mismatch" or "invalid_identity" } || error is
        {
            Operation: "oauth",
            Code: "invalid_grant" or "invalid_refresh_token" or "token_expired" or "refresh_token_expired" or
                "refresh_token_invalidated" or "refresh_token_reused"
        };

    internal static string RequestErrorResource(Exception error) => error switch
    {
        AiProviderException external => external.Failure switch
        {
            AiRequestFailure.Setup => "Ai.RequestCliSetup",
            AiRequestFailure.Credentials => "Ai.RequestCredentials",
            AiRequestFailure.Balance => "Ai.RequestBalance",
            AiRequestFailure.RateLimit => "Ai.RequestQuota",
            AiRequestFailure.Model => "Chat.RequestModel",
            AiRequestFailure.ImageUnsupported => "Ai.RequestTextOnlyOrModel",
            AiRequestFailure.ImageTooLarge => "Chat.RequestImageSize",
            AiRequestFailure.InvalidImage => "Ai.RequestImageInvalid",
            AiRequestFailure.Network => "Ai.RequestNetwork",
            AiRequestFailure.Service => "Ai.RequestService",
            _ => "Ai.RequestInterrupted"
        },
        ChatGptServiceException chatGpt => ChatGptErrorResource(chatGpt),
        _ => "Chat.RequestFailed"
    };

    private static string ChatGptErrorResource(ChatGptServiceException error) => error.Code switch
    {
        _ when RequiresSignIn(error) => "Chat.RequestSignIn",
        "plan_not_enabled" or "plan_forbidden" or "subscription_sharing_user_not_eligible" or "access_unauthorized" or
            "subscription_sharing_invalid_user" or
            "subscription_sharing_route_not_supported" or "chatpass_v2_scope_not_authorized" or
            "chatpass_v2_invalid_authorization_context" =>
            "Chat.RequestPermission",
        "rate_limit" or "rate_limit_exceeded" or "subscription_sharing_usage_limit_exceeded" =>
            "Chat.RequestQuota",
        "subscription_sharing_usage_unavailable" or "subscription_sharing_user_unavailable" =>
            "Chat.RequestUsageUnavailable",
        "model_unavailable" or "model_not_found" or "model_not_supported" => "Chat.RequestModel",
        "reasoning_unavailable" => "Chat.RequestReasoning",
        "image_invalid" or "invalid_image" or "invalid_image_format" or "image_parse_error" => "Chat.RequestImageInvalid",
        "image_request_too_large" or "image_too_large" => "Chat.RequestImageSize",
        "image_input_not_supported" or "unsupported_image" => "Chat.RequestImageModel",
        "subscription_sharing_unsupported_capability" or "unsupported_parameter" or "unsupported_value" or "invalid_request"
            when error?.Parameter?.StartsWith("reasoning", StringComparison.Ordinal) == true => "Chat.RequestReasoning",
        "subscription_sharing_unsupported_capability" => "Chat.RequestCapability",
        "invalid_catalog" => "Chat.RequestCatalog",
        "transport_failure" or "timeout" => "Chat.RequestNetwork",
        "service_unavailable" or "server_error" => "Chat.RequestService",
        "interrupted" or "stream_failed" or "response_incomplete" or "invalid_response" => "Chat.RequestInterrupted",
        _ when error?.Operation == "models" => "Chat.RequestCatalog",
        _ => "Chat.RequestFailed"
    };

    private async Task GenerateTitleAsync(ChatMessage firstMessage, ChatMessage answer, IAiProvider service,
        string? responseLanguage, string? model, CancellationToken ct)
    {
        try
        {
            if (!await new ChatTitleService(service, repository).TryGenerateAsync(firstMessage, answer, responseLanguage, model, ct))
                return;
            if (ActiveId == firstMessage.ConversationId)
            {
                var updated = await repository.GetAsync(firstMessage.ConversationId, ct);
                if (!ct.IsCancellationRequested && active is { } current && updated is not null && updated.Id == current.Id &&
                    updated.UpdatedAt >= current.UpdatedAt)
                {
                    active = current with { Title = updated.Title };
                    Raise(nameof(Active));
                    Raise(nameof(Title));
                }
            }
            await RefreshRecentAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) { log(error); }
    }

    private void ResetUnassignedDraft() => newDraft = new();

    private void LoadConversation(ChatConversation? conversation, IEnumerable<ChatMessage> items)
    {
        active = conversation;
        if (active is not null)
            drafts.TryAdd(active.Id, new Draft());
        messages.ReplaceAll(items);
        UpdateActive();
    }

    private async Task RefreshRecentAsync(CancellationToken ct = default)
    {
        var revision = ++recentRefresh;
        var chats = await repository.ListAsync("", archived: false, ct);
        if (revision < appliedRecentRefresh || ct.IsCancellationRequested)
            return;
        appliedRecentRefresh = revision;
        Recent = chats.Select(chat => new ConversationRow(chat)).ToArray();
        Raise(nameof(Recent));
        Raise(nameof(ActiveId));
        ConversationsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (busy)
            return;
        busy = true;
        RaiseState();
        try { await action(); }
        catch (Exception error)
        {
            log(error);
            SetStatus("Chat.LocalError");
        }
        finally
        {
            busy = false;
            RaiseState();
        }
    }

    private void UpdateActive()
    {
        Raise(nameof(Active));
        Raise(nameof(ActiveId));
        Raise(nameof(HasConversation));
        Raise(nameof(Title));
        Raise(nameof(IsArchived));
        Raise(nameof(DraftText));
        Raise(nameof(DraftAttachments));
        Raise(nameof(ArchiveLabel));
        RaiseState();
    }

    private void RaiseState()
    {
        Raise(nameof(CanPost));
        Raise(nameof(CanManage));
        Raise(nameof(CanDeleteMany));
        Raise(nameof(CanEditDraft));
        Raise(nameof(CanUseReadingActions));
        Raise(nameof(CanEditLast));
        Raise(nameof(IsGenerating));
        Raise(nameof(ShowStreaming));
        Raise(nameof(CanRetry));
        Raise(nameof(HasRequestError));
        Raise(nameof(RequestError));
        Raise(nameof(RequestReference));
        Raise(nameof(ConversationStatus));
    }

    private void LanguageChanged(object? sender, EventArgs args)
    {
        Raise(nameof(Title));
        Raise(nameof(Recent));
        Raise(nameof(ActiveId));
        Raise(nameof(PostLabel));
        Raise(nameof(ConversationStatus));
        Raise(nameof(RequestError));
        Raise(nameof(ArchiveLabel));
    }

    private void Raise([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

internal sealed record ConversationRow(ChatConversation Conversation)
{
    public Guid Id => Conversation.Id;
    public string? Category => Conversation.Category;
    public string Title => DisplayTitle(Conversation);
    public string Updated => Conversation.UpdatedAt.ToLocalTime().ToString("g", Localizer.Culture);
    public string Preview => string.IsNullOrWhiteSpace(Conversation.Preview)
        ? Localizer.Text("Main.EmptyChatCard") : Conversation.Preview.ReplaceLineEndings(" ");
    public string State => Localizer.Text(Conversation.IsArchived ? "Chat.Archived" : "Chat.Active");

    public static string DisplayTitle(ChatConversation? conversation) => conversation switch
    {
        null => Localizer.Text("Chat.NoConversation"),
        { Title.Length: > 0 } => conversation.Title,
        _ => Localizer.Text("Chat.Untitled")
    };
}

internal sealed record AttachmentChip(ChatAttachment Attachment)
{
    public string Name => Attachment.Name;
    public string Description => Attachment.Context?.WindowTitle ?? Name;
}
