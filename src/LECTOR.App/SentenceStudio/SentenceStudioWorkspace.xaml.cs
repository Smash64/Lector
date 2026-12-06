using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using Lector.Core.SentenceStudio;
using Lector.Infrastructure.ChatGpt;

namespace Lector.App.SentenceStudio;

public partial class SentenceStudioWorkspace : UserControl
{
    private ConversationManager? manager;
    private SentenceStudioHistory? history;
    private long historyListRevision;
    private bool deletingHistory;
    private bool archiveSourceWasVisible;
    private CancellationTokenSource? currentRequest;
    private string? analysisSource;
    private string? displayedSource;
    private string? statusKey;
    private string currentActionLabel = "Studio.Analyze";
    private long viewRevision;
    private bool closed;

    public SentenceStudioWorkspace()
    {
        InitializeComponent();
        DataObject.AddPastingHandler(SourceEditor, JoinPastedSourceLines);
    }

    internal event Action? CloseRequested;

    internal void Open(ConversationManager owner, SentenceStudioHistory store)
    {
        manager = owner;
        history = store;
        SetSourceEditorVisible(true);
        SetEditingState();
        Preview("");
    }

    internal void Discard()
    {
        closed = true;
        viewRevision++;
        currentRequest?.Cancel();
        CloseArchive(restoreSource: false);
    }

    internal void Escape()
    {
        if (!CloseHistoryPopup() && !TryLeaveArchive() && !AnalysisView.ExitStructureFullScreen() && !AnalysisView.ClearFocusMode())
            CloseRequested?.Invoke();
    }

    private void Close_Click(object sender, RoutedEventArgs args)
    {
        if (!CloseArchive())
            CloseRequested?.Invoke();
    }

    private void Workspace_PreviewKeyDown(object sender, KeyEventArgs args) => HandleStudioKey(args);

    internal void HandleStudioKey(KeyEventArgs args)
    {
        var modifiers = Keyboard.Modifiers;
        if (ArchiveHost.Visibility == Visibility.Visible)
        {
            if (args.Key == Key.Escape && modifiers == ModifierKeys.None)
                args.Handled = TryLeaveArchive();
            return;
        }
        if (args.Key == Key.F11 && modifiers == ModifierKeys.None)
        {
            AnalysisView.ToggleStructureFullScreen();
            args.Handled = true;
        }
        else if (args.Key == Key.Escape && modifiers == ModifierKeys.None)
            args.Handled = CloseHistoryPopup() || AnalysisView.ExitStructureFullScreen();
        else if (!HistoryPopup.IsOpen && !SourceEditor.IsKeyboardFocusWithin)
            args.Handled = AnalysisView.TryMoveLevelShortcut(args.Key, modifiers);
    }

    private void Stop_Click(object sender, RoutedEventArgs args) => currentRequest?.Cancel();

    private async void Analyze_Click(object sender, RoutedEventArgs args)
    {
        CloseArchive(restoreSource: false);
        await AnalyzeAsync();
    }

