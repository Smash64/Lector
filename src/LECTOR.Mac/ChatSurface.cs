using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lector.Core;
using static Lector.App.DesktopUi;

namespace Lector.App;

internal sealed class ChatSurface : UserControl, IDisposable
{
    private sealed class MessageRow(ChatMessage message, Grid container, Border host, StackPanel content)
    {
        internal ChatMessage Message = message;
        internal Grid Container = container;
        internal Border Host = host;
        internal StackPanel Content = content;
        internal string Rendered = message.Text;
    }

    private static readonly DataFormat<string> ImageDragMarker = DataFormat.CreateStringApplicationFormat("Lector.AttachmentDrag");
    private System.Collections.ObjectModel.ObservableCollection<AttachmentChip>? observedChips;
    private readonly Workspace workspace;
    private ConversationManager Chat => workspace.Chat;
    private readonly Grid root = new() { RowDefinitions = new RowDefinitions("*,Auto") };
    private readonly Grid timelineArea = new() { Margin = new Thickness(0, 0, 0, 10) };
    private readonly StackPanel timeline = new();
    private readonly ScrollViewer viewport;
    private readonly TextBlock welcome = Text(null);
    private readonly WrapPanel chips = new();
    private readonly WrapPanel actions = new();
    private readonly TextBlock requestError = Text(null);
    private readonly Border errorFrame;
    private readonly TextBlock status = Text(null);
    private readonly Button post;
    private readonly Button retry;
    private readonly Button stop;
    private readonly Button attach;
    private readonly Button paste;
    private readonly List<MessageRow> rows = [];
    private readonly DispatcherTimer streamTimer = new() { Interval = TimeSpan.FromMilliseconds(65) };
    private MessageRow? live;
    private MessageRow? anchored;
    private bool streamDirty;
    private bool pendingAnchor;
    private bool scrollQueued;
    private bool syncingDraft;
    private bool disposed;
    private bool initialized;
    private Guid? renderedConversation;
    private Window? keyboardHost;
    private bool floating;
    private readonly Dictionary<Guid, Bitmap> thumbnails = [];
    private long renderVersion;

