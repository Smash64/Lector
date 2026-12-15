using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Lector.Core.SentenceStudio;

namespace Lector.App.SentenceStudio;

public partial class SentenceStudioView : UserControl
{
    private static readonly DependencyProperty ReadingFontSizeProperty = DependencyProperty.Register(
        "ReadingFontSize", typeof(double), typeof(SentenceStudioView),
        new PropertyMetadata((double)LectorSettings.DefaultChatFontSize,
            (element, _) => ((SentenceStudioView)element).ApplyReadingSize()));

    private double ReadingScale => (double)GetValue(ReadingFontSizeProperty) / LectorSettings.DefaultChatFontSize;

    private enum StudioMode { Blocks, Tree, Quick }

    private static readonly FontFamily ReadingFont = new("Georgia, Cambria, SimSun, Yu Mincho, Segoe UI");
    private sealed record SourceRun(Run Run, TextSpan Span);
    private sealed record BlockRow(string Id, string Label, SentenceCardBody Body, string Number, bool IsJunction,
        string? Summary, string? HoverText,
        string Rail, Thickness Indent, Thickness Padding,
        string DisclosureGlyph, string DisclosureLabel, Visibility DisclosureVisibility)
    {
        public bool HasHoverText => HoverText is not null;
        public string Text => Body.Text;
    }
    private sealed record ReadingPosition(double Original, double Blocks);