    private async Task AnalyzeAsync()
    {
        if (manager is null || currentRequest is not null || !HasAnalyzableSource())
            return;

        var source = PrepareEditedSource();
        var revision = ++viewRevision;
        using var request = new CancellationTokenSource();
        currentRequest = request;
        SetEditingState();
        SetStatus("Studio.Analyzing");
        SetSourceEditorVisible(false);
        try
        {
            var options = manager.GetSentenceAnalysisOptions();
            var forceRefresh = source == analysisSource;
            if (source != displayedSource)
                ApplyAnalysis(new SentenceAnalysis(source), analyzed: false);

            if (!forceRefresh && history is { } local)
            {
                var saved = await local.FindAsync(source, options, request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (!OwnsView(revision))
                    return;
                if (saved is not null && HasUsefulAnalysis(saved))
                {
                    ApplyAnalysis(saved, analyzed: true);
                    SetStatus(null);
                    return;
                }
            }

            var receiving = true;
            var progress = new Progress<SentenceSpinePreview>(spine =>
            {
                if (receiving && OwnsView(revision) && !request.IsCancellationRequested)
                    AnalysisView.ShowSpinePreview(spine);
            });
            SentenceAnalysisResult? result;
            try { result = await manager.AnalyzeSentenceAsync(source, options, request.Token, progress); }
            finally
            {
                receiving = false;
                AnalysisView.ShowSpinePreview(null);
            }
            request.Token.ThrowIfCancellationRequested();
            if (!OwnsView(revision))
                return;
            if (result is null)
            {
                SetStatus("Studio.Connect");
                return;
            }

            var analysis = result.Result.Analysis;
            if (!HasUsefulAnalysis(analysis))
            {
                SetStatus(analysisSource == source ? "Studio.Timeout" : "Studio.NoStructure");
                return;
            }
            ApplyAnalysis(analysis, analyzed: true);
            SetStatus(null);

            if (history is { } store)
            {
                try { await store.SaveAsync(analysis, result.Result.Issues.Count == 0 ? options : null); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (OwnsView(revision))
                        SetStatus("Studio.HistorySaveFailed");
                }
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (OwnsView(revision))
                SetStatus(null);
        }
        catch (TimeoutException)
        {
            if (OwnsView(revision))
                SetStatus("Studio.Timeout");
        }
        catch (ChatGptServiceException error)
        {
            if (OwnsView(revision))
                SetStatus(ConversationManager.RequestErrorResource(error));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (OwnsView(revision))
                SetStatus("Studio.Failed");
        }
        finally
        {
            currentRequest = null;
            if (!closed)
                SetEditingState();
        }
    }

    private string PrepareEditedSource()
    {
        var original = SourceEditor.Text;
        var cleaned = SentenceSourceCleaner.Prepare(original);
        if (cleaned != original)
            SourceEditor.Text = cleaned;
        return cleaned;
    }

    private static void JoinPastedSourceLines(object sender, DataObjectPastingEventArgs args)
    {
        // When editing inside a passage, join lines after paste with both surrounding fragments available.
        if (sender is not TextBox editor || editor.SelectionLength != editor.Text.Length ||
            args.DataObject.GetData(args.FormatToApply) is not string text)
            return;

        var cleaned = SentenceSourceCleaner.JoinWrappedLines(text);
        if (cleaned != text)
        {
            args.DataObject = new DataObject(DataFormats.UnicodeText, cleaned);
            args.FormatToApply = DataFormats.UnicodeText;
        }
    }

    private void ToggleSource_Click(object sender, RoutedEventArgs args)
    {
        CloseArchive(restoreSource: false);
        var opening = SourcePanel.Visibility != Visibility.Visible;
        SetSourceEditorVisible(opening);
        if (opening || currentRequest is not null)
            return;
        var source = PrepareEditedSource();
        if (source != displayedSource)
            Preview(source);
    }

    private void SetSourceEditorVisible(bool show)
    {
        SourcePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
            SourceEditor.Focus();
    }

    private void Source_Changed(object sender, TextChangedEventArgs args)
    {
        if (manager is not null)
        {
            if (statusKey == "Studio.SourceTooLong" && SourceEditor.Text.Length <= SentenceAnalysisService.MaximumSourceLength)
                SetStatus(null);
            SetEditingState();
        }
    }

    private bool HasAnalyzableSource() =>
        !string.IsNullOrWhiteSpace(SourceEditor.Text) && SourceEditor.Text.Length <= SentenceAnalysisService.MaximumSourceLength;

    private void SetEditingState()
    {
        var busy = currentRequest is not null;
        AnalyzeButton.IsEnabled = !busy && HasAnalyzableSource();
        HistoryButton.IsEnabled = !busy && history is not null;
        ArchiveButton.IsEnabled = !busy && history is not null;
        SourceEditor.IsReadOnly = busy;
        StopButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        var desiredLabel = analysisSource == SourceEditor.Text ? "Studio.AnalyzeAgain" : "Studio.Analyze";
        if (desiredLabel != currentActionLabel)
        {
            currentActionLabel = desiredLabel;
            AnalyzeButton.SetResourceReference(ContentProperty, desiredLabel);
        }
        if (!busy && SourceEditor.Text.Length > SentenceAnalysisService.MaximumSourceLength)
            SetStatus("Studio.SourceTooLong");
    }

    private async void History_Click(object sender, RoutedEventArgs args)
    {
        if (currentRequest is not null || deletingHistory || history is not { } store || CloseHistoryPopup())
            return;

        CloseArchive();
        var revision = ++historyListRevision;
        HistoryEntries.Language = XmlLanguage.GetLanguage(Localizer.Culture.Name);
        SetHistoryMessage("Studio.HistoryLoading");
        HistoryPopup.IsOpen = true;
        try
        {
            var entries = await store.ListAsync();
            if (closed || !HistoryPopup.IsOpen || revision != historyListRevision)
                return;

            HistoryEntries.ItemsSource = new ObservableCollection<SentenceStudioHistory.Entry>(entries);
            SetHistoryMessage(entries.Count == 0 ? "Studio.HistoryEmpty" : null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!closed && HistoryPopup.IsOpen && revision == historyListRevision)
                SetHistoryMessage("Studio.HistoryReadFailed");
        }
    }

    internal bool CloseHistoryPopup()
    {
        if (!HistoryPopup.IsOpen)
            return false;

        var restoreFocus = HistoryPopup.Child?.IsKeyboardFocusWithin == true;
        HistoryPopup.IsOpen = false;
        if (restoreFocus)
            HistoryButton.Focus();
        return true;
    }

    private async void Archive_Click(object sender, RoutedEventArgs args)
    {
        if (CloseArchive() || currentRequest is not null || deletingHistory || history is not { } store)
            return;

        CloseHistoryPopup();
        AnalysisView.ExitStructureFullScreen();
        archiveSourceWasVisible = SourcePanel.Visibility == Visibility.Visible;
        SetSourceEditorVisible(false);
        AnalysisView.Visibility = Visibility.Collapsed;
        if (ArchiveHost.Content is not SentenceStudioArchive archive)
        {
            archive = new SentenceStudioArchive();
            archive.OpenRequested += OpenArchivedEntryAsync;
            ArchiveHost.Content = archive;
        }
        ArchiveHost.Visibility = Visibility.Visible;
        await archive.OpenAsync(store);
    }

    private bool TryLeaveArchive() => ArchiveHost.Visibility == Visibility.Visible &&
        ArchiveHost.Content is SentenceStudioArchive archive && (archive.TryEscape() || CloseArchive());

    private bool CloseArchive(bool restoreSource = true)
    {
        if (ArchiveHost.Visibility != Visibility.Visible || ArchiveHost.Content is not SentenceStudioArchive archive)
            return false;

        archive.Close();
        ArchiveHost.Visibility = Visibility.Collapsed;
        AnalysisView.Visibility = Visibility.Visible;
        if (restoreSource && archiveSourceWasVisible)
            SetSourceEditorVisible(true);
        return true;
    }

    private async Task OpenArchivedEntryAsync(SentenceStudioHistory.Entry entry)
    {
        await OpenSavedAnalysisAsync(entry);
    }

    internal Task OpenSavedAnalysisAsync(SentenceStudioHistory.Entry entry)
    {
        if (currentRequest is not null || deletingHistory)
            return Task.CompletedTask;

        CloseHistoryPopup();
        AnalysisView.ExitStructureFullScreen();
        CloseArchive(restoreSource: false);
        return OpenHistoryAsync(entry);
    }

    private void History_Closed(object? sender, EventArgs args)
    {
        historyListRevision++;
        HistoryEntries.ItemsSource = null;
    }

    private void History_PreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
            args.Handled = CloseHistoryPopup();
    }

    private async void OpenHistory_Click(object sender, RoutedEventArgs args)
    {
        if (deletingHistory || sender is not Button { DataContext: SentenceStudioHistory.Entry entry })
            return;

        CloseHistoryPopup();
        await OpenHistoryAsync(entry);
    }

    private async void DeleteHistory_Click(object sender, RoutedEventArgs args)
    {
        if (deletingHistory || history is not { } store ||
            sender is not Button { DataContext: SentenceStudioHistory.Entry entry } ||
            HistoryEntries.ItemsSource is not ObservableCollection<SentenceStudioHistory.Entry> entries)
            return;

        deletingHistory = true;
        HistoryEntries.IsEnabled = false;
        SetHistoryMessage(null);
        try
        {
            await store.DeleteAsync(entry);
            entries.Remove(entry);
            if (HistoryPopup.IsOpen && entries.Count == 0)
                SetHistoryMessage("Studio.HistoryEmpty");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (HistoryPopup.IsOpen)
                SetHistoryMessage("Studio.HistoryDeleteFailed");
        }
        finally
        {
            deletingHistory = false;
            HistoryEntries.IsEnabled = true;
        }
    }

    private async Task OpenHistoryAsync(SentenceStudioHistory.Entry entry)
    {
        if (currentRequest is not null || history is not { } store)
            return;

        var revision = ++viewRevision;
        SetStatus("Studio.HistoryLoading");
        try
        {
            var analysis = await store.ReadAsync(entry);
            if (!OwnsView(revision))
                return;
            if (!HasUsefulAnalysis(analysis))
            {
                SetStatus("Studio.HistoryReadFailed");
                return;
            }
            SourceEditor.Text = analysis.OriginalText;
            SetSourceEditorVisible(false);
            ApplyAnalysis(analysis, analyzed: true);
            SetStatus(null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            if (OwnsView(revision))
                SetStatus("Studio.HistoryReadFailed");
        }
    }

    private void SetHistoryMessage(string? resource)
    {
        HistoryMessage.Visibility = resource is null ? Visibility.Collapsed : Visibility.Visible;
        if (resource is not null)
            HistoryMessage.SetResourceReference(TextBlock.TextProperty, resource);
    }

    private void Preview(string source)
    {
        var revision = ++viewRevision;
        SetStatus(source.Length > SentenceAnalysisService.MaximumSourceLength ? "Studio.SourceTooLong" : null);
        try { ApplyAnalysis(new SentenceAnalysis(source), analyzed: false); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException or IOException)
        {
            if (OwnsView(revision))
                SetStatus("Studio.Failed");
        }
    }

    private void ApplyAnalysis(SentenceAnalysis analysis, bool analyzed)
    {
        var source = analysis.OriginalText;
        var preserve = displayedSource == source;
        analysisSource = analyzed ? source : null;
        displayedSource = source;
        analysis = analysis with { LegacyText = null };
        AnalysisView.ShowAnalysis(analysis, preserveState: preserve);
        SetEditingState();
    }

    private static bool HasUsefulAnalysis(SentenceAnalysis? analysis) =>
        analysis is not null && (analysis.Nodes.Any(node => node.NodeType != SyntaxNodeType.Sentence) ||
            analysis.Nodes.Count(node => node.ParentId is null) > 1);

    private bool OwnsView(long revision) => !closed && viewRevision == revision;

    private void SetStatus(string? key)
    {
        if (key == statusKey)
            return;
        statusKey = key;
        if (key is null)
            Status.Text = "";
        else
            Status.SetResourceReference(TextBlock.TextProperty, key);
        Status.Visibility = key is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