    internal TextBox Composer { get; } = new()
    {
        AcceptsReturn = true, MinHeight = 44, MaxHeight = 124, MaxLength = 131072,
        TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0), Padding = new Thickness(0),
        VerticalContentAlignment = VerticalAlignment.Top
    };
    internal Func<Task>? CaptureRequested { get; set; }
    internal Func<Task>? OCRRequested { get; set; }
    internal Func<Task>? ImportRequested { get; set; }
    internal Func<Task>? PasteRequested { get; set; }
    internal Func<Task>? ReadingSettingsRequested { get; set; }
    internal Func<ChatAttachment, Task>? InspectAttachmentRequested { get; set; }
    internal Func<ChatAttachment, Task>? CopyImageRequested { get; set; }
    internal Func<ChatAttachment, Task>? SaveImageRequested { get; set; }
    internal Func<IReadOnlyList<IStorageFile>, Task>? ImportFilesRequested { get; set; }

    internal ChatSurface(Workspace workspace)
    {
        this.workspace = workspace;
        Content = root;
        viewport = Scroll(timeline);
        viewport.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        viewport.Focusable = false;
        AutomationProperties.SetName(viewport, L("Chat.Messages"));
        welcome.Margin = new Thickness(24);
        welcome.TextAlignment = TextAlignment.Center;
        welcome.HorizontalAlignment = HorizontalAlignment.Center;
        welcome.VerticalAlignment = VerticalAlignment.Center;
        welcome.IsHitTestVisible = false;
        welcome.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Muted"));
        timelineArea.Children.Add(welcome);
        timelineArea.Children.Add(viewport);
        Row(root, 0, timelineArea);

        var composer = new StackPanel();
        var frame = new Border
        {
            Child = composer, Padding = new Thickness(8), CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1)
        };
        frame.Bind(Border.BackgroundProperty, new DynamicResourceExtension("CardSurface"));
        frame.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Line"));
        Row(root, 1, frame);
        composer.Children.Add(new ScrollViewer { Content = chips, MaxHeight = 100,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Composer.Classes.Add("composer");
        Composer.Bind(TextBox.BackgroundProperty, new DynamicResourceExtension("CardSurface"));
        Composer.Bind(TextBox.ForegroundProperty, new DynamicResourceExtension("Ink"));
        AutomationProperties.SetName(Composer, L("Chat.Composer"));
        ToolTip.SetTip(Composer, L("Chat.ComposerHint"));
        composer.Children.Add(Composer);
        errorFrame = new Border { Child = requestError, CornerRadius = new CornerRadius(7), Margin = new Thickness(2, 4, 2, 4), Padding = new Thickness(8, 6) };
        errorFrame.Bind(Border.BackgroundProperty, new DynamicResourceExtension("AccentSoft"));
        composer.Children.Add(errorFrame);
        var footer = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 4, 0, 0) };
        var senders = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(senders, Dock.Right);
        retry = Button(L("Chat.Retry"), () => Run(Chat.RetryAsync));
        stop = Button(L("Chat.CancelGeneration"), Chat.CancelGeneration);
        post = IconButton("Post", L("Chat.Send"), () => Run(Chat.PostAsync));
        post.Classes.Add("post");
        post.Classes.Remove("icon");
        post.Width = post.Height = 35;
        post.Margin = new Thickness(3, 0, 0, 0);
        post.ClearValue(Avalonia.Controls.Button.BackgroundProperty);
        post.ClearValue(Avalonia.Controls.Button.BorderBrushProperty);
        senders.Children.Add(retry);
        senders.Children.Add(stop);
        senders.Children.Add(post);
        footer.Children.Add(senders);
        actions.VerticalAlignment = VerticalAlignment.Center;
        attach = IconButton("Attach", L("Chat.Attach"), () => Invoke(ImportRequested));
        var capture = IconButton("Capture", L("Chat.Capture"), () => Invoke(CaptureRequested));
        capture.ContextMenu = new ContextMenu { ItemsSource = new[] { Menu(L("Capture.ExtractedText"), () => Invoke(OCRRequested)) } };
        paste = IconButton("Paste", L("Chat.PasteSelection"), () => Invoke(PasteRequested));
        actions.Children.Add(attach);
        actions.Children.Add(capture);
        actions.Children.Add(paste);
        footer.Children.Add(actions);
        composer.Children.Add(footer);
        status.Margin = new Thickness(2, 4, 2, 0);
        status.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Muted"));
        composer.Children.Add(status);

        Composer.TextChanged += (_, _) => SyncDraft();
        Composer.AddHandler(KeyDownEvent, ComposerKeyDown, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, Drop);
        AddHandler(RequestBringIntoViewEvent, (_, e) => { if (anchored is not null) e.Handled = true; });
        Chat.Messages.CollectionChanged += MessagesChanged;
        Chat.PropertyChanged += ChatChanged;
        Localizer.Changed += LanguageChanged;
        streamTimer.Tick += (_, _) => RenderStream();
        AttachedToVisualTree += (_, _) =>
        {
            var host = TopLevel.GetTopLevel(this) as Window;
            if (host == keyboardHost) return;
            if (keyboardHost is not null) keyboardHost.KeyDown -= ScrollWithArrowKeys;
            keyboardHost = host;
            if (keyboardHost is not null) keyboardHost.KeyDown += ScrollWithArrowKeys;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (keyboardHost is not null) keyboardHost.KeyDown -= ScrollWithArrowKeys;
            keyboardHost = null;
        };
        viewport.ScrollChanged += (_, e) =>
        {
            if (anchored is not null && e.ViewportDelta.Y != 0 && viewport.Viewport.Height > 0)
                anchored.Container.MinHeight = viewport.Viewport.Height;
            if (pendingAnchor) QueueScroll();
        };
        RefreshAppearance();
        ResetMessages();
    }

    internal void RefreshState()
    {
        initialized = true;
        RefreshControls();
    }

    internal void RefreshAppearance()
    {
        welcome.Text = L("Chat.Empty");
        Composer.FontSize = workspace.Settings.ChatFontSize;
        ToolTip.SetTip(Composer, L("Chat.ComposerHint"));
        AutomationProperties.SetName(Composer, L("Chat.Composer"));
        RefreshReadingActions();
        ResetMessages();
        RefreshControls();
    }

    internal void SetFloating(bool expanded)
    {
        floating = true;
        timelineArea.IsVisible = expanded;
        root.RowDefinitions[0].Height = expanded ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        paste.IsVisible = true;
    }

    internal void SetWorkspace()
    {
        floating = false;
        timelineArea.IsVisible = true;
        root.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
        paste.IsVisible = false;
    }

    internal void FocusComposer() => Composer.Focus();

    internal string? SelectedDraftText()
    {
        var start = Math.Min(Composer.SelectionStart, Composer.SelectionEnd);
        var length = Math.Abs(Composer.SelectionEnd - Composer.SelectionStart);
        return length > 0 && Composer.Text is { } text && start + length <= text.Length ? text.Substring(start, length) : null;
    }

    private void LanguageChanged(object? sender, EventArgs args) => RefreshAppearance();
    private void DraftAttachmentsChanged(object? sender, NotifyCollectionChangedEventArgs args) => RenderDraftAttachments();

    private void ChatChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(Chat.ActiveId) && renderedConversation != Chat.ActiveId) ResetMessages();
        if (args.PropertyName is nameof(Chat.StreamingText) or nameof(Chat.ShowStreaming))
        {
            streamDirty = true;
            if (!streamTimer.IsEnabled) streamTimer.Start();
        }
        RefreshControls();
    }

    private void RefreshControls()
    {
        if (!ReferenceEquals(observedChips, Chat.DraftAttachments))
        {
            if (observedChips is not null) observedChips.CollectionChanged -= DraftAttachmentsChanged;
            observedChips = Chat.DraftAttachments;
            observedChips.CollectionChanged += DraftAttachmentsChanged;
            RenderDraftAttachments();
        }
        post.IsEnabled = initialized && Chat.CanPost;
        ToolTip.SetTip(post, Chat.PostLabel);
        AutomationProperties.SetName(post, Chat.PostLabel);
        retry.IsVisible = Chat.CanRetry;
        stop.IsVisible = Chat.IsGenerating;
        Composer.IsEnabled = initialized && Chat.CanEditDraft;
        attach.IsEnabled = Composer.IsEnabled;
        paste.IsEnabled = Composer.IsEnabled;
        requestError.Text = Chat.RequestError;
        errorFrame.IsVisible = Chat.HasRequestError;
        ToolTip.SetTip(errorFrame, Chat.RequestReference);
        status.Text = Chat.ConversationStatus;
        status.IsVisible = !string.IsNullOrEmpty(status.Text);
        if (Composer.Text != Chat.DraftText)
        {
            syncingDraft = true;
            var caret = Math.Min(Composer.CaretIndex, Chat.DraftText.Length);
            Composer.Text = Chat.DraftText;
            Composer.CaretIndex = caret;
            syncingDraft = false;
        }
        foreach (var action in actions.GetVisualDescendants().OfType<Button>().Where(button => button.Tag is ReadingAction))
            action.IsEnabled = initialized && Chat.CanUseReadingActions;
        paste.IsVisible = floating;
    }

    private void SyncDraft()
    {
        if (!initialized || syncingDraft) return;
        var previous = Chat.DraftText;
        var next = Composer.Text ?? "";
        if (previous == next) return;
        var prefix = 0;
        while (prefix < previous.Length && prefix < next.Length && previous[prefix] == next[prefix]) prefix++;
        var suffix = 0;
        while (suffix < previous.Length - prefix && suffix < next.Length - prefix && previous[^(suffix + 1)] == next[^(suffix + 1)]) suffix++;
        Chat.EditDraftText(next, [new(prefix, previous.Length - prefix - suffix, next.Length - prefix - suffix)]);
    }

    private async void ComposerKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter && (args.KeyModifiers == KeyModifiers.Control || args.KeyModifiers == KeyModifiers.Meta))
        {
            args.Handled = true;
            await Run(Chat.PostAsync);
        }
        else if (args.Key == Key.V && args.KeyModifiers == KeyModifiers.Meta && OperatingSystem.IsMacOS())
        {
            // The host checks for image paste and otherwise leaves normal text editing to the textbox.
        }
    }

    private void ScrollWithArrowKeys(object? sender, KeyEventArgs args)
    {
        if (args.Handled || args.KeyModifiers != KeyModifiers.None || args.Key is not (Key.Up or Key.Down) ||
            !timelineArea.IsVisible || viewport.Extent.Height <= viewport.Viewport.Height) return;
        var focus = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (focus is TextBox { IsReadOnly: false } or ComboBox or ComboBoxItem or MenuItem) return;
        viewport.Offset = new Vector(viewport.Offset.X, Math.Clamp(viewport.Offset.Y + (args.Key == Key.Up ? -24 : 24), 0,
            Math.Max(0, viewport.Extent.Height - viewport.Viewport.Height)));
        args.Handled = true;
    }

    private void RefreshReadingActions()
    {
        while (actions.Children.Count > 3) actions.Children.RemoveAt(3);
        var reading = Chat.GetReadingActions();
        for (var index = 0; index < reading.Count; index++)
        {
            var action = reading[index];
            var button = Button(action.Name, () => Run(() => Chat.SubmitQuickActionAsync(action, SelectedDraftText())));
            button.Content = new TextBlock { Text = action.Name, MaxWidth = 94, TextTrimming = TextTrimming.CharacterEllipsis };
            button.Tag = action;
            button.Classes.Add("reading-action");
            button.MinHeight = 29;
            button.FontSize = 13;
            button.Padding = new Thickness(9, 3);
            button.Margin = new Thickness(0, 0, 3, 0);
            button.VerticalAlignment = VerticalAlignment.Center;
            ToolTip.SetTip(button, new TextBlock { Text = action.Hint, MaxWidth = 340, TextWrapping = TextWrapping.Wrap });
            AutomationProperties.SetName(button, action.Name);
            if (index == reading.Count - 1)
            {
                var tail = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                tail.Children.Add(button);
                var plus = IconButton("Add", L("Chat.ReadingActionSettings"), () => Invoke(ReadingSettingsRequested));
                plus.Width = 25;
                plus.Height = 29;
                plus.Classes.Add("reading-plus");
                if (plus.Content is Control glyph)
                {
                    plus.Content = null;
                    glyph.Width = glyph.Height = 8;
                    var circle = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Child = glyph,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                    circle.Bind(Border.BackgroundProperty, new DynamicResourceExtension("AccentSoft"));
                    plus.Content = circle;
                }
                tail.Children.Add(plus);
                actions.Children.Add(tail);
            }
            else actions.Children.Add(button);
        }
    }

    private void MessagesChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.Action == NotifyCollectionChangedAction.Add && args.NewItems is { Count: 1 } && args.NewItems[0] is ChatMessage message)
        {
            if (message.Role == ChatRole.Assistant && live is { } reply)
            {
                RenderRow(reply, message);
                live = null;
                streamDirty = false;
                streamTimer.Stop();
                rows.Add(reply);
                UpdateWelcome();
                return;
            }
            if (message.Role == ChatRole.User) ClearAnchor();
            var nearEnd = viewport.Extent.Height - viewport.Offset.Y - viewport.Viewport.Height <= 24;
            var row = CreateRow(message);
            rows.Insert(Math.Clamp(args.NewStartingIndex, 0, rows.Count), row);
            timeline.Children.Insert(Math.Clamp(args.NewStartingIndex, 0, timeline.Children.Count), row.Container);
            UpdateWelcome();
            if (nearEnd && anchored is null) QueueScroll(toEnd: true);
            return;
        }
        if (args.Action == NotifyCollectionChangedAction.Replace && args.NewItems is { Count: 1 } &&
            args.NewItems[0] is ChatMessage edited && args.NewStartingIndex >= 0 && args.NewStartingIndex < rows.Count)
        {
            RenderRow(rows[args.NewStartingIndex], edited);
            return;
        }
        ResetMessages();
    }

    private void ResetMessages()
    {
        renderVersion++;
        ClearAnchor();
        streamTimer.Stop();
        live = null;
        streamDirty = false;
        rows.Clear();
        timeline.Children.Clear();
        renderedConversation = Chat.ActiveId;
        foreach (var bitmap in thumbnails.Values) bitmap.Dispose();
        thumbnails.Clear();
        foreach (var message in Chat.Messages)
        {
            var row = CreateRow(message);
            rows.Add(row);
            timeline.Children.Add(row.Container);
        }
        RenderDraftAttachments();
        UpdateWelcome();
        QueueScroll(toEnd: true);
    }

    private MessageRow CreateRow(ChatMessage message)
    {
        var content = new StackPanel();
        var host = new Border
        {
            Child = content, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9),
            Padding = new Thickness(15, 12), VerticalAlignment = VerticalAlignment.Top
        };
        host.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Line"));
        host.Bind(Border.BackgroundProperty, new DynamicResourceExtension(message.Role == ChatRole.User ? "AccentSoft" : "CardSurface"));
        host.HorizontalAlignment = message.Role == ChatRole.User ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        host.MaxWidth = message.Role == ChatRole.User ? 720 : 960;
        host.Margin = message.Role == ChatRole.User ? new Thickness(30, 3, 0, 5) : new Thickness(0, 4, 10, 7);
        AutomationProperties.SetName(host, L(message.Role == ChatRole.User ? "Chat.You" : "Chat.Assistant"));
        var container = new Grid();
        container.Children.Add(host);
        var row = new MessageRow(message, container, host, content);
        RenderRow(row, message);
        return row;
    }

    private void RenderRow(MessageRow row, ChatMessage message)
    {
        row.Message = message;
        row.Rendered = message.Text;
        row.Content.Children.Clear();
        if (!string.IsNullOrWhiteSpace(message.Text))
            row.Content.Children.Add(TranscriptView.Render(message, workspace.Settings.ChatFontSize));
        foreach (var attachment in message.Attachments)
            row.Content.Children.Add(AttachmentButton(attachment, isDraft: false));
        row.Host.IsVisible = !string.IsNullOrWhiteSpace(message.Text) || message.Attachments.Count > 0;
    }

    private void RenderStream()
    {
        if (!streamDirty) return;
        streamDirty = false;
        if (Chat.ShowStreaming)
        {
            var text = Chat.StreamingText;
            if (string.IsNullOrWhiteSpace(text)) return;
            if (live is null)
            {
                live = CreateRow(new ChatMessage(Guid.Empty, Chat.ActiveId ?? Guid.Empty, ChatRole.Assistant, text, DateTimeOffset.UtcNow, []));
                timeline.Children.Add(live.Container);
            }
            else if (live.Rendered != text)
                RenderRow(live, live.Message with { Text = text });
            if (anchored != live)
            {
                ClearAnchor();
                anchored = live;
                pendingAnchor = true;
                QueueScroll();
            }
            UpdateWelcome();
        }
        else
        {
            if (live is not null)
            {
                timeline.Children.Remove(live.Container);
                if (anchored == live) ClearAnchor();
                live = null;
            }
            streamTimer.Stop();
            UpdateWelcome();
        }
    }

    private void ClearAnchor()
    {
        if (anchored is not null) anchored.Container.MinHeight = 0;
        anchored = null;
        pendingAnchor = false;
    }

    private void QueueScroll(bool toEnd = false)
    {
        if (scrollQueued || (!toEnd && !pendingAnchor)) return;
        scrollQueued = true;
        var version = renderVersion;
        Dispatcher.UIThread.Post(() =>
        {
            scrollQueued = false;
            if (disposed || version != renderVersion || !timelineArea.IsVisible) return;
            if (pendingAnchor && anchored is { } row)
            {
                if (viewport.Viewport.Height <= 0) return;
                row.Container.MinHeight = viewport.Viewport.Height;
                timeline.UpdateLayout();
                var top = row.Container.TranslatePoint(default, timeline)?.Y;
                if (top is null) return;
                pendingAnchor = false;
                viewport.Offset = new Vector(viewport.Offset.X, top.Value);
            }
            else if (toEnd) viewport.ScrollToEnd();
        }, DispatcherPriority.Background);
    }

    private void UpdateWelcome() => welcome.IsVisible = rows.Count == 0 && live is null;

    private void RenderDraftAttachments()
    {
        chips.Children.Clear();
        foreach (var chip in Chat.DraftAttachments)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            var attachment = AttachmentButton(chip.Attachment, isDraft: true);
            content.Children.Add(attachment);
            var remove = IconButton("Close", L("Chat.RemoveAttachment"), () => { Chat.RemoveAttachment(chip); return Task.CompletedTask; });
            remove.Width = 27;
            remove.Height = 26;
            remove.VerticalAlignment = VerticalAlignment.Top;
            content.Children.Add(remove);
            var card = new Border { Child = content, CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 0, 5, 4) };
            card.Bind(Border.BackgroundProperty, new DynamicResourceExtension("AccentSoft"));
            ToolTip.SetTip(card, chip.Description);
            chips.Children.Add(card);
        }
    }

    private Button AttachmentButton(ChatAttachment reference, bool isDraft)
    {
        var label = new TextBlock { Text = reference.Name, MaxWidth = isDraft ? 180 : 310, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center };
        var preview = new Image { MaxWidth = isDraft ? 108 : 310, MaxHeight = isDraft ? 68 : 190,
            Stretch = Stretch.Uniform, IsVisible = false, Margin = isDraft ? new Thickness(0, 0, 6, 0) : new Thickness(0, 0, 0, 4) };
        var panel = new StackPanel { Orientation = isDraft ? Orientation.Horizontal : Orientation.Vertical };
        panel.Children.Add(preview);
        panel.Children.Add(label);
        var button = Button("", () => Run(async () =>
        {
            var attachment = await LoadAttachment(reference);
            if (attachment is not null && InspectAttachmentRequested is { } inspect) await inspect(attachment);
        }));
        button.Content = panel;
        button.Padding = isDraft ? new Thickness(6, 3) : new Thickness(7, 5);
        button.MinHeight = isDraft ? 25 : 23;
        button.Margin = isDraft ? new Thickness(0) : new Thickness(0, 3, 0, 0);
        button.MaxWidth = isDraft ? 220 : double.PositiveInfinity;
        button.HorizontalAlignment = HorizontalAlignment.Left;
        ToolTip.SetTip(button, reference.Context?.WindowTitle);
        AutomationProperties.SetName(button, reference.Name);
        if (AiImage.SupportsMediaType(reference.MediaType))
        {
            button.ContextMenu = new ContextMenu { ItemsSource = new[]
            {
                Menu(L("Chat.CopyImage"), () => Run(async () => { if (await LoadAttachment(reference) is { } attachment && CopyImageRequested is { } copy) await copy(attachment); })),
                Menu(L("Chat.SaveImageAs"), () => Run(async () => { if (await LoadAttachment(reference) is { } attachment && SaveImageRequested is { } save) await save(attachment); }))
            } };
            var version = renderVersion;
            _ = LoadPreview();
            Point? start = null;
            button.AddHandler(PointerPressedEvent, (_, args) => { if (args.GetCurrentPoint(button).Properties.IsLeftButtonPressed) start = args.GetPosition(button); }, RoutingStrategies.Tunnel);
            button.AddHandler(PointerMovedEvent, async (_, args) =>
            {
                if (start is not { } origin || !args.GetCurrentPoint(button).Properties.IsLeftButtonPressed) { start = null; return; }
                var point = args.GetPosition(button);
                if (Math.Abs(point.X - origin.X) < 6 && Math.Abs(point.Y - origin.Y) < 6) return;
                start = null;
                args.Handled = true;
                await Run(() => DragImage(reference, args));
            }, RoutingStrategies.Tunnel);

            async Task LoadPreview()
            {
                try
                {
                    if (!thumbnails.TryGetValue(reference.Id, out var bitmap))
                    {
                        var attachment = await LoadAttachment(reference);
                        if (attachment?.Data is not { Length: > 0 } data || disposed || version != renderVersion) return;
                        using var bytes = new MemoryStream(data, writable: false);
                        bitmap = Bitmap.DecodeToWidth(bytes, isDraft ? 216 : 620);
                        if (thumbnails.TryGetValue(reference.Id, out var alreadyLoaded))
                        {
                            bitmap.Dispose();
                            bitmap = alreadyLoaded;
                        }
                        else thumbnails[reference.Id] = bitmap;
                    }
                    if (disposed || version != renderVersion) return;
                    preview.Source = bitmap;
                    preview.IsVisible = true;
                }
                catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException) { }
            }
        }
        return button;
    }

    private Task<ChatAttachment?> LoadAttachment(ChatAttachment attachment) => attachment.Data is not null || attachment.Text is not null ?
        Task.FromResult<ChatAttachment?>(attachment) : Chat.ReadAttachmentAsync(attachment.Id, reportFailure: false);

    private async Task DragImage(ChatAttachment reference, PointerEventArgs args)
    {
        if (await LoadAttachment(reference) is not { Data: { } data } attachment || TopLevel.GetTopLevel(this) is not { } top) return;
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "LECTOR-ImageTransfers"));
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("The image transfer folder is redirected.");
        foreach (var expired in directory.EnumerateFiles().Where(file => file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)))
            if (!expired.Attributes.HasFlag(FileAttributes.ReparsePoint)) expired.Delete();
        var extension = attachment.MediaType switch { "image/jpeg" => ".jpg", "image/gif" => ".gif", "image/webp" => ".webp", _ => ".png" };
        var name = Path.GetFileNameWithoutExtension(attachment.Name);
        name = string.Concat(name.Take(64).Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        var path = Path.Combine(directory.FullName, $"{Guid.NewGuid():N}-{name}{extension}");
        await File.WriteAllBytesAsync(path, data);
        var file = await top.StorageProvider.TryGetFileFromPathAsync(path);
        if (file is null) { File.Delete(path); return; }
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.CreateFile(file));
        transfer.Add(DataTransferItem.Create(ImageDragMarker, "1"));
        if (await DragDrop.DoDragDropAsync(args, transfer, DragDropEffects.Copy) == DragDropEffects.None) File.Delete(path);
    }

    private void DragOver(object? sender, DragEventArgs args)
    {
        args.DragEffects = initialized && Chat.CanEditDraft && !args.DataTransfer.Contains(ImageDragMarker) && args.DataTransfer.TryGetFiles()?.Any() == true ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }

    private async void Drop(object? sender, DragEventArgs args)
    {
        if (args.DataTransfer.Contains(ImageDragMarker)) return;
        var files = args.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().ToArray() ?? [];
        if (files.Length == 0 || ImportFilesRequested is null || !Chat.CanEditDraft) return;
        args.Handled = true;
        await Run(() => ImportFilesRequested(files));
    }

    private static MenuItem Menu(string label, Func<Task> action)
    {
        var item = new MenuItem { Header = label };
        item.Click += async (_, _) => await action();
        return item;
    }

    private Task Invoke(Func<Task>? action) => action is null ? Task.CompletedTask : Run(action);
    private async Task Run(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            Chat.SetStatus(error is AiProviderException ? ConversationManager.RequestErrorResource(error) : "Common.LocalOperationFailed");
            status.Text = error is AiProviderException ? L(ConversationManager.RequestErrorResource(error)) : error.Message;
            status.IsVisible = true;
        }
    }

    private static string L(string key) => Localizer.Text(key);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        renderVersion++;
        streamTimer.Stop();
        if (keyboardHost is not null) keyboardHost.KeyDown -= ScrollWithArrowKeys;
        Chat.Messages.CollectionChanged -= MessagesChanged;
        if (observedChips is not null) observedChips.CollectionChanged -= DraftAttachmentsChanged;
        Chat.PropertyChanged -= ChatChanged;
        Localizer.Changed -= LanguageChanged;
        foreach (var bitmap in thumbnails.Values) bitmap.Dispose();
        thumbnails.Clear();
    }

    private static Button IconButton(string icon, string label, Func<Task> action)
    {
        var data = icon switch
        {
            "Post" => "M 12 19 L 12 5 M 6.5 10.5 L 12 5 L 17.5 10.5",
            "Attach" => "M 20.8 11.1 L 12 20 A 5.5 5.5 0 0 1 4.2 12.2 L 14 2.4 A 3.7 3.7 0 0 1 19.2 7.6 L 9.4 17.4 A 1.9 1.9 0 0 1 6.7 14.7 L 15.7 5.7",
            "Capture" => "M 3 9 L 3 5 A 2 2 0 0 1 5 3 L 9 3 M 15 3 L 19 3 A 2 2 0 0 1 21 5 L 21 9 M 21 15 L 21 19 A 2 2 0 0 1 19 21 L 15 21 M 9 21 L 5 21 A 2 2 0 0 1 3 19 L 3 15 M 8 12 L 16 12 M 12 8 L 12 16",
            "Paste" => "M 8 6 L 6 6 A 2 2 0 0 0 4 8 L 4 18 A 2 2 0 0 0 6 20 L 18 20 A 2 2 0 0 0 20 18 L 20 8 A 2 2 0 0 0 18 6 L 16 6 M 8 4 L 16 4 L 16 8 L 8 8 Z",
            "Add" => "M 4 12 L 20 12 M 12 4 L 12 20",
            _ => "M 6 6 L 18 18 M 18 6 L 6 18"
        };
        var glyph = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(data), Width = 18, Height = 18,
            Stretch = Stretch.Uniform, StrokeThickness = icon == "Post" ? 2 : 1.5, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round };
        var button = Button("", action);
        glyph.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, button.GetObservable(Avalonia.Controls.Button.ForegroundProperty));
        button.Content = glyph;
        button.Classes.Add("icon");
        button.Width = 34;
        button.Height = 33;
        button.MinHeight = 0;
        button.Padding = new Thickness(1);
        button.Margin = new Thickness(0);
        button.Background = Brushes.Transparent;
        button.BorderBrush = Brushes.Transparent;
        button.BorderThickness = new Thickness(1);
        ToolTip.SetTip(button, label);
        AutomationProperties.SetName(button, label);
        return button;
    }
}