    private SentenceGraphView? graph;
    private readonly List<SourceRun> sourceRuns = [];
    private readonly Dictionary<Control, ScrollViewer> viewers = [];
    private IReadOnlyDictionary<string, BlockRow> blocksById = new Dictionary<string, BlockRow>();
    private (string Source, string? Language, TextSpan? Focus)? originalProjection;
    private TextSpan? originalHighlight;
    private bool selectingOriginal;
    private (IReadOnlyList<SyntaxNode> Nodes, string Source, string Locale)? blockProjection;
    private IReadOnlyList<SyntaxNode> renderedNodes = [];
    private SentenceStudioState? state;
    private StudioMode mode;
    private readonly DispatcherTimer previewTimer = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(160) };
    private bool structureFullScreen;
    private bool exportingImage;
    private TextSpan? selectionBeforeFullScreen;
    private bool updatingView;
    private int blockScrollRevision;
    private int readingScrollRevision;
    private double originalOffset;
    private double blockOffset;
    private ReadingPosition? beforeFocus;
    private bool? stacked;
    private GridLength wideOriginal = new(42, GridUnitType.Star);
    private GridLength wideAnalysis = new(58, GridUnitType.Star);

    internal event Action<bool>? StructureFullScreenChanged;
    internal SentenceStudioExportDefaults ExportDefaults { get; set; } = new(null);

    public SentenceStudioView()
    {
        InitializeComponent();
        ReadingList.ItemsSource = readingRows;
        previewTimer.Tick += (_, _) =>
        {
            previewTimer.Stop();
            if (mode != StudioMode.Quick && state is { IsPreview: true } current &&
                SpinePreviewPanel.DataContext is SentenceSpinePreview latest)
            {
                state = current.WithPreview(latest.Lines);
                RefreshPanels();
            }
        };
        ApplyReadingSize();
        SetResourceReference(ReadingFontSizeProperty, "ChatContentFontSize");
        Loaded += (_, _) =>
        {
            Localizer.Changed -= LocaleChanged;
            Localizer.Changed += LocaleChanged;
            SetLayout(ActualWidth);
            RefreshPanels();
            RestoreReadingPosition();
        };
        Unloaded += (_, _) =>
        {
            Localizer.Changed -= LocaleChanged;
            previewTimer.Stop();
            SetSelectingOriginal(false);
            readingScrollRevision++;
            blockScrollRevision++;
            viewers.Clear();
        };
        SizeChanged += (_, e) => SetLayout(e.NewSize.Width);
        OriginalText.AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler(Original_MouseUp), true);
        OriginalText.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(Original_ScrollChanged));
        BlocksList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(Blocks_ScrollChanged));
    }

    public void ShowAnalysis(SentenceAnalysis analysis, bool preserveState = false)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        previewTimer.Stop();
        SpinePreviewPanel.DataContext = null;
        readingProjection = null;
        if (!preserveState || state?.Analysis.OriginalText != analysis.OriginalText)
        {
            readingRows.Clear();
            ViewerFor(ReadingList)?.ScrollToTop();
        }
        var previousSource = originalProjection;
        var previousSelection = state?.Selection;
        double? previousOffset = null;
        if (preserveState && state is { } previous &&
            string.Equals(previous.Analysis.OriginalText, analysis.OriginalText, StringComparison.Ordinal))
        {
            previousOffset = OriginalText.IsVisible ? OriginalText.VerticalOffset : originalOffset;
            state = previous.WithAnalysis(analysis);
        }
        else
        {
            state = new SentenceStudioState(analysis);
            mode = StudioMode.Blocks;
            originalOffset = 0;
            blockOffset = 0;
            beforeFocus = null;
            originalProjection = null;
            renderedNodes = [];
            graph?.ResetViewport();
        }
        FormatOriginal();
        var newDocument = previousSource != originalProjection || !preserveState;
        if (newDocument || previousSelection != state.Selection)
            HighlightOriginal(reveal: false);
        RefreshPanels();
        if (newDocument)
            RestoreReadingPosition(previousOffset);
    }

    public bool ClearFocusMode()
    {
        if (state?.ClearFocus() != true)
            return false;
        if (beforeFocus is { } previous)
        {
            originalOffset = previous.Original;
            blockOffset = previous.Blocks;
        }
        beforeFocus = null;
        FormatOriginal();
        HighlightOriginal(reveal: false);
        RefreshPanels();
        RestoreReadingPosition();
        Animate(OriginalPane);
        return true;
    }

    internal void ToggleStructureFullScreen() => SetStructureFullScreen(!structureFullScreen);

    internal bool ExitStructureFullScreen()
    {
        if (!structureFullScreen)
            return false;
        SetStructureFullScreen(false);
        return true;
    }

    private void SetStructureFullScreen(bool enabled)
    {
        if (enabled)
            selectionBeforeFullScreen = state?.Selection;
        structureFullScreen = enabled;
        UpdatePaneLayout(stacked == true);
        FullStructureButton.Tag = enabled ? "Selected" : null;
        EnterFullStructureIcon.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        ExitFullStructureIcon.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        SetActionLabel(FullStructureButton, enabled ? "Studio.ExitFullStructure" : "Studio.FullStructure",
            enabled ? "Studio.ExitFullStructureHint" : "Studio.FullStructureHint");
        RestoreReadingPosition();
        if (!enabled && state?.Selection != selectionBeforeFullScreen)
            HighlightOriginal(reveal: true);
        StructureFullScreenChanged?.Invoke(enabled);
    }

    private void SetLayout(double width)
    {
        if (width <= 0)
            return;
        var useRows = width < 610;
        if (stacked == useRows)
            return;

        if (stacked == false)
        {
            wideOriginal = OriginalColumn.Width;
            wideAnalysis = AnalysisColumn.Width;
        }
        stacked = useRows;
        OriginalColumn.MinWidth = useRows ? 0 : 185;
        AnalysisColumn.MinWidth = useRows ? 0 : 225;
        OriginalColumn.Width = useRows ? new GridLength(1, GridUnitType.Star) : wideOriginal;
        DividerColumn.Width = new GridLength(useRows ? 0 : 8);
        AnalysisColumn.Width = useRows ? new GridLength(0) : wideAnalysis;
        OriginalRow.Height = new GridLength(useRows ? 39 : 1, GridUnitType.Star);
        DividerRow.Height = new GridLength(useRows ? 8 : 0);
        AnalysisRow.Height = useRows ? new GridLength(61, GridUnitType.Star) : new GridLength(0);
        OriginalPane.Padding = AnalysisPane.Padding = new Thickness(useRows ? 8 : 12);
        Grid.SetColumn(Divider, useRows ? 0 : 1);
        Grid.SetRow(Divider, useRows ? 1 : 0);
        Divider.ResizeDirection = useRows ? GridResizeDirection.Rows : GridResizeDirection.Columns;
        Divider.Width = useRows ? double.NaN : 2;
        Divider.Height = useRows ? 2 : double.NaN;
        Divider.HorizontalAlignment = useRows ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        Divider.VerticalAlignment = useRows ? VerticalAlignment.Center : VerticalAlignment.Stretch;
        UpdatePaneLayout(useRows);
    }

    private void UpdatePaneLayout(bool useRows)
    {
        OriginalPane.Visibility = Divider.Visibility = structureFullScreen ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumn(AnalysisPane, useRows || structureFullScreen ? 0 : 2);
        Grid.SetRow(AnalysisPane, useRows && !structureFullScreen ? 2 : 0);
        Grid.SetColumnSpan(AnalysisPane, structureFullScreen ? 3 : 1);
        Grid.SetRowSpan(AnalysisPane, structureFullScreen ? 3 : 1);
    }

    private void LocaleChanged(object? sender, EventArgs e)
    {
        readingProjection = null;
        RefreshPanels();
    }

    private sealed record ReadingRow(ReadingLine Line)
    {
        public Thickness Indent => new(Line.Depth == 0 ? 0 : 8, Line.Depth == 0 ? 5 : 0, 0, 0);
    }
    private readonly System.Collections.ObjectModel.ObservableCollection<ReadingRow> readingRows = [];
    private SentenceAnalysis? readingProjection;

    internal void ShowSpinePreview(SentenceSpinePreview preview)
    {
        if (state is null || preview.Lines.Count == 0) return;
        var first = SpinePreviewPanel.DataContext is null;
        if (first && preview.IsBranched && state.Analysis.Nodes.Count == 0) mode = StudioMode.Quick;
        SpinePreviewPanel.DataContext = preview;
        if (state.IsPreview && mode != StudioMode.Quick)
        {
            // Coalesce all branches and detail lines into at most one visible layout per tick.
            // Do not restart this timer on each token: continuous output must still paint.
            if (!previewTimer.IsEnabled) previewTimer.Start();
            return;
        }
        UpdateReading(preview.Lines);
        if (first) RefreshPanels();
        else if (state.Selection is { } selection)
        {
            updatingView = true;
            try { ReadingList.SelectedItem = readingRows.FirstOrDefault(r => r.Line.Span == selection); }
            finally { updatingView = false; }
        }
    }

    internal void EndPreview(bool cancelled)
    {
        previewTimer.Stop();
        if (SpinePreviewPanel.DataContext is not SentenceSpinePreview latest) return;
        if (state is { IsPreview: true } partial)
        {
            state = new SentenceStudioState(new SentenceAnalysis(partial.Analysis.OriginalText));
            beforeFocus = null;
            graph?.ResetViewport();
            FormatOriginal();
            HighlightOriginal(reveal: false);
            if (!cancelled)
            {
                mode = StudioMode.Quick;
                UpdateReading(latest.Lines);
                RefreshPanels();
            }
        }
        if (!cancelled && state?.Analysis.Nodes.Count == 0) return;
        SpinePreviewPanel.DataContext = null;
        readingProjection = null;
        if (state?.Analysis.Nodes.Count == 0) readingRows.Clear();
        RefreshPanels();
    }

    private void UpdateReading(IReadOnlyList<ReadingLine> lines)
    {
        var wasUpdating = updatingView;
        updatingView = true;
        try
        {
            // Preserve containers and the scroll position while translations stream in.
            for (int i = 0; i < lines.Count; i++)
            {
                if (i == readingRows.Count) readingRows.Add(new(lines[i]));
                else if (readingRows[i].Line != lines[i]) readingRows[i] = new(lines[i]);
            }
            while (readingRows.Count > lines.Count) readingRows.RemoveAt(readingRows.Count - 1);
        }
        finally { updatingView = wasUpdating; }
    }

    private void Reading_Scroll(object sender, MouseWheelEventArgs e)
    {
        if (state?.Analysis.Nodes.Count == 0) mode = StudioMode.Quick;
    }

    private void Reading_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingView || state is null || ReadingList.SelectedItem is not ReadingRow row) return;
        mode = StudioMode.Quick;
        state.SelectOriginal(row.Line.Span);
        ApplySelection(revealBlock: false, revealOriginal: true);
    }

    private void Quick_Click(object sender, RoutedEventArgs e)
    {
        ClearFocusMode();
        SetMode(StudioMode.Quick);
    }

    private static void SetActionLabel(Button button, string label, string? hint = null)
    {
        button.SetResourceReference(AutomationProperties.NameProperty, label);
        button.SetResourceReference(ToolTipProperty, hint ?? label);
    }

    private void RefreshPanels()
    {
        if (state is not { } current)
            return;
        updatingView = true;
        try
        {
            var complete = current.HasFinalAnalysis;
            var quick = current.Analysis.Nodes.Count > 0 ? mode == StudioMode.Quick : SpinePreviewPanel.DataContext is not null;
            QuickTab.IsEnabled = complete || SpinePreviewPanel.DataContext is not null;
            QuickTab.Tag = quick ? "Selected" : null;
            BlocksTab.Tag = !quick && mode == StudioMode.Blocks ? "Selected" : null;
            TreeTab.Tag = !quick && mode == StudioMode.Tree ? "Selected" : null;
            var retrying = complete && SpinePreviewPanel.DataContext is not null;
            Grid.SetRow(SpinePreviewPanel, retrying && !quick ? 0 : 1);
            SpinePreviewPanel.MaxHeight = retrying && !quick ? 125 : double.PositiveInfinity;
            SpinePreviewPanel.Visibility = quick || retrying ? Visibility.Visible : Visibility.Collapsed;
            if (quick && complete && !retrying && !ReferenceEquals(readingProjection, current.Analysis))
            {
                UpdateReading(ReadingLine.From(current.Analysis, Localizer.Culture.Name));
                readingProjection = current.Analysis;
            }
            if (quick)
                ReadingList.SelectedItem = readingRows.FirstOrDefault(r => r.Line.Span == current.Selection);
            RefreshLevelActions(current);
            FocusButton.IsEnabled = !quick;
            if (quick) PreviousLevelButton.IsEnabled = NextLevelButton.IsEnabled = ToggleAllButton.IsEnabled = false;
            FocusButton.Tag = current.Focus is null ? null : "Selected";
            SetActionLabel(FocusButton, current.Focus is null ? "Studio.Focus" : "Studio.ExitFocus",
                current.Focus is null ? "Studio.FocusHint" : null);
            FocusCaption.Visibility = current.Focus is null ? Visibility.Collapsed : Visibility.Visible;
            if (current.Focus is { } focus)
            {
                FocusCaption.Text = Localizer.Text("Studio.FocusCaption", Preview(Slice(focus), 86).ReplaceLineEndings(" "));
                FocusCaption.ToolTip = Preview(Slice(focus), 220).ReplaceLineEndings(" ");
            }
            var nodes = current.VisibleNodes();
            ExportImageButton.IsEnabled = complete && !quick && !exportingImage && nodes.Count > 0;
            var showGraph = mode == StudioMode.Tree && nodes.Count > 0;
            GraphHost.Visibility = showGraph ? Visibility.Visible : Visibility.Collapsed;
            var showBlocks = mode == StudioMode.Blocks && nodes.Count > 0;
            BlocksList.Visibility = showBlocks ? Visibility.Visible : Visibility.Collapsed;
            EmptyAnalysis.Visibility = nodes.Count == 0 && SpinePreviewPanel.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;

            if (!SameVisibleShape(renderedNodes, nodes))
                renderedNodes = nodes;
            if (showGraph)
                RenderTree(current, renderedNodes);
            else if (showBlocks)
                RenderBlocks(current, renderedNodes);
        }
        finally { updatingView = false; }
    }

    private void RefreshLevelActions(SentenceStudioState current)
    {
        var levels = current.AdjacentLevels();
        PreviousLevelButton.IsEnabled = levels.Previous.HasValue;
        NextLevelButton.IsEnabled = levels.Next.HasValue;
        var allExpanded = current.AreAllExpanded;
        ExpandAllIcon.Visibility = allExpanded ? Visibility.Collapsed : Visibility.Visible;
        CollapseAllIcon.Visibility = allExpanded ? Visibility.Visible : Visibility.Collapsed;
        SetActionLabel(ToggleAllButton, allExpanded ? "Studio.CollapseAll" : "Studio.ExpandAll");
        ToggleAllButton.IsEnabled = current.HasBranches;
    }

    private static bool SameVisibleShape(IReadOnlyList<SyntaxNode> previous, IReadOnlyList<SyntaxNode> current)
    {
        if (ReferenceEquals(previous, current))
            return true;
        if (previous.Count != current.Count)
            return false;

        // A descendant behind a collapsed branch need not trigger new controls or text layout.
        for (var i = 0; i < current.Count; i++)
        {
            var oldNode = previous[i];
            var node = current[i];
            if (oldNode.Id != node.Id || oldNode.ParentId != node.ParentId || oldNode.NodeType != node.NodeType ||
                oldNode.Span != node.Span || oldNode.Depth != node.Depth || oldNode.Label != node.Label || oldNode.Head != node.Head ||
                oldNode.Summary != node.Summary || oldNode.Translation != node.Translation ||
                oldNode.IsJunction != node.IsJunction || oldNode.IsModifierGroup != node.IsModifierGroup ||
                (oldNode.ChildIds.Count > 0) != (node.ChildIds.Count > 0))
                return false;
        }
        return true;
    }

    private void RenderTree(SentenceStudioState current, IReadOnlyList<SyntaxNode> nodes)
    {
        if (graph is null)
        {
            graph = new SentenceGraphView();
            graph.ItemSelected += SelectGraphItem;
            graph.ItemDoubleClicked += ToggleGraphBranch;
            graph.ExpansionRequested += ToggleGraphBranch;
            GraphHost.Content = graph;
        }
        graph.Update(nodes, current.NodeId, compact: false, current.Analysis.OriginalText, ReadingScale);
    }

    private void ApplyReadingSize()
    {
        var scale = ReadingScale;
        Resources["StudioCaptionSize"] = 12 * scale;
        Resources["StudioBodySize"] = 15 * scale;
        if (OriginalText?.Document is { } document)
        {
            document.FontSize = 18 * scale;
            document.LineHeight = document.FontSize * 1.54;
        }
        if (state is { } current && GraphHost.Visibility == Visibility.Visible)
            RenderTree(current, renderedNodes);
    }

    private async void ExportImage_Click(object sender, RoutedEventArgs args)
    {
        if (exportingImage || state is not { HasFinalAnalysis: true } current || Window.GetWindow(this) is not { IsVisible: true } owner)
            return;

        var dialog = ExportDefaults.CreateDialog(current.Analysis, mode == StudioMode.Tree,
            SentenceStudioPdf.IsAvailable(), L("Studio.ExportImage"));
        if (dialog.ShowDialog(owner) != true)
            return;

        exportingImage = true;
        ExportImageButton.IsEnabled = false;
        SetActionLabel(ExportImageButton, "Studio.ExportingImage");
        try
        {
            await ExportImageAsync(dialog.FileName);
            ExportDefaults.Remember(Path.GetExtension(dialog.FileName).ToLowerInvariant());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or NotSupportedException or ExternalException or TimeoutException)
        {
            LocalizedDialog.Show(owner, "Studio.ExportImage", "Studio.ExportImageFailed");
        }
        finally
        {
            exportingImage = false;
            ExportImageButton.IsEnabled = mode != StudioMode.Quick && state is { HasFinalAnalysis: true } ready && ready.VisibleNodes().Count > 0;
            SetActionLabel(ExportImageButton, "Studio.ExportImage", "Studio.ExportVisibleStructure");
        }
    }

    private async Task ExportImageAsync(string destination)
    {
        var exportTree = mode == StudioMode.Tree;
        if (state is not { } current || current.VisibleNodes() is not { Count: > 0 } visible)
            throw new InvalidOperationException("There is no visible sentence structure to export.");

        var extension = Path.GetExtension(destination).ToLowerInvariant();
        if (extension == ".html")
        {
            await SentenceStudioHtml.SaveAsync(destination, current, exportTree);
            return;
        }
        if (!exportTree && extension == ".png")
        {
            var bitmap = CaptureBlocksImage() ?? throw new InvalidOperationException("There are no semantic blocks to export.");
            await Task.Run(() => SentenceStudioPng.Save(bitmap, destination));
            return;
        }

        var source = current.Analysis.OriginalText;
        var svg = exportTree
            ? SentenceGraphSvg.RenderTree(source, SentenceGraphView.NodesForCanvas(visible))
            : SentenceGraphSvg.RenderBlocks(source, visible);

        switch (extension)
        {
            case ".svg":
                await Task.Run(() => SentenceStudioImageFile.Save(destination, stream => stream.Write(svg)));
                break;
            case ".emf":
                await Task.Run(() =>
                {
                    var metafile = SentenceStudioEmf.Create(svg);
                    SentenceStudioImageFile.Save(destination, stream => stream.Write(metafile));
                });
                break;
            case ".pdf":
                var pdf = await SentenceStudioPdf.CreateAsync(svg);
                await Task.Run(() => SentenceStudioImageFile.Save(destination, stream => stream.Write(pdf)));
                break;
            default:
                throw new NotSupportedException("The selected image format is not supported.");
        }
    }

    private BitmapSource? CaptureBlocksImage()
    {
        if (BlocksList.Items.Count == 0)
            return null;

        // An offscreen ItemsControl realizes all expanded rows without changing the live virtualized list.
        var rows = new ItemsControl
        {
            ItemsSource = BlocksList.ItemsSource,
            ItemTemplate = BlocksList.ItemTemplate,
            FontFamily = FontFamily,
            Foreground = Foreground
        };
        var image = new Border
        {
            Width = Math.Clamp(BlocksList.ActualWidth, 560, 960),
            Padding = new Thickness(14),
            Background = TryFindResource("Page") as Brush ?? SystemColors.WindowBrush,
            Child = rows
        };
        image.Measure(new Size(image.Width, double.PositiveInfinity));
        var size = image.DesiredSize;
        image.Arrange(new Rect(size));
        return SentenceStudioPng.Render(image, size);
    }

    private void RenderBlocks(SentenceStudioState current, IReadOnlyList<SyntaxNode> nodes)
    {
        var projection = (nodes, current.Analysis.OriginalText, Localizer.Language);
        if (blockProjection != projection)
        {
            blockProjection = projection;
            var offset = blockOffset;
            var rows = BuildBlockRows(current, nodes);
            blocksById = rows.ToDictionary(row => row.Id, StringComparer.Ordinal);
            BlocksList.ItemsSource = rows;
            if (BlocksList.IsVisible)
                RestoreBlockOffset(offset);
        }

        var selected = current.NodeId is { } id ? blocksById.GetValueOrDefault(id) : null;
        if (!ReferenceEquals(selected, BlocksList.SelectedItem))
            BlocksList.SelectedItem = selected;
    }

    private IReadOnlyList<BlockRow> BuildBlockRows(SentenceStudioState current, IReadOnlyList<SyntaxNode> nodes)
    {
        var visibleParents = nodes.Select(node => node.ParentId).OfType<string>().ToHashSet();
        var source = current.Analysis.OriginalText;
        var excerpts = SentenceStructureExcerpts.CreateVisible(source, nodes);
        var marks = SentenceCardNumbers.Locate(source, nodes, excerpts);
        var numbers = SentenceCardNumbers.ChildNumbers(nodes);
        var rows = new List<BlockRow>(nodes.Count);
        var padding = new Thickness(8);
        foreach (var node in nodes)
        {
            var expanded = visibleParents.Contains(node.Id);
            var nodeLabel = Describe(node);
            var parent = node.Depth > 8 ? current.NodeById(node.ParentId) : null;
            if (parent is not null)
                nodeLabel = $"{Describe(parent)} › {nodeLabel}";
            var indent = Math.Min(current.Level(node), 8) * 9;
            var excerpt = node.IsJunction ? "" : excerpts[node.Id];
            var hover = node.Translation;
            if (!node.IsJunction && string.IsNullOrWhiteSpace(hover))
                hover = source.AsSpan(node.StartOffset, node.Length).SequenceEqual(excerpt)
                    ? null : Preview(SentenceStructureExcerpts.FullText(source, node), 840);
            rows.Add(new BlockRow(node.Id, nodeLabel, new(excerpt, marks.GetValueOrDefault(node.Id) ?? []),
                SentenceCardNumbers.Prefix(numbers.GetValueOrDefault(node.Id)), node.IsJunction, node.Summary, hover, Rail(node.NodeType),
                new Thickness(indent, 0, 5, 4), padding,
                expanded ? "−" : "+", L(expanded ? "Studio.CollapseBranch" : "Studio.ExpandBranch"),
                current.HasChildren(node.Id) ? Visibility.Visible : Visibility.Collapsed));
        }

        return rows;
    }

    private static string Preview(string text, int limit)
    {
        if (text.Length <= limit)
            return text;
        var elements = StringInfo.GetTextElementEnumerator(text);
        var end = 0;
        while (elements.MoveNext() && elements.ElementIndex <= limit)
            end = elements.ElementIndex;
        return text[..end].TrimEnd() + "…";
    }

    private void FormatOriginal()
    {
        if (state is not { } current)
            return;
        var projection = (current.Analysis.OriginalText, current.Analysis.Language, current.Focus);
        if (originalProjection == projection)
            return;
        originalProjection = projection;
        var offset = originalOffset;
        var fontSize = 18 * ReadingScale;
        var document = new FlowDocument { PagePadding = new Thickness(0), FontSize = fontSize,
            FontFamily = ReadingFont, LineHeight = fontSize * 1.54, IsHyphenationEnabled = false };
        if (current.Analysis.Language is { Length: > 0 } language)
        {
            try { document.Language = XmlLanguage.GetLanguage(language); }
            catch (ArgumentException) { }
        }
        document.SetResourceReference(FlowDocument.ForegroundProperty, "Ink");
        var paragraph = new Paragraph { Margin = new Thickness(0) };
        RenderSourceRuns(paragraph, current);
        document.Blocks.Add(paragraph);
        OriginalText.Document = document;
        OriginalText.ScrollToVerticalOffset(offset);
    }

    private void RenderSourceRuns(Paragraph paragraph, SentenceStudioState current)
    {
        var source = current.Analysis.OriginalText;
        var selection = current.Selection;
        var focus = current.Focus;
        originalHighlight = selection;
        sourceRuns.Clear();
        paragraph.Inlines.Clear();

        Span<int> boundaries = stackalloc int[5];
        var count = 0;
        if (focus is { } scope)
        {
            boundaries[count++] = scope.StartOffset;
            boundaries[count++] = scope.EndOffset;
        }
        if (selection is { } highlight)
        {
            boundaries[count++] = highlight.StartOffset;
            boundaries[count++] = highlight.EndOffset;
        }
        boundaries[count++] = source.Length;
        boundaries[..count].Sort();

        var start = 0;
        foreach (var end in boundaries[..count])
        {
            if (end <= start)
                continue;
            var part = new TextSpan(start, end - start);
            var item = new SourceRun(new Run(source[start..end]), part);
            StyleSourceRun(item, !selectingOriginal && selection is { } selected && selected.Contains(part), focus);
            paragraph.Inlines.Add(item.Run);
            sourceRuns.Add(item);
            start = end;
        }
    }

    private static void StyleSourceRun(SourceRun item, bool highlighted, TextSpan? focus)
    {
        if (highlighted)
        {
            item.Run.SetResourceReference(TextElement.BackgroundProperty, "StudioSourceHighlight");
            item.Run.SetResourceReference(TextElement.ForegroundProperty, "StudioSourceHighlightInk");
            return;
        }

        item.Run.ClearValue(TextElement.BackgroundProperty);
        if (focus is { } range && !range.Contains(item.Span))
            item.Run.SetResourceReference(TextElement.ForegroundProperty, "Muted");
        else
            item.Run.ClearValue(TextElement.ForegroundProperty);
    }

    private void SetSelectingOriginal(bool selecting)
    {
        if (selectingOriginal == selecting)
            return;

        selectingOriginal = selecting;
        // Use the native selection while dragging. Once committed, the source runs alone paint the highlight.
        OriginalText.SelectionOpacity = selecting ? .48 : 0;
        if (originalHighlight is not { } range)
            return;
        foreach (var item in sourceRuns)
            if (range.Contains(item.Span))
                StyleSourceRun(item, !selecting, state?.Focus);
    }

    private void HighlightOriginal(bool reveal)
    {
        if (state is not { } current)
            return;

        if (originalHighlight != current.Selection && OriginalText.Document.Blocks.FirstBlock is Paragraph paragraph)
        {
            var offset = originalOffset;
            var caret = OffsetAt(OriginalText.CaretPosition);
            OriginalText.BeginChange();
            try
            {
                RenderSourceRuns(paragraph, current);
                SelectOriginalRange(current.Selection ?? new TextSpan(caret, 0));
            }
            finally { OriginalText.EndChange(); }
            OriginalText.ScrollToVerticalOffset(offset);
        }
        else if (current.Selection is { } range)
            SelectOriginalRange(range);

        if (!reveal || current.Selection is not { } selected)
            return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (selectingOriginal || state?.Selection != selected || !OriginalText.IsVisible)
                return;
            var position = PointerAt(selected.StartOffset);
            if (position is null)
                return;
            var rect = position.GetCharacterRect(LogicalDirection.Forward);
            if (!rect.IsEmpty && ViewerFor(OriginalText)?.Content is FrameworkElement content)
                content.BringIntoView(rect);
        }));
    }

    private void SelectOriginalRange(TextSpan range)
    {
        if (PointerAt(range.StartOffset) is { } start && PointerAt(range.EndOffset) is { } end &&
            (OriginalText.Selection.Start.CompareTo(start) != 0 || OriginalText.Selection.End.CompareTo(end) != 0))
            OriginalText.Selection.Select(start, end);
    }

    private TextPointer? PointerAt(int offset)
    {
        foreach (var item in sourceRuns)
            if (offset >= item.Span.StartOffset && offset <= item.Span.EndOffset)
                return item.Run.ContentStart.GetPositionAtOffset(offset - item.Span.StartOffset, LogicalDirection.Forward);
        return null;
    }

    private int OffsetAt(TextPointer pointer)
    {
        foreach (var item in sourceRuns)
        {
            if (pointer.CompareTo(item.Run.ContentStart) < 0)
                return item.Span.StartOffset;
            if (pointer.CompareTo(item.Run.ContentEnd) <= 0)
                return item.Span.StartOffset + item.Run.ContentStart.GetOffsetToPosition(pointer);
        }
        return state?.Analysis.OriginalText.Length ?? 0;
    }

    private void SelectOriginalAt(TextPointer? caret)
    {
        SetSelectingOriginal(false);
        if (state is not { } current)
            return;
        var selection = OriginalText.Selection;
        if (selection.IsEmpty && caret is null)
        {
            HighlightOriginal(reveal: false);
            return;
        }
        var start = OffsetAt(selection.IsEmpty ? caret! : selection.Start);
        var end = selection.IsEmpty ? start : OffsetAt(selection.End);
        current.SelectOriginal(new TextSpan(start, end - start));
        ApplySelection(revealBlock: true, revealOriginal: false);
    }

    private void Original_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsOriginalScrollbar(e.OriginalSource as DependencyObject) &&
            OriginalText.GetPositionFromPoint(e.GetPosition(OriginalText), snapToText: false) is { } position)
            BeginOriginalMouseSelection(position, (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
    }

    private void BeginOriginalMouseSelection(TextPointer position, bool extend)
    {
        SetSelectingOriginal(true);
        // WPF treats dragging from within an existing native selection as a text drag.
        if (!extend && !OriginalText.Selection.IsEmpty)
            OriginalText.Selection.Select(position, position);
    }

    private void Original_MouseUp(object sender, MouseButtonEventArgs e)
    {
        var point = e.GetPosition(OriginalText);
        if (selectingOriginal || (!IsOriginalScrollbar(e.OriginalSource as DependencyObject) &&
            OriginalText.GetPositionFromPoint(point, snapToText: false) is not null))
            SelectOriginalAt(OriginalText.GetPositionFromPoint(point, snapToText: true));
    }

    private bool IsOriginalScrollbar(DependencyObject? origin)
    {
        for (var item = origin; item is not null && item != OriginalText; item = LogicalOrVisualParent(item))
            if (item is ScrollBar)
                return true;
        return false;
    }

    private void Original_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (selectingOriginal)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                // Normal mouse-up commits the new range before this continuation.
                if (!OriginalText.IsMouseCaptureWithin)
                    CancelOriginalSelection();
            }));
    }

    private void Original_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        CancelOriginalSelection();

    private void CancelOriginalSelection()
    {
        if (!selectingOriginal)
            return;
        SetSelectingOriginal(false);
        HighlightOriginal(reveal: false);
    }

    private static bool IsSourceNavigationKey(Key key) =>
        key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End;

    private void Original_KeyDown(object sender, KeyEventArgs e)
    {
        if (IsSourceNavigationKey(e.Key) && (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            SetSelectingOriginal(true);
    }

    private void Original_KeyUp(object sender, KeyEventArgs e)
    {
        if (IsSourceNavigationKey(e.Key))
            SelectOriginalAt(OriginalText.CaretPosition);
    }

    private void Original_MouseMove(object sender, MouseEventArgs e)
    {
        if (state is not { } current || e.LeftButton == MouseButtonState.Pressed)
            return;
        var position = OriginalText.GetPositionFromPoint(e.GetPosition(OriginalText), snapToText: false);
        if (position is null)
        {
            OriginalText.ToolTip = null;
            return;
        }
        var offset = OffsetAt(position);
        var hint = current.NodeAt(offset) is { } node ? Describe(node) : null;
        if (!Equals(OriginalText.ToolTip, hint))
            OriginalText.ToolTip = hint;
    }

    private void SelectGraphItem(string id)
    {
        if (state?.Select(id) == true)
            ApplySelection(revealBlock: false, revealOriginal: true);
    }

    private void ToggleGraphBranch(string id)
    {
        ToggleBranch(id);
    }

    private bool ToggleBranch(string id)
    {
        if (state?.ToggleBranch(id) != true)
            return false;
        RefreshPanels();
        return true;
    }

    private void Block_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingView && BlocksList.SelectedItem is BlockRow row && state?.Select(row.Id) == true)
            ApplySelection(revealBlock: false, revealOriginal: true);
    }

    private void Block_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject origin ||
            ItemsControl.ContainerFromElement(BlocksList, origin) is not ListBoxItem { DataContext: BlockRow row } container)
            return;

        for (var item = origin; item is not null && item != container; item = LogicalOrVisualParent(item))
            if (item is Button)
                return;
        e.Handled = ToggleBranch(row.Id);
    }

    private static DependencyObject? LogicalOrVisualParent(DependencyObject element) =>
        element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);

    private void ToggleBranch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: BlockRow row } && ToggleBranch(row.Id))
        {
            Animate(BlocksList);
            e.Handled = true;
        }
    }

    private void ApplySelection(bool revealBlock, bool revealOriginal)
    {
        FormatOriginal();
        RefreshPanels();
        if (revealBlock && BlocksList.IsVisible && BlocksList.SelectedItem is { } row)
        {
            var revision = ++blockScrollRevision;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (revision == blockScrollRevision && BlocksList.IsVisible && Equals(BlocksList.SelectedItem, row))
                    BlocksList.ScrollIntoView(row);
            }));
        }
        HighlightOriginal(revealOriginal);
    }

    private void FocusCurrent()
    {
        if (state is not { } current)
            return;
        if (current.Focus is null)
            beforeFocus = new ReadingPosition(originalOffset, blockOffset);
        var offset = OffsetAt(OriginalText.CaretPosition);
        if (current.FocusCurrent(Math.Min(offset, Math.Max(0, current.Analysis.OriginalText.Length - 1))))
        {
            ApplySelection(revealBlock: true, revealOriginal: true);
            Animate(OriginalPane);
        }
    }

    private void SetMode(StudioMode next)
    {
        if (state is { HasFinalAnalysis: false } current && SpinePreviewPanel.DataContext is SentenceSpinePreview latest)
        {
            previewTimer.Stop();
            if (next == StudioMode.Quick) UpdateReading(latest.Lines);
            else state = current.WithPreview(latest.Lines);
        }
        else if (mode == next)
            return;
        if (BlocksList.IsVisible && ViewerFor(BlocksList) is { } view)
            blockOffset = view.VerticalOffset;
        mode = next;
        RefreshPanels();
        Animate(AnalysisPane);
        if (BlocksList.IsVisible)
            RestoreBlockOffset(blockOffset);
    }

    private void RestoreBlockOffset(double offset)
    {
        var revision = ++blockScrollRevision;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (revision == blockScrollRevision && BlocksList.IsVisible)
                ViewerFor(BlocksList)?.ScrollToVerticalOffset(offset);
        }));
    }

    private void RestoreReadingPosition(double? previousOffset = null)
    {
        var revision = ++readingScrollRevision;
        var offset = previousOffset ?? originalOffset;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (revision == readingScrollRevision && OriginalText.IsVisible)
                OriginalText.ScrollToVerticalOffset(offset);
        }));
        if (BlocksList.IsVisible)
            RestoreBlockOffset(blockOffset);
    }

    private void Animate(UIElement element)
    {
        if (SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast)
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(0.94, 1, TimeSpan.FromMilliseconds(105))
            {
                FillBehavior = FillBehavior.Stop,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            }, HandoffBehavior.SnapshotAndReplace);
    }

    private void Blocks_Click(object sender, RoutedEventArgs e) => SetMode(StudioMode.Blocks);
    private void Tree_Click(object sender, RoutedEventArgs e) => SetMode(StudioMode.Tree);

    private void PreviousLevel_Click(object sender, RoutedEventArgs e) => MoveLevel(forward: false);

    private void NextLevel_Click(object sender, RoutedEventArgs e) => MoveLevel(forward: true);

    internal bool TryMoveLevelShortcut(Key key, ModifierKeys modifiers)
    {
        if (mode == StudioMode.Quick || modifiers != ModifierKeys.Control || key is not (Key.Left or Key.Right))
            return false;

        MoveLevel(forward: key == Key.Right);
        return true;
    }

    private void MoveLevel(bool forward)
    {
        if (state?.MoveLevel(forward) == true)
            RefreshPanels();
    }

    private void ToggleAll_Click(object sender, RoutedEventArgs e)
    {
        if (state is not { HasBranches: true } current)
            return;
        current.SetAll(expanded: !current.AreAllExpanded);
        RefreshPanels();
    }

    private void Focus_Click(object sender, RoutedEventArgs e)
    {
        if (!ClearFocusMode())
            FocusCurrent();
    }

    private void FullStructure_Click(object sender, RoutedEventArgs e) => ToggleStructureFullScreen();

    private void Original_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (OriginalText.IsVisible && ReferenceEquals(ViewerFor(OriginalText), e.OriginalSource))
            originalOffset = e.VerticalOffset;
    }

    private void Blocks_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (BlocksList.IsVisible && ReferenceEquals(ViewerFor(BlocksList), e.OriginalSource))
            blockOffset = e.VerticalOffset;
    }

    private ScrollViewer? ViewerFor(Control owner)
    {
        if (viewers.TryGetValue(owner, out var attached))
            return attached;
        owner.ApplyTemplate();
        var found = DescendantViewer(owner);
        if (found is not null)
            viewers[owner] = found;
        return found;

        static ScrollViewer? DescendantViewer(DependencyObject current)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(current); i++)
            {
                var child = VisualTreeHelper.GetChild(current, i);
                if (child is ScrollViewer viewer)
                    return viewer;
                if (DescendantViewer(child) is { } next)
                    return next;
            }
            return null;
        }
    }

    private void CopyOriginal_Click(object sender, RoutedEventArgs e) => Copy(state?.Analysis.OriginalText);
    private void CopySelection_Click(object sender, RoutedEventArgs e) => Copy(state?.Selection is { } span ? Slice(span) : null);
    private void CopyExplanation_Click(object sender, RoutedEventArgs e) => Copy(state?.SelectedNode?.Explanation);

    private void CopyStructure_Click(object sender, RoutedEventArgs e)
    {
        if (state is not { } current)
            return;
        var text = new StringBuilder();
        foreach (var node in current.Analysis.Nodes.Where(node => !node.IsJunction))
            text.Append(' ', Math.Min(current.Level(node), 12) * 2).Append("- ").Append(Describe(node)).Append(' ').AppendLine(Slice(node.Span));
        Copy(text.ToString());
    }

    private static void Copy(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        try { Clipboard.SetText(text); }
        catch (ExternalException) { System.Media.SystemSounds.Beep.Play(); }
    }

    private static string Rail(SyntaxNodeType type) => type switch
    {
        SyntaxNodeType.Sentence or SyntaxNodeType.MainClause => "RailMain",
        SyntaxNodeType.SubordinateClause => "RailSubordinate",
        SyntaxNodeType.CoordinateClause => "RailCoordinate",
        _ => "RailOther"
    };

    private string Slice(TextSpan span) => state?.Analysis.OriginalText.Substring(span.StartOffset, span.Length) ?? "";
    private static string Describe(SyntaxNode node) => string.IsNullOrWhiteSpace(node.Label)
        ? L($"Studio.Node.{node.NodeType}") : node.Label;
    private static string L(string key) => Localizer.Text(key);
}
