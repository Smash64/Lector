using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Lector.Core;

namespace Lector.App;

public partial class ChatSurface : UserControl
{
    private ConversationManager? watched;
    private Window? keyboardHost;
    private readonly List<Button> readingButtons = [];
    private bool timelineScrollQueued;
    private bool scrollToEndPending;
    private readonly ResettableObservableCollection<TranscriptMessage> transcriptRows = [];
    private TranscriptMessage? liveReply;
    private TranscriptMessage? anchoredReply;
    private TranscriptMessage? pendingReplyAnchor;
    public event Action? AttachRequested;
    public event Action? CaptureRequested;
    public event Action? ClipboardRequested;
    internal event Action? ReadingActionSettingsRequested;

    public ChatSurface()
    {
        InitializeComponent();
        Timeline.ItemsSource = transcriptRows;
        Timeline.IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is true)
            {
                ReplyMath.WarmUp();
                QueueTimelineScroll();
            }
        };
        InitializeImageImport();
        DataContextChanged += (_, _) => UpdateSource();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateSource();
        Localizer.Changed -= ReadingLanguageChanged;
        Localizer.Changed += ReadingLanguageChanged;
        var host = Window.GetWindow(this);
        if (ReferenceEquals(host, keyboardHost))
            return;

        if (keyboardHost is not null)
            keyboardHost.PreviewKeyDown -= ScrollWithArrowKeys;
        keyboardHost = host;
        if (keyboardHost is not null)
            keyboardHost.PreviewKeyDown += ScrollWithArrowKeys;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Detach();
        Localizer.Changed -= ReadingLanguageChanged;
        if (keyboardHost is not null)
            keyboardHost.PreviewKeyDown -= ScrollWithArrowKeys;
        keyboardHost = null;
    }

    internal void SetCompact(bool compact)
    {
        TimelineArea.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        TimelineRow.Height = compact ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
    }

    internal void ShowClipboardAction(bool show) =>
        ClipboardButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

    internal void RefreshReadingActions()
    {
        foreach (var button in readingButtons)
            if (button.Parent is Panel panel)
                panel.Children.Remove(button);
        readingButtons.Clear();
        if (watched is not { } manager)
            return;

        var actions = manager.GetReadingActions();
        for (var index = 0; index < actions.Count; index++)
        {
            var action = actions[index];
            var button = new Button
            {
                Content = new TextBlock { Text = action.Name, MaxWidth = 94, TextTrimming = TextTrimming.CharacterEllipsis },
                ToolTip = new TextBlock { Text = action.Hint, MaxWidth = 340, TextWrapping = TextWrapping.Wrap },
                VerticalAlignment = VerticalAlignment.Center
            };
            button.SetResourceReference(StyleProperty, "ReadingActionButton");
            AutomationProperties.SetName(button, action.Name);
            AutomationProperties.SetHelpText(button, action.Hint);
            button.SetBinding(IsEnabledProperty, new Binding(nameof(ConversationManager.CanUseReadingActions)) { Source = manager });
            button.Click += async (_, _) =>
            {
                if (ReferenceEquals(watched, manager))
                    await manager.SubmitQuickActionAsync(action, Composer.SelectedText);
            };
            // Keep the plus with the last action when a narrow composer wraps.
            if (index == actions.Count - 1)
                ReadingActionTail.Children.Insert(0, button);
            else
                ComposerTools.Children.Insert(ComposerTools.Children.IndexOf(ReadingActionTail), button);
            readingButtons.Add(button);
        }
    }

    private void ReadingActionsSettings_Click(object sender, RoutedEventArgs e) => ReadingActionSettingsRequested?.Invoke();

    private void ReadingLanguageChanged(object? sender, EventArgs e) => RefreshReadingActions();

    private void UpdateSource()
    {
        var manager = DataContext as ConversationManager;
        if (!ReferenceEquals(watched, manager))
        {
            Detach();
            watched = manager;
            if (watched is not null)
            {
                watched.Messages.CollectionChanged += Messages_Changed;
                watched.PropertyChanged += Conversation_Changed;
            }
            ResetTranscript();
            UpdateLiveReply();
            UpdateTimeline(scrollToEnd: pendingReplyAnchor is null);
            RefreshReadingActions();
        }
    }

    private void Detach()
    {
        if (watched is not null)
        {
            watched.Messages.CollectionChanged -= Messages_Changed;
            watched.PropertyChanged -= Conversation_Changed;
        }
        watched = null;
    }

    private void Conversation_Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ConversationManager.ShowStreaming) or nameof(ConversationManager.StreamingText))
            UpdateLiveReply();
    }

    private void UpdateLiveReply()
    {
        if (watched is { ShowStreaming: true } manager)
        {
            if (liveReply is null)
            {
                liveReply = new TranscriptMessage();
                transcriptRows.Add(liveReply);
            }
            liveReply.SetText(manager.StreamingText);
            AnchorReplyOnce(liveReply);
        }
        else if (liveReply is { } unfinished)
        {
            liveReply = null;
            if (ReferenceEquals(unfinished, anchoredReply))
                ClearReplyAnchor();
            transcriptRows.Remove(unfinished);
        }
    }

    private void AnchorReplyOnce(TranscriptMessage reply)
    {
        if (!reply.HasContent || ReferenceEquals(reply, anchoredReply))
            return;
        ClearReplyAnchor();
        anchoredReply = pendingReplyAnchor = reply;
        scrollToEndPending = false;
        QueueTimelineScroll();
    }

    private void Messages_Changed(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var nearEnd = TranscriptScrollViewer.ScrollableHeight - TranscriptScrollViewer.VerticalOffset <= 24;
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is { Count: 1 } && e.NewItems[0] is ChatMessage added)
        {
            if (added.Role == ChatRole.Assistant && liveReply is { } reply)
            {
                // Keep the same visual row and its viewport position as the reply is saved.
                liveReply = null;
                reply.Complete(added);
                AnchorReplyOnce(reply);
                UpdateTimeline(scrollToEnd: false);
                return;
            }
            if (added.Role == ChatRole.User)
                ClearReplyAnchor();
            transcriptRows.Insert(e.NewStartingIndex, new TranscriptMessage(added));
            UpdateTimeline(scrollToEnd: nearEnd && anchoredReply is null);
        }
        else if (e.Action == NotifyCollectionChangedAction.Replace && e.NewItems is { Count: 1 } && e.NewItems[0] is ChatMessage edited)
        {
            transcriptRows[e.NewStartingIndex] = new TranscriptMessage(edited);
            UpdateTimeline(scrollToEnd: false);
        }
        else
        {
            ResetTranscript();
            UpdateTimeline(scrollToEnd: true);
        }
    }

    private void ResetTranscript()
    {
        ClearReplyAnchor();
        liveReply = null;
        transcriptRows.ReplaceAll(watched?.Messages.Select(message => new TranscriptMessage(message)) ?? []);
    }

    private void ClearReplyAnchor()
    {
        var previous = anchoredReply;
        pendingReplyAnchor = anchoredReply = null;
        previous?.SetMinimumHeight(0);
    }

    private void UpdateTimeline(bool scrollToEnd)
    {
        Welcome.Visibility = transcriptRows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        scrollToEndPending |= scrollToEnd;
        QueueTimelineScroll();
    }

    private void QueueTimelineScroll()
    {
        if (timelineScrollQueued || !Timeline.IsVisible || (pendingReplyAnchor is null && !scrollToEndPending))
            return;

        timelineScrollQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            try
            {
                if (!Timeline.IsVisible)
                    return;
                var viewport = TranscriptScrollViewer;
                if (viewport.ViewportHeight <= 0)
                    return;
                if (pendingReplyAnchor is { } reply)
                    ScrollToReplyStart(viewport, reply);
                else if (scrollToEndPending)
                {
                    scrollToEndPending = false;
                    if (transcriptRows.Count > 0)
                        viewport.ScrollToVerticalOffset(viewport.ScrollableHeight);
                }
            }
            finally
            {
                timelineScrollQueued = false;
            }
        }));
    }

    private void Transcript_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource))
            return;
        if (anchoredReply is { } reply && e.ViewportHeightChange != 0 && e.ViewportHeight > 0)
            reply.SetMinimumHeight(e.ViewportHeight);
        QueueTimelineScroll();
    }

    private void Transcript_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        // Rich text editors can request a caret scroll when their document is replaced.
        // During a reply, only explicit scrolling should move the transcript.
        if (anchoredReply is not null)
            e.Handled = true;
    }

    private void ScrollToReplyStart(ScrollViewer viewport, TranscriptMessage reply)
    {
        // Reserve trailing room for a short reply so its first line can still reach the top.
        reply.SetMinimumHeight(viewport.ViewportHeight);
        viewport.UpdateLayout();
        if (Timeline.ItemContainerGenerator.ContainerFromItem(reply) is not FrameworkElement container)
            return;

        // Both items share an unvirtualized content origin, so this is a fixed pixel offset.
        var top = container.TranslatePoint(new Point(), Timeline).Y;
        pendingReplyAnchor = null;
        scrollToEndPending = false;
        viewport.ScrollToVerticalOffset(top);
    }

    private void ScrollWithArrowKeys(object sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key is not (Key.Up or Key.Down) || Keyboard.Modifiers != ModifierKeys.None ||
            !Timeline.IsVisible || TranscriptScrollViewer.ScrollableHeight <= 0 ||
            Keyboard.FocusedElement is TextBoxBase { IsReadOnly: false } or ComboBox or ComboBoxItem or MenuItem)
            return;

        if (e.Key == Key.Up)
            TranscriptScrollViewer.LineUp();
        else
            TranscriptScrollViewer.LineDown();
        e.Handled = true;
    }

    private async void Post_Click(object sender, RoutedEventArgs e)
    {
        if (watched is not null)
            await watched.PostAsync();
    }

    private async void Composer_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && watched?.CanPost == true)
        {
            e.Handled = true;
            await watched.PostAsync();
        }
    }

    private void Composer_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox editor && watched is not null)
            watched.EditDraftText(editor.Text, e.Changes.Select(change =>
                new DraftTextEdit(change.Offset, change.RemovedLength, change.AddedLength)));
    }

    private void RemoveAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AttachmentChip chip })
            watched?.RemoveAttachment(chip);
    }

    private void Attach_Click(object sender, RoutedEventArgs e) => AttachRequested?.Invoke();
    private void Capture_Click(object sender, RoutedEventArgs e) => CaptureRequested?.Invoke();
    private async void Clipboard_Click(object sender, RoutedEventArgs e)
    {
        if (!await TryPasteClipboardImageAsync())
            ClipboardRequested?.Invoke();
    }
    private void CancelGeneration_Click(object sender, RoutedEventArgs e) => watched?.CancelGeneration();
    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (watched is not null)
            await watched.RetryAsync();
    }

    private async void AttachmentImage_Loaded(object sender, RoutedEventArgs e) =>
        await LoadAttachmentImageAsync((Image)sender);

    private async void AttachmentImage_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        await LoadAttachmentImageAsync((Image)sender);

    private void AttachmentImage_Unloaded(object sender, RoutedEventArgs e) => ClearAttachmentImage((Image)sender);

    private async Task LoadAttachmentImageAsync(Image image)
    {
        ClearAttachmentImage(image);
        if (!image.IsLoaded || watched is not { } manager || AttachmentFromContext(image.DataContext) is not { } attachment ||
            !attachment.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            return;

        var isDraft = image.DataContext is AttachmentChip;
        using var load = new CancellationTokenSource();
        image.Tag = load;
        try
        {
            var bytes = attachment.Data ?? (await manager.ReadAttachmentAsync(attachment.Id, reportFailure: false, ct: load.Token))?.Data;
            if (bytes is not { Length: > 0 } || load.IsCancellationRequested)
                return;

            var preview = await Task.Run(() => ImageFormats.Decode(bytes, isDraft ? 216 : 620), load.Token);
            if (load.IsCancellationRequested)
                return;

            image.Source = preview;
            image.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or
            IOException or FormatException or NotSupportedException or COMException)
        {
            // A file that cannot be rendered inline remains available through its attachment button.
        }
        finally
        {
            if (ReferenceEquals(image.Tag, load))
                image.Tag = null;
        }
    }

    private static void ClearAttachmentImage(Image image)
    {
        if (image.Tag is CancellationTokenSource load)
            load.Cancel();
        image.Tag = null;
        image.Source = null;
        image.Visibility = Visibility.Collapsed;
    }

    private static ChatAttachment? AttachmentFromContext(object? context) => context switch
    {
        AttachmentChip draft => draft.Attachment,
        ChatAttachment saved => saved,
        _ => null
    };

    private async void InspectAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || watched is null || Window.GetWindow(this) is not { } owner ||
            AttachmentFromContext(button.DataContext) is not { } item)
            return;
        if (item is { Data: null, Text: null })
        {
            if (await watched.ReadAttachmentAsync(item.Id) is not { } saved)
                return;
            item = saved;
        }

        try
        {
            var preview = new Window
            {
                Title = item.Name, Width = 670, Height = 490, MinWidth = 385, MinHeight = 260,
                Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false
            };
            var layout = new DockPanel { Margin = new Thickness(15) };
            var close = new Button { IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
            close.SetResourceReference(ContentControl.ContentProperty, "Chat.Cancel");
            DockPanel.SetDock(close, Dock.Bottom);
            layout.Children.Add(close);
            if (item.Context is { } context)
            {
                var method = context.Method switch
                {
                    "uia-selection" => "Chat.SelectionChip",
                    "clipboard" => "Chat.ClipboardChip",
                    "screen-capture" => "Chat.ScreenshotChip",
                    "reviewed-ocr" => "Chat.OcrChip",
                    _ => "Chat.Attach"
                };
                var source = string.Join(" · ", new[]
                {
                    Localizer.Text(method), context.ProcessName, context.WindowTitle,
                    context.CapturedAt.ToLocalTime().ToString("g", Localizer.Culture)
                }.Where(value => !string.IsNullOrWhiteSpace(value)));
                var details = new TextBlock { Text = source, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
                DockPanel.SetDock(details, Dock.Top);
                layout.Children.Add(details);
            }

            if (item.Data is { } bytes && item.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                layout.Children.Add(new Image { Source = await Task.Run(() => ImageFormats.Decode(bytes)) });
            else if (item.Text is not null || item.Data is { } &&
                     (item.MediaType.StartsWith("text/", StringComparison.Ordinal) || item.MediaType == "application/json"))
                layout.Children.Add(new TextBox
                {
                    Text = item.Text ?? Encoding.UTF8.GetString(item.Data!),
                    IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top
                });
            else
                layout.Children.Add(new TextBlock { Text = item.Name, TextWrapping = TextWrapping.Wrap });
            preview.Content = layout;
            if (owner.IsVisible)
                preview.ShowDialog();
        }
        catch (Exception) { watched?.SetStatus("Chat.AttachmentFailed"); }
    }
}
