using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lector.App.SentenceStudio;
using Lector.Core.SentenceStudio;
using static Lector.App.DesktopUi;
using static Lector.App.Localizer;

namespace Lector.App;

internal sealed class StudioWorkspace : UserControl
{
    private readonly Workspace workspace;
    private readonly TextBox editor;
    private readonly TextBox original;
    private readonly Border editorPanel;
    private readonly TextBlock status = DesktopUi.Text(null, 12);
    private readonly TextBlock focusCaption = DesktopUi.Text(null, 12);
    private readonly TextBlock zoomLabel = DesktopUi.Text("100%", 11);
    private readonly ContentControl presentation = new();
    private readonly ContentControl archiveHost = new();
    private readonly Border originalPane;
    private readonly Border analysisPane;
    private readonly ScrollViewer blocksScroll;
    private readonly ScrollViewer graphScroll;
    private readonly Border graphSurface = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly Grid graphLayout = new() { RowDefinitions = new RowDefinitions("Auto,*") };
    private readonly Border previewPanel;
    private readonly ContentControl previewContent = new();
    private readonly Grid panes = new()
    {
        ColumnDefinitions = new ColumnDefinitions("42*,8,58*"),
        RowDefinitions = new RowDefinitions("*,0,0"),
        Margin = new Thickness(12, 0, 12, 12)
    };
    private readonly GridSplitter divider;
    private readonly Grid analysisView;
    private readonly Button analyze;
    private readonly Button stop;
    private readonly Button sourceButton;
    private readonly Button historyButton;
    private readonly Button archiveButton;
    private readonly Button blocksButton;
    private readonly Button treeButton;
    private readonly Button previous;
    private readonly Button next;
    private readonly Button toggleAll;
    private readonly Button focusButton;
    private readonly Button fullButton;
    private readonly Button exportButton;
    private readonly Popup historyPopup;
    private readonly StackPanel historyEntries = new() { Spacing = 5 };
    private readonly Dictionary<string, Control> nodeControls = new(StringComparer.Ordinal);
    private SentenceStudioState? state;
    private CancellationTokenSource? pending;
    private ArchiveView? archive;
    private bool adjustingSelection;
    private bool full;
    private bool tree;
    private bool closed;
    private bool sourceBeforeArchive;
    private bool stacked;
    private double zoom = 1;
    private double readingScale;
    private string? analysisSource;
    private TextSpan? originalProjection;
    private Vector? beforeFocusOriginal;
    private Vector? beforeFocusBlocks;
    private Size treeSize;
    private Canvas? treeCanvas;
    private Point? panStart;
    private Vector panOffset;
    private string exportFormat = ".pdf";
    private bool awaitingFirstFit;
    private bool firstLayout = true;

    internal event Action? CloseRequested;
    internal event Action<bool>? StructureFullScreenChanged;
    internal bool IsBusy => pending is not null;

    internal StudioWorkspace(Workspace workspace, string? input)
    {
        this.workspace = workspace;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        this.StudioResource(BackgroundProperty, "Page");
        this.StudioResource(ForegroundProperty, "Ink");
        readingScale = workspace.Settings.ChatFontSize / 14d;
        editor = Input(input, TextKey("Studio.SourceHint"), multi: true);
        editor.MinHeight = 45;
        editor.MaxHeight = 112;
        editor.FontSize = workspace.Settings.ChatFontSize;
        editor.TextChanged += (_, _) => UpdateActions();
        AutomationProperties.SetName(editor, TextKey("Studio.Source"));
        editorPanel = new Border { Child = editor, Margin = new Thickness(0, 9, 0, 0), IsVisible = true };
        original = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Georgia, Cambria, Songti SC, Hiragino Mincho ProN, serif"),
            FontSize = 18 * readingScale, LineHeight = 18 * readingScale * 1.54,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0),
            IsInactiveSelectionHighlightEnabled = true
        };
        original.Classes.Add("studio-original");
        original.StudioResource(TextBox.SelectionBrushProperty, "StudioSourceHighlight");
        original.StudioResource(TextBox.SelectionForegroundBrushProperty, "StudioSourceHighlightInk");
        ScrollViewer.SetHorizontalScrollBarVisibility(original, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(original, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(original, TextKey("Studio.Original"));
        original.PropertyChanged += OriginalSelectionChanged;
        original.ContextMenu = Menu(("Studio.CopyOriginal", () => Copy(state?.Analysis.OriginalText)),
            ("Studio.CopySelection", () => Copy(original.SelectedText)));
        var originalContent = new DockPanel();
        var originalLabel = DesktopUi.Text(TextKey("Studio.Original"), 12, true);
        originalLabel.Margin = new Thickness(0, 0, 0, 8);
        originalLabel.StudioResource(TextBlock.ForegroundProperty, "Muted");
        DockPanel.SetDock(originalLabel, Dock.Top);
        originalContent.Children.Add(originalLabel);
        originalContent.Children.Add(original);
        originalPane = Pane(originalContent);
        divider = new GridSplitter
        {
            Width = 2, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Stretch,
            ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.PreviousAndNext
        };
        divider.StudioResource(BackgroundProperty, "Line");
        AutomationProperties.SetName(divider, TextKey("Studio.Resize"));
        Grid.SetColumn(divider, 1);
        blocksScroll = Scroll(presentation);
        blocksScroll.ContextMenu = StructureMenu();
        graphScroll = Scroll(graphSurface, horizontal: true);
        graphScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        graphScroll.StudioResource(BackgroundProperty, "Page");
        graphScroll.ContextMenu = StructureMenu();
        graphScroll.PointerWheelChanged += GraphWheel;
        graphScroll.PointerPressed += BeginPan;
        graphScroll.PointerMoved += MovePan;
        graphScroll.PointerReleased += EndPan;
        graphScroll.SizeChanged += (_, _) =>
        {
            if (awaitingFirstFit && tree && graphScroll.Viewport.Width > 0) FitTreeCore(automatic: true);
        };
        var graphTools = Tools(
            SmallButton("−", "Studio.Html.ZoomOut", () => ZoomBy(-0.15)),
            SmallButton("+", "Studio.Html.ZoomIn", () => ZoomBy(0.15)), zoomLabel,
            SmallButton(TextKey("Studio.Html.Fit"), "Studio.Html.Fit", FitTree));
        graphTools.Margin = new Thickness(0, 0, 0, 4);
        zoomLabel.VerticalAlignment = VerticalAlignment.Center;
        zoomLabel.Margin = new Thickness(2, 0, 7, 5);
        Row(graphLayout, 0, graphTools);
        Row(graphLayout, 1, graphScroll);
        graphLayout.IsVisible = false;
        previewPanel = new Border
        {
            Child = previewContent, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(10, 7), Margin = new Thickness(0, 0, 0, 6), IsVisible = false
        };
        previewPanel.StudioResource(Border.BackgroundProperty, "ControlSurface");
        previewPanel.StudioResource(Border.BorderBrushProperty, "Accent");
        var analysisContent = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Row(analysisContent, 0, previewPanel);
        Row(analysisContent, 1, blocksScroll);
        Row(analysisContent, 1, graphLayout);
        analysisPane = Pane(analysisContent);
        Grid.SetColumn(analysisPane, 2);
        panes.Children.Add(originalPane);
        panes.Children.Add(divider);
        panes.Children.Add(analysisPane);

        analyze = Button(TextKey("Studio.Analyze"), () => Safe(Analyze), true);
        stop = Button(TextKey("Studio.Stop"), () => pending?.Cancel());
        stop.IsVisible = false;
        sourceButton = Button(TextKey("Studio.Source"), ToggleSource);
        historyButton = Button(TextKey("Studio.History"), () => Safe(ToggleHistory));
        archiveButton = Button(TextKey("Studio.Archive"), () => Safe(ToggleArchive));
        archiveButton.Content = IconLabel("archive", TextKey("Studio.Archive"));
        var heading = IconLabel("syntax", TextKey("Studio.Open"));
        heading.Margin = new Thickness(0, 0, 12, 3);
        if (heading.Children.OfType<TextBlock>().FirstOrDefault() is { } headingText)
        {
            headingText.FontSize = 19;
            headingText.FontWeight = FontWeight.SemiBold;
        }
        var back = StudioTool("back", "Studio.Close", Back);
        back.Width = 34;
        back.Height = 34;
        back.Margin = new Thickness(0, 0, 9, 0);
        var headerRow = new DockPanel();
        DockPanel.SetDock(back, Dock.Left);
        headerRow.Children.Add(back);
        headerRow.Children.Add(Tools(heading, analyze, stop, sourceButton, historyButton, archiveButton));
        var headerContent = new StackPanel { Children = { headerRow, editorPanel, status } };
        status.Margin = new Thickness(0, 5, 0, 0);
        status.StudioResource(TextBlock.ForegroundProperty, "Muted");
        status.IsVisible = false;
        var header = new Border
        {
            Child = headerContent, Padding = new Thickness(15, 10), BorderThickness = new Thickness(0, 0, 0, 1)
        };
        header.StudioResource(Border.BackgroundProperty, "CardSurface");
        header.StudioResource(Border.BorderBrushProperty, "Line");

        blocksButton = StudioTool("blocks", "Studio.Blocks", () => SetMode(false));
        treeButton = StudioTool("tree", "Studio.Tree", () => SetMode(true));
        previous = StudioTool("chevron-left", "Studio.PreviousLevel", () => Change(value => value.MoveLevel(false)));
        next = StudioTool("chevron-right", "Studio.NextLevel", () => Change(value => value.MoveLevel(true)));
        toggleAll = StudioTool("expand-all", "Studio.ExpandAll", ToggleAll);
        focusButton = StudioTool("focus", "Studio.Focus", ToggleFocus);
        fullButton = StudioTool("expand", "Studio.FullStructure", ToggleFull);
        exportButton = StudioTool("download", "Studio.ExportImage", () => _ = Safe(Export));
        var structureTools = Tools(Group(blocksButton, treeButton), Group(previous, next), toggleAll, focusButton, fullButton, exportButton);
        structureTools.Margin = new Thickness(12, 9, 12, 5);
        focusCaption.StudioResource(TextBlock.ForegroundProperty, "Muted");
        focusCaption.Margin = new Thickness(16, 0, 16, 9);
        focusCaption.IsVisible = false;
        analysisView = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), Margin = new Thickness(12, 8, 12, 0) };
        Row(analysisView, 0, structureTools);
        Row(analysisView, 1, focusCaption);
        Row(analysisView, 2, panes);
        archiveHost.IsVisible = false;
        archiveHost.Margin = new Thickness(12, 8, 12, 12);
        var body = new Grid();
        body.Children.Add(analysisView);
        body.Children.Add(archiveHost);
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Row(root, 0, header);
        Row(root, 1, body);
        historyPopup = new Popup
        {
            PlacementTarget = historyButton, Placement = PlacementMode.Bottom, VerticalOffset = 5,
            IsLightDismissEnabled = true, Child = HistoryPanel()
        };
        root.Children.Add(historyPopup);
        Content = root;
        AddHandler(KeyDownEvent, KeyPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        SizeChanged += (_, args) => LayoutPanes(args.NewSize.Width);
        AttachedToVisualTree += (_, _) =>
        {
            Localizer.Changed -= LanguageChanged;
            Localizer.Changed += LanguageChanged;
            RefreshFont();
            LayoutPanes(Bounds.Width);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            Localizer.Changed -= LanguageChanged;
            historyPopup.IsOpen = false;
        };
        try
        {
            var saved = File.ReadAllText(ExportPreference).Trim().ToLowerInvariant();
            if (new[] { ".pdf", ".svg", ".emf", ".png", ".html" }.Contains(saved)) exportFormat = saved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        if (!string.IsNullOrWhiteSpace(input)) state = new SentenceStudioState(new SentenceAnalysis(input));
        Render(updateSource: true);
    }

    private ContextMenu Menu(params (string Key, Func<Task> Action)[] entries)
    {
        var menu = new ContextMenu();
        foreach (var (key, action) in entries)
        {
            var item = new MenuItem { Header = TextKey(key) };
            item.Click += async (_, _) => await Safe(action);
            menu.Items.Add(item);
        }
        return menu;
    }

    private ContextMenu StructureMenu() => Menu(("Studio.CopyStructure", CopyStructure), ("Studio.CopyExplanation", CopyExplanation));

    private static Button StudioTool(string icon, string key, Action action)
    {
        var button = DesktopUi.IconButton(icon, TextKey(key), action);
        button.Width = 31;
        button.Height = 30;
        button.MinHeight = 0;
        button.Margin = new Thickness(0, 0, 3, 4);
        button.Classes.Add("studio-tool");
        return button;
    }

    private static Button SmallButton(string text, string key, Action action)
    {
        var button = Button(text, action);
        button.MinHeight = 30;
        button.Padding = new Thickness(9, 4);
        ToolTip.SetTip(button, TextKey(key));
        AutomationProperties.SetName(button, TextKey(key));
        return button;
    }

    private static Control ModeIcon(bool treeMode, bool selected)
    {
        var data = treeMode
            ? "F1 M3.5,8.5 H7 A1.5,1.5 0 0 1 8.5,10 V14 A1.5,1.5 0 0 1 7,15.5 H3.5 A1.5,1.5 0 0 1 2,14 V10 A1.5,1.5 0 0 1 3.5,8.5 Z M17,2 H20.5 A1.5,1.5 0 0 1 22,3.5 V6.5 A1.5,1.5 0 0 1 20.5,8 H17 A1.5,1.5 0 0 1 15.5,6.5 V3.5 A1.5,1.5 0 0 1 17,2 Z M17,16 H20.5 A1.5,1.5 0 0 1 22,17.5 V20.5 A1.5,1.5 0 0 1 20.5,22 H17 A1.5,1.5 0 0 1 15.5,20.5 V17.5 A1.5,1.5 0 0 1 17,16 Z M8.5,11 H11 V4 H15.5 V6 H13 V18 H15.5 V20 H11 V13 H8.5 Z"
            : "M5,3 H19 A2,2 0 0 1 21,5 V6 A2,2 0 0 1 19,8 H5 A2,2 0 0 1 3,6 V5 A2,2 0 0 1 5,3 Z M8,10 H16 A2,2 0 0 1 18,12 V13 A2,2 0 0 1 16,15 H8 A2,2 0 0 1 6,13 V12 A2,2 0 0 1 8,10 Z M8,17 H19 A2,2 0 0 1 21,19 V20 A2,2 0 0 1 19,22 H8 A2,2 0 0 1 6,20 V19 A2,2 0 0 1 8,17 Z";
        var path = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(data), Width = 17, Height = 17, Stretch = Stretch.Uniform };
        path.StudioResource(Avalonia.Controls.Shapes.Shape.FillProperty, selected ? "Accent" : "Muted");
        return path;
    }

    private static Border Group(params Button[] tools)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var button in tools)
        {
            button.Margin = new Thickness(0);
            button.Height = 28;
            button.Width = tools[0] == button && tools.Length == 2 ? 35 : 31;
            row.Children.Add(button);
        }
        var group = new Border { Child = row, Padding = new Thickness(2), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 7, 4) };
        group.StudioResource(Border.BackgroundProperty, "ControlSurface");
        return group;
    }

    private static StackPanel IconLabel(string icon, string label)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(DesktopUi.Icon(icon));
        panel.Children.Add(DesktopUi.Text(label));
        return panel;
    }

    private static Border Pane(Control content)
    {
        var pane = new Border { Child = content, CornerRadius = new CornerRadius(10), Padding = new Thickness(12), BorderThickness = new Thickness(1) };
        pane.StudioResource(Border.BackgroundProperty, "CardSurface");
        pane.StudioResource(Border.BorderBrushProperty, "Line");
        return pane;
    }

    private void LanguageChanged(object? sender, EventArgs args) => Render(updateSource: false);

    internal void RefreshFont()
    {
        var nextScale = workspace.Settings.ChatFontSize / 14d;
        if (Math.Abs(nextScale - readingScale) < 0.001 && !firstLayout) return;
        readingScale = nextScale;
        editor.FontSize = workspace.Settings.ChatFontSize;
        original.FontSize = 18 * readingScale;
        original.LineHeight = original.FontSize * 1.54;
        Render(updateSource: false);
    }

    internal void SetInput(string? input)
    {
        if (!string.IsNullOrWhiteSpace(input) && state?.Analysis.Nodes.Count is not > 0 && !IsBusy)
        {
            editor.Text = input;
            state = new SentenceStudioState(new SentenceAnalysis(input));
            Render(updateSource: true);
        }
    }

    internal void ShowAnalysis(SentenceAnalysis analysis)
    {
        var sameSource = state?.Analysis.OriginalText == analysis.OriginalText;
        state = sameSource && state is { } current ? current.WithAnalysis(analysis) : new SentenceStudioState(analysis);
        if (!sameSource)
        {
            tree = false;
            zoom = 1;
            beforeFocusOriginal = beforeFocusBlocks = null;
            blocksScroll.Offset = new Vector(0, 0);
            graphScroll.Offset = new Vector(0, 0);
        }
        analysisSource = analysis.OriginalText;
        editor.Text = analysis.OriginalText;
        editorPanel.IsVisible = false;
        awaitingFirstFit = true;
        Render(updateSource: true);
        SetStatus(null);
    }

    internal void Discard()
    {
        closed = true;
        pending?.Cancel();
        historyPopup.IsOpen = false;
        Localizer.Changed -= LanguageChanged;
    }

    private void SetStatus(string? key)
    {
        status.Text = key is null ? null : TextKey(key);
        status.IsVisible = !string.IsNullOrEmpty(status.Text);
    }

    private async Task Safe(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { if (!closed) SetStatus(null); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (closed) return;
            status.Text = error is Lector.Core.AiProviderException ? TextKey(ConversationManager.RequestErrorResource(error)) : error.Message;
            status.IsVisible = true;
        }
    }

    private void UpdateActions()
    {
        if (analyze is null) return;
        var source = editor.Text ?? "";
        analyze.IsEnabled = !IsBusy && !string.IsNullOrWhiteSpace(source) && source.Length <= SentenceAnalysisService.MaximumSourceLength;
        analyze.Content = TextKey(analysisSource == source ? "Studio.AnalyzeAgain" : "Studio.Analyze");
        stop.IsVisible = IsBusy;
        historyButton.IsEnabled = archiveButton.IsEnabled = !IsBusy;
        sourceButton.IsEnabled = !IsBusy;
        editor.IsReadOnly = IsBusy;
        if (!IsBusy && source.Length > SentenceAnalysisService.MaximumSourceLength) SetStatus("Studio.SourceTooLong");
        var nodes = state?.VisibleNodes();
        var levels = state?.AdjacentLevels();
        previous.IsEnabled = levels?.Previous is not null;
        next.IsEnabled = levels?.Next is not null;
        toggleAll.IsEnabled = state?.HasBranches == true;
        exportButton.IsEnabled = nodes is { Count: > 0 } && !IsBusy;
        var allExpanded = state?.AreAllExpanded == true;
        toggleAll.Content = DesktopUi.Icon(allExpanded ? "collapse-all" : "expand-all");
        ToolTip.SetTip(toggleAll, TextKey(allExpanded ? "Studio.CollapseAll" : "Studio.ExpandAll"));
        SetSelected(blocksButton, !tree);
        SetSelected(treeButton, tree);
        blocksButton.Content = ModeIcon(false, !tree);
        treeButton.Content = ModeIcon(true, tree);
        SetSelected(focusButton, state?.Focus is not null);
        SetSelected(fullButton, full);
        fullButton.Content = DesktopUi.Icon(full ? "collapse" : "expand");
        focusCaption.IsVisible = state?.Focus is not null;
        focusCaption.Text = state?.Focus is { } focus && state is { } current ?
            Localizer.Text("Studio.FocusCaption", current.Analysis.OriginalText.Substring(focus.StartOffset, focus.Length).ReplaceLineEndings(" ")) : null;
    }

    private static void SetSelected(Button button, bool selected)
    {
        button.Classes.Set("selected", selected);
        button.StudioResource(Avalonia.Controls.Button.BackgroundProperty, selected ? "AccentSoft" : "Transparent");
        button.StudioResource(Avalonia.Controls.Button.BorderBrushProperty, selected ? "Accent" : "Transparent");
        button.StudioResource(Avalonia.Controls.Button.ForegroundProperty, selected ? "Accent" : "Muted");
    }

    private async Task Analyze()
    {
        if (IsBusy || string.IsNullOrWhiteSpace(editor.Text)) return;
        var source = SentenceSourceCleaner.Prepare(editor.Text);
        if (source.Length > SentenceAnalysisService.MaximumSourceLength) { SetStatus("Studio.SourceTooLong"); return; }
        editor.Text = source;
        CloseArchive();
        historyPopup.IsOpen = false;
        editorPanel.IsVisible = false;
        using var request = new CancellationTokenSource();
        pending = request;
        UpdateActions();
        SetStatus("Studio.Analyzing");
        try
        {
            var options = workspace.Chat.GetSentenceAnalysisOptions();
            var analysis = source == analysisSource ? null : await workspace.Studio.FindAsync(source, options, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (closed) return;
            if (analysis is null)
            {
                var result = await workspace.Chat.AnalyzeSentenceAsync(source, options, request.Token, new Progress<SentenceSpinePreview>(preview =>
                {
                    if (!closed && pending == request && !request.IsCancellationRequested) ShowPreview(preview);
                }));
                request.Token.ThrowIfCancellationRequested();
                if (closed) return;
                if (result is null) { SetStatus("Studio.Connect"); return; }
                analysis = SentenceAnalysisBalance.Prepare(result.Result.Analysis);
                if (analysis.Nodes.Count == 0) { SetStatus("Studio.NoStructure"); return; }
                ShowAnalysis(analysis);
                try { await workspace.Studio.SaveAsync(analysis, result.Result.Issues.Count == 0 ? options : null); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { SetStatus("Studio.HistorySaveFailed"); }
            }
            else ShowAnalysis(analysis);
        }
        catch (TimeoutException) { if (!closed) SetStatus("Studio.Timeout"); }
        finally
        {
            pending = null;
            ShowPreview(null);
            if (!closed) UpdateActions();
        }
    }

    private void ShowPreview(SentenceSpinePreview? preview)
    {
        previewPanel.IsVisible = preview is not null;
        if (preview is null) { previewContent.Content = null; return; }
        var caption = DesktopUi.Text(TextKey("Studio.SpinePreview"), 12);
        caption.StudioResource(TextBlock.ForegroundProperty, "Muted");
        var body = new StackPanel { Spacing = 3 };
        body.Children.Add(caption);
        body.Children.Add(DesktopUi.Text(preview.Label, 12 * readingScale, true));
        body.Children.Add(DesktopUi.Text(preview.Head, 15 * readingScale));
        if (preview.BranchHead is not null)
        {
            var branch = new StackPanel { Margin = new Thickness(12, 5, 0, 0), Spacing = 3 };
            branch.Children.Add(DesktopUi.Text(preview.BranchLabel, 12 * readingScale, true));
            branch.Children.Add(DesktopUi.Text(preview.BranchHead, 15 * readingScale));
            body.Children.Add(branch);
        }
        previewContent.Content = new ScrollViewer { Content = body, MaxHeight = 152 };
    }

    private void Back()
    {
        if (CloseArchive()) return;
        if (historyPopup.IsOpen) { historyPopup.IsOpen = false; return; }
        if (full) { ToggleFull(); return; }
        CloseRequested?.Invoke();
    }

    private void ToggleSource()
    {
        CloseArchive();
        editorPanel.IsVisible = !editorPanel.IsVisible;
        if (editorPanel.IsVisible) editor.Focus();
    }

    private async Task ToggleHistory()
    {
        if (historyPopup.IsOpen) { historyPopup.IsOpen = false; return; }
        if (IsBusy) return;
        CloseArchive();
        historyEntries.Children.Clear();
        historyEntries.Children.Add(DesktopUi.Text(TextKey("Studio.HistoryLoading"), 12));
        historyPopup.IsOpen = true;
        var entries = await workspace.Studio.ListAsync();
        if (!historyPopup.IsOpen || closed) return;
        historyEntries.Children.Clear();
        if (entries.Count == 0) historyEntries.Children.Add(DesktopUi.Text(TextKey("Studio.HistoryEmpty"), 12));
        foreach (var entry in entries)
        {
            var delete = StudioTool("close", "Studio.DeleteHistory", () => _ = Safe(async () =>
            {
                await workspace.Studio.DeleteAsync(entry);
                historyPopup.IsOpen = false;
                await ToggleHistory();
            }));
            delete.Width = 30;
            delete.Height = 30;
            delete.StudioResource(Avalonia.Controls.Button.ForegroundProperty, "DangerInk");
            delete.VerticalAlignment = VerticalAlignment.Center;
            delete.Margin = new Thickness(0);
            var open = Button("", () => Safe(async () =>
            {
                var saved = await workspace.Studio.ReadAsync(entry);
                historyPopup.IsOpen = false;
                CloseArchive();
                ShowAnalysis(saved);
            }));
            open.Content = Column(DesktopUi.Text(entry.Preview, 14, true), DesktopUi.Text(entry.UpdatedAt.ToString("g", Culture), 11));
            open.Background = Brushes.Transparent;
            open.BorderBrush = Brushes.Transparent;
            open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            open.Padding = new Thickness(8, 6);
            ToolTip.SetTip(open, entry.Preview);
            var row = new DockPanel();
            DockPanel.SetDock(delete, Dock.Left);
            row.Children.Add(delete);
            row.Children.Add(open);
            var card = new Border { Child = row, Padding = new Thickness(3), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1) };
            card.StudioResource(Border.BackgroundProperty, "ControlSurface");
            card.StudioResource(Border.BorderBrushProperty, "Line");
            historyEntries.Children.Add(card);
        }
    }

    private Border HistoryPanel()
    {
        var panel = new Border
        {
            Child = new ScrollViewer { Content = historyEntries, MaxHeight = 338 }, Width = 372,
            Padding = new Thickness(10), CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1)
        };
        panel.StudioResource(Border.BackgroundProperty, "CardSurface");
        panel.StudioResource(Border.BorderBrushProperty, "Line");
        return panel;
    }

    private async Task ToggleArchive()
    {
        if (CloseArchive() || IsBusy) return;
        historyPopup.IsOpen = false;
        if (full) ToggleFull();
        sourceBeforeArchive = editorPanel.IsVisible;
        editorPanel.IsVisible = false;
        if (archive is null)
        {
            archive = new ArchiveView(TextKey("Studio.Archive"), workspace.Studio, async entry =>
            {
                var saved = await workspace.Studio.ReadAsync(entry);
                CloseArchive();
                ShowAnalysis(saved);
            });
            archiveHost.Content = archive;
        }
        archiveHost.IsVisible = true;
        analysisView.IsVisible = false;
        await archive.ReloadAsync();
    }

    private bool CloseArchive()
    {
        if (!archiveHost.IsVisible) return false;
        archiveHost.IsVisible = false;
        analysisView.IsVisible = true;
        editorPanel.IsVisible = sourceBeforeArchive;
        return true;
    }

    private void LayoutPanes(double width)
    {
        if (width <= 0) return;
        var nextStacked = width < 634;
        if (!firstLayout && nextStacked == stacked) return;
        firstLayout = false;
        stacked = nextStacked;
        panes.ColumnDefinitions[0].MinWidth = stacked ? 0 : 185;
        panes.ColumnDefinitions[2].MinWidth = stacked ? 0 : 225;
        divider.ResizeDirection = stacked ? GridResizeDirection.Rows : GridResizeDirection.Columns;
        divider.Width = stacked ? double.NaN : 2;
        divider.Height = stacked ? 2 : double.NaN;
        divider.HorizontalAlignment = stacked ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        divider.VerticalAlignment = stacked ? VerticalAlignment.Center : VerticalAlignment.Stretch;
        Grid.SetColumn(divider, stacked ? 0 : 1);
        Grid.SetRow(divider, stacked ? 1 : 0);
        originalPane.Padding = analysisPane.Padding = new Thickness(stacked ? 8 : 12);
        ApplyPaneLayout();
    }

    private void ApplyPaneLayout()
    {
        originalPane.IsVisible = divider.IsVisible = !full;
        panes.ColumnDefinitions[0].Width = full || !stacked ? new GridLength(full ? 1 : 42, GridUnitType.Star) : new GridLength(1, GridUnitType.Star);
        panes.ColumnDefinitions[1].Width = new GridLength(full || stacked ? 0 : 8);
        panes.ColumnDefinitions[2].Width = full || stacked ? new GridLength(0) : new GridLength(58, GridUnitType.Star);
        panes.RowDefinitions[0].Height = new GridLength(!full && stacked ? 39 : 1, GridUnitType.Star);
        panes.RowDefinitions[1].Height = new GridLength(!full && stacked ? 8 : 0);
        panes.RowDefinitions[2].Height = full || !stacked ? new GridLength(0) : new GridLength(61, GridUnitType.Star);
        Grid.SetColumn(analysisPane, full || stacked ? 0 : 2);
        Grid.SetRow(analysisPane, !full && stacked ? 2 : 0);
        Grid.SetColumnSpan(analysisPane, full ? 3 : 1);
    }

    private void KeyPressed(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            if (historyPopup.IsOpen) historyPopup.IsOpen = false;
            else if (CloseArchive()) { }
            else if (full) ToggleFull();
            else if (state?.Focus is not null) ToggleFocus();
            else CloseRequested?.Invoke();
            args.Handled = true;
        }
        else if (args.Key == Key.F11)
        {
            ToggleFull();
            args.Handled = true;
        }
        else if (!editor.IsFocused && (args.Key is Key.Left or Key.Right) &&
            (args.KeyModifiers == KeyModifiers.Control || args.KeyModifiers == KeyModifiers.Meta))
        {
            Change(value => value.MoveLevel(args.Key == Key.Right));
            args.Handled = true;
        }
    }

    private void OriginalSelectionChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (adjustingSelection || state is null || !original.IsFocused ||
            args.Property != TextBox.SelectionStartProperty && args.Property != TextBox.SelectionEndProperty) return;
        var start = Math.Min(original.SelectionStart, original.SelectionEnd);
        var previousNodes = state.VisibleNodes();
        state.SelectOriginal(new TextSpan(start + (originalProjection?.StartOffset ?? 0), Math.Abs(original.SelectionEnd - original.SelectionStart)));
        if (ReferenceEquals(previousNodes, state.VisibleNodes())) RefreshSelection(updateSource: false);
        else Render(updateSource: false);
    }

    private void Choose(SyntaxNode node)
    {
        if (state is not { } current) return;
        var previousNodes = current.VisibleNodes();
        if (!current.Select(node.Id)) return;
        if (ReferenceEquals(previousNodes, current.VisibleNodes())) RefreshSelection(updateSource: true);
        else Render(updateSource: true);
    }

    private void Change(Action<SentenceStudioState> action)
    {
        if (state is null) return;
        action(state);
        Render(updateSource: false);
    }

    private void ToggleAll() => Change(value => value.SetAll(!value.AreAllExpanded));

    private void ToggleFocus()
    {
        if (state is null) return;
        if (state.Focus is not null)
        {
            state.ClearFocus();
            Render(updateSource: true);
            var originalOffset = beforeFocusOriginal;
            var blocksOffset = beforeFocusBlocks;
            Dispatcher.UIThread.Post(() =>
            {
                if (originalOffset is { } offset && OriginalScrollViewer() is { } viewer) viewer.Offset = offset;
                if (blocksOffset is { } blocks) blocksScroll.Offset = blocks;
            }, DispatcherPriority.Background);
            beforeFocusOriginal = beforeFocusBlocks = null;
        }
        else
        {
            beforeFocusOriginal = OriginalScrollViewer()?.Offset;
            beforeFocusBlocks = blocksScroll.Offset;
            if (state.FocusCurrent(original.CaretIndex + (originalProjection?.StartOffset ?? 0)))
                Render(updateSource: true);
        }
    }

    private ScrollViewer? OriginalScrollViewer() => original.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    private void ToggleFull()
    {
        full = !full;
        ApplyPaneLayout();
        UpdateActions();
        StructureFullScreenChanged?.Invoke(full);
    }

    private void SetMode(bool value)
    {
        if (tree == value) return;
        tree = value;
        if (tree) awaitingFirstFit = true;
        Render(updateSource: false);
    }

    private void FormatOriginal()
    {
        if (state is { } current)
        {
            var span = current.Focus ?? new TextSpan(0, current.Analysis.OriginalText.Length);
            var text = current.Analysis.OriginalText.Substring(span.StartOffset, span.Length);
            adjustingSelection = true;
            if (originalProjection != span || original.Text != text) original.Text = text;
            originalProjection = span;
            if (current.Selection is { } selection)
            {
                original.SelectionStart = Math.Clamp(selection.StartOffset - span.StartOffset, 0, text.Length);
                original.SelectionEnd = Math.Clamp(selection.EndOffset - span.StartOffset, 0, text.Length);
            }
            adjustingSelection = false;
        }
    }

    private void RefreshSelection(bool updateSource)
    {
        UpdateActions();
        if (updateSource) FormatOriginal();
        foreach (var (id, element) in nodeControls)
        {
            if (element is not Border card) continue;
            var selected = state?.NodeId == id;
            if (tree)
            {
                card.StudioResource(Border.BackgroundProperty, selected ? "AccentSoft" : "CardSurface");
                card.StudioResource(Border.BorderBrushProperty, selected || IsAdjacent(id) ? "Accent" : "Line");
            }
            else
            {
                card.StudioResource(Border.BackgroundProperty, selected ? "AccentSoft" : "Transparent");
                card.StudioResource(Border.BorderBrushProperty, selected ? "Accent" : "Transparent");
                if (card.Child is Border inner)
                    inner.StudioResource(Border.BackgroundProperty, selected ? "AccentSoft" : "ControlSurface");
            }
        }
        if (treeCanvas?.Children.OfType<TreeLines>().FirstOrDefault() is { } lines)
        {
            lines.SelectedId = state?.NodeId;
            lines.InvalidateVisual();
        }
    }

    private void Render(bool updateSource)
    {
        if (closed) return;
        UpdateActions();
        if (updateSource) FormatOriginal();
        var offset = blocksScroll.Offset;
        var graphOffset = graphScroll.Offset;
        nodeControls.Clear();
        if (state is not { } analysis || analysis.VisibleNodes().Count == 0)
        {
            var empty = DesktopUi.Text(TextKey("Studio.Incomplete"), 14);
            empty.TextAlignment = TextAlignment.Center;
            empty.MaxWidth = 285;
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            empty.VerticalAlignment = VerticalAlignment.Center;
            empty.StudioResource(TextBlock.ForegroundProperty, "Muted");
            presentation.Content = empty;
            blocksScroll.IsVisible = true;
            graphLayout.IsVisible = false;
            return;
        }
        blocksScroll.IsVisible = !tree;
        graphLayout.IsVisible = tree;
        var nodes = analysis.VisibleNodes();
        if (tree && nodes.Count > 240) nodes = nodes.Take(240).ToArray();
        var excerpts = SentenceStructureExcerpts.CreateVisible(analysis.Analysis.OriginalText, nodes);
        var marks = SentenceCardNumbers.Locate(analysis.Analysis.OriginalText, nodes, excerpts);
        var numbers = SentenceCardNumbers.ChildNumbers(nodes);
        if (!tree)
        {
            var blocks = new StackPanel();
            foreach (var node in nodes)
            {
                if (node.IsJunction)
                {
                    var dot = new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5),
                        HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(10, 4, 0, 8) };
                    dot.StudioResource(Border.BackgroundProperty, "Accent");
                    blocks.Children.Add(dot);
                    continue;
                }
                var card = CreateCard(node, excerpts[node.Id], marks.GetValueOrDefault(node.Id) ?? [], numbers.GetValueOrDefault(node.Id), graph: false);
                card.Margin = new Thickness(Math.Min(analysis.Level(node), 8) * 9, 0, 5, 4);
                blocks.Children.Add(card);
                nodeControls[node.Id] = card;
            }
            presentation.Content = blocks;
            Dispatcher.UIThread.Post(() => blocksScroll.Offset = offset, DispatcherPriority.Background);
            return;
        }
        var shapes = new List<SentenceGraphNode>(nodes.Count);
        foreach (var node in nodes)
        {
            if (node.IsJunction)
            {
                shapes.Add(new(node.Id, "", "", 12, 12, node.ParentId, IsJunction: true));
                continue;
            }
            var card = CreateCard(node, excerpts[node.Id], marks.GetValueOrDefault(node.Id) ?? [], numbers.GetValueOrDefault(node.Id), graph: true);
            var text = excerpts[node.Id];
            var units = text.EnumerateRunes().Sum(rune => rune.Value >= 0x2E80 ? 1.65 : 1d);
            var maximum = Math.Clamp(224 + (text.Length - 250) * 0.28, 224, 510);
            var width = Math.Clamp(58 + units * 5.5, 128, maximum) * readingScale;
            card.Width = width;
            card.Measure(new Size(width, double.PositiveInfinity));
            nodeControls[node.Id] = card;
            shapes.Add(new(node.Id, "", "", width, Math.Ceiling(card.DesiredSize.Height) + 2, node.ParentId));
        }
        var layout = SentenceGraphLayout.Tree(shapes, compact: false);
        treeSize = layout.Size;
        treeCanvas = new Canvas
        {
            Width = layout.Size.Width, Height = layout.Size.Height, Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
        };
        var lines = new TreeLines(layout, analysis.NodeId) { Width = layout.Size.Width, Height = layout.Size.Height, IsHitTestVisible = false };
        treeCanvas.Children.Add(lines);
        foreach (var placed in layout.Nodes)
        {
            Control item;
            if (placed.Node.IsJunction)
            {
                var dot = new Border { CornerRadius = new CornerRadius(6) };
                dot.StudioResource(Border.BackgroundProperty, "Accent");
                item = dot;
            }
            else item = nodeControls[placed.Node.Id];
            item.Width = placed.Bounds.Width;
            item.Height = placed.Bounds.Height;
            Canvas.SetLeft(item, placed.Bounds.Left);
            Canvas.SetTop(item, placed.Bounds.Top);
            treeCanvas.Children.Add(item);
        }
        ApplyZoom();
        Dispatcher.UIThread.Post(() =>
        {
            if (awaitingFirstFit) FitTreeCore(automatic: true);
            else graphScroll.Offset = graphOffset;
        }, DispatcherPriority.Background);
    }

    private Control CreateCard(SyntaxNode node, string excerpt, IReadOnlyList<SentenceCardMark> marks, int number, bool graph)
    {
        var current = state!;
        var selected = current.NodeId == node.Id;
        var titleSize = (graph ? 11 : 12) * readingScale;
        var bodySize = (graph ? 14 : 15) * readingScale;
        var label = string.IsNullOrWhiteSpace(node.Label) ? TextKey("Studio.Node." + node.NodeType) : node.Label;
        if (node.Depth > 8 && current.NodeById(node.ParentId) is { } parent)
            label = (string.IsNullOrWhiteSpace(parent.Label) ? TextKey("Studio.Node." + parent.NodeType) : parent.Label) + " › " + label;
        var title = DesktopUi.Text(null, titleSize, true);
        title.FontFamily = FontFamily;
        title.StudioResource(TextBlock.ForegroundProperty, "Muted");
        if (number > 0)
        {
            var prefix = new Run(SentenceCardNumbers.Prefix(number));
            prefix.StudioResource(TextElement.ForegroundProperty, "Accent");
            title.Inlines!.Add(prefix);
        }
        title.Inlines!.Add(new Run(label));
        var body = DesktopUi.Text(null, bodySize);
        body.FontFamily = FontFamily;
        body.LineHeight = (graph ? 19 : 22) * readingScale;
        foreach (var (text, marker) in SentenceCardNumbers.Parts(excerpt, marks))
        {
            var run = new Run(text);
            if (marker)
            {
                run.FontWeight = FontWeight.SemiBold;
                run.StudioResource(TextElement.ForegroundProperty, "Accent");
            }
            body.Inlines!.Add(run);
        }
        var content = new StackPanel();
        content.Children.Add(title);
        if (!string.IsNullOrWhiteSpace(node.Summary))
        {
            var summary = DesktopUi.Text(node.Summary, titleSize);
            summary.FontFamily = FontFamily;
            summary.StudioResource(TextBlock.ForegroundProperty, "Muted");
            summary.Margin = new Thickness(0, 2, 0, graph ? 3 : 0);
            content.Children.Add(summary);
        }
        body.Margin = new Thickness(0, 3, 0, 0);
        content.Children.Add(body);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(content);
        if (current.HasChildren(node.Id))
        {
            var expanded = current.VisibleNodes().Any(child => child.ParentId == node.Id);
            var disclosure = SmallButton(expanded ? "−" : "+", expanded ? "Studio.CollapseBranch" : "Studio.ExpandBranch", () => Change(value => value.ToggleBranch(node.Id)));
            disclosure.FontFamily = FontFamily;
            disclosure.Width = graph ? 20 : 26;
            disclosure.Height = graph ? 20 : 25;
            disclosure.MinHeight = 0;
            disclosure.Padding = new Thickness(0);
            disclosure.Margin = new Thickness(4, 0, 0, 0);
            disclosure.VerticalAlignment = VerticalAlignment.Top;
            disclosure.CornerRadius = new CornerRadius(graph ? 10 : 6);
            Grid.SetColumn(disclosure, 1);
            grid.Children.Add(disclosure);
            disclosure.Click += (_, args) => args.Handled = true;
        }
        var card = new Border
        {
            Child = grid, CornerRadius = new CornerRadius(6), Padding = graph ? new Thickness(9, 5) : new Thickness(8),
            BorderThickness = graph ? new Thickness(1) : new Thickness(3, 0, 0, 0),
            Cursor = new Cursor(StandardCursorType.Hand), Focusable = true
        };
        card.StudioResource(Border.BackgroundProperty, selected ? "AccentSoft" : graph ? "CardSurface" : "ControlSurface");
        if (graph) card.StudioResource(Border.BorderBrushProperty, selected || IsAdjacent(node.Id) ? "Accent" : "Line");
        else card.BorderBrush = Rail(node.NodeType);
        var hover = node.Translation;
        if (string.IsNullOrWhiteSpace(hover) && !current.Analysis.OriginalText.AsSpan(node.StartOffset, node.Length).SequenceEqual(excerpt))
            hover = SentenceStructureExcerpts.FullText(current.Analysis.OriginalText, node);
        if (!string.IsNullOrWhiteSpace(hover))
        {
            ToolTip.SetTip(card, new TextBlock { Text = hover, MaxWidth = 420, FontSize = workspace.Settings.ChatFontSize, TextWrapping = TextWrapping.Wrap });
            ToolTip.SetShowDelay(card, 350);
            AutomationProperties.SetHelpText(card, hover);
        }
        AutomationProperties.SetName(card, label + " · " + excerpt);
        card.PointerReleased += (_, args) =>
        {
            if (args.InitialPressMouseButton != MouseButton.Left || args.Source is Button) return;
            Choose(node);
            args.Handled = true;
        };
        card.DoubleTapped += (_, args) =>
        {
            if (args.Source is Button) return;
            Change(value => value.ToggleBranch(node.Id));
            args.Handled = true;
        };
        card.KeyDown += (_, args) =>
        {
            if (args.Key is not (Key.Enter or Key.Space)) return;
            Choose(node);
            args.Handled = true;
        };
        if (graph) return card;
        var chrome = new Border { Child = card, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(1) };
        chrome.StudioResource(Border.BackgroundProperty, selected ? "AccentSoft" : "Transparent");
        chrome.StudioResource(Border.BorderBrushProperty, selected ? "Accent" : "Transparent");
        return chrome;
    }

    private bool IsAdjacent(string id) => state?.SelectedNode is { } selected && (selected.ParentId == id || selected.ChildIds.Contains(id));

    private IBrush Rail(SyntaxNodeType type)
    {
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        var color = type switch
        {
            SyntaxNodeType.Sentence or SyntaxNodeType.MainClause => dark ? "#7EABE7" : "#406BA1",
            SyntaxNodeType.SubordinateClause => dark ? "#6CB392" : "#418569",
            SyntaxNodeType.CoordinateClause => dark ? "#60BAB8" : "#2F7D80",
            _ => dark ? "#899BAF" : "#687A90"
        };
        return new SolidColorBrush(Color.Parse(color));
    }

    private void ZoomBy(double increment)
    {
        if (!tree) return;
        var center = graphScroll.Offset + new Vector(graphScroll.Viewport.Width / 2, graphScroll.Viewport.Height / 2);
        var previousZoom = zoom;
        zoom = Math.Clamp(zoom + increment, 0.1, 2.5);
        ApplyZoom();
        graphScroll.Offset = center * (zoom / previousZoom) - new Vector(graphScroll.Viewport.Width / 2, graphScroll.Viewport.Height / 2);
    }

    private void ApplyZoom()
    {
        if (treeCanvas is null) return;
        treeCanvas.RenderTransformOrigin = RelativePoint.TopLeft;
        treeCanvas.RenderTransform = new ScaleTransform(zoom, zoom);
        graphSurface.Width = treeSize.Width * zoom;
        graphSurface.Height = treeSize.Height * zoom;
        if (graphSurface.Child != treeCanvas) graphSurface.Child = treeCanvas;
        zoomLabel.Text = Math.Round(zoom * 100).ToString(CultureInfo.InvariantCulture) + "%";
    }

    private void FitTree() => FitTreeCore(automatic: false);

    private void FitTreeCore(bool automatic)
    {
        if (treeSize.Width <= 0 || treeSize.Height <= 0 || graphScroll.Viewport.Width <= 0 || graphScroll.Viewport.Height <= 0) return;
        zoom = Math.Clamp(Math.Min(graphScroll.Viewport.Width / treeSize.Width, graphScroll.Viewport.Height / treeSize.Height), automatic ? 0.55 : 0.1, 1);
        awaitingFirstFit = false;
        ApplyZoom();
        if (automatic && state?.NodeId is { } id && nodeControls.TryGetValue(id, out var node))
            graphScroll.Offset = new Vector((Canvas.GetLeft(node) + node.Width / 2) * zoom - graphScroll.Viewport.Width / 2,
                (Canvas.GetTop(node) + node.Height / 2) * zoom - graphScroll.Viewport.Height / 2);
        else graphScroll.Offset = new Vector(0, 0);
    }

    private void GraphWheel(object? sender, PointerWheelEventArgs args)
    {
        if (!args.KeyModifiers.HasFlag(KeyModifiers.Control) && !args.KeyModifiers.HasFlag(KeyModifiers.Meta)) return;
        ZoomBy(args.Delta.Y > 0 ? 0.1 : -0.1);
        args.Handled = true;
    }

    private void BeginPan(object? sender, PointerPressedEventArgs args)
    {
        var buttons = args.GetCurrentPoint(graphScroll).Properties;
        if (buttons.IsMiddleButtonPressed || buttons.IsLeftButtonPressed && (args.Source == treeCanvas || args.Source == graphSurface))
        {
            graphScroll.Cursor = new Cursor(StandardCursorType.SizeAll);
            panStart = args.GetPosition(graphScroll);
            panOffset = graphScroll.Offset;
            args.Pointer.Capture(graphScroll);
            args.Handled = true;
        }
    }

    private void MovePan(object? sender, PointerEventArgs args)
    {
        if (panStart is not { } origin) return;
        var point = args.GetPosition(graphScroll);
        graphScroll.Offset = panOffset + new Vector(origin.X - point.X, origin.Y - point.Y);
        args.Handled = true;
    }

    private void EndPan(object? sender, PointerReleasedEventArgs args)
    {
        if (panStart is null) return;
        panStart = null;
        graphScroll.Cursor = Cursor.Default;
        args.Pointer.Capture(null);
        args.Handled = true;
    }

    private string ExportPreference => Path.Combine(workspace.DirectoryPath, "sentence-studio-export-format.txt");

    private async Task Export()
    {
        if (state is not { } current || current.VisibleNodes().Count == 0 || TopLevel.GetTopLevel(this) is not { } top) return;
        var formats = new[] { ".pdf", ".svg", ".emf", ".png", ".html" };
        var choices = formats.Select(extension => new FilePickerFileType(extension[1..].ToUpperInvariant()) { Patterns = ["*" + extension] }).ToArray();
        var chosen = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = TextKey("Studio.ExportImage"), SuggestedFileName = ExportName(current.Analysis.OriginalText) + (tree ? "_ST" : "_SB") + exportFormat,
            DefaultExtension = exportFormat[1..],
            FileTypeChoices = choices.OrderBy(choice => choice.Patterns?.Contains("*" + exportFormat) == true ? 0 : 1).ToArray()
        });
        if (chosen is null) return;
        var extension = Path.GetExtension(chosen.Name).ToLowerInvariant();
        if (!formats.Contains(extension)) extension = exportFormat;
        using var output = new MemoryStream();
        if (extension == ".html")
        {
            var temporary = Directory.CreateTempSubdirectory("lector-html-");
            try
            {
                var path = Path.Combine(temporary.FullName, "analysis.html");
                await SentenceStudioHtml.SaveAsync(path, current, tree);
                await using var file = File.OpenRead(path);
                await file.CopyToAsync(output);
            }
            finally { temporary.Delete(recursive: true); }
        }
        else
        {
            var nodes = current.VisibleNodes();
            if (tree && nodes.Count > 240) nodes = nodes.Take(240).ToArray();
            var svg = tree ? SentenceGraphSvg.RenderTree(current.Analysis.OriginalText, nodes) : SentenceGraphSvg.RenderBlocks(current.Analysis.OriginalText, nodes);
            if (extension == ".svg") await output.WriteAsync(svg);
            else if (extension == ".emf") await output.WriteAsync(StudioEmf.Create(svg));
            else DiagramExport.Write(svg, extension[1..], output);
        }
        if (chosen.TryGetLocalPath() is { } destination)
            SentenceStudioImageFile.Save(destination, stream => output.WriteTo(stream));
        else
        {
            await using var file = await chosen.OpenWriteAsync();
            if (file.CanSeek) file.SetLength(0);
            output.Position = 0;
            await output.CopyToAsync(file);
        }
        exportFormat = extension;
        try { File.WriteAllText(ExportPreference, exportFormat); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static string ExportName(string source)
    {
        var words = System.Text.RegularExpressions.Regex.Matches(source, @"[\p{L}\p{M}\p{Nd}]+(?:['’ʼ\-‐‑][\p{L}\p{M}\p{Nd}]+)*")
            .Take(3).Select(match => match.Value).ToArray();
        var name = words.Length == 0 ? "LECTOR" : string.Join(' ', words);
        return name.Length <= 120 ? name : name[..120].TrimEnd();
    }

    private Task Copy(string? value) => !string.IsNullOrWhiteSpace(value) && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard
        ? clipboard.SetTextAsync(value) : Task.CompletedTask;

    private Task CopyStructure()
    {
        if (state is not { } current) return Task.CompletedTask;
        var text = new StringBuilder();
        foreach (var node in current.VisibleNodes().Where(node => !node.IsJunction))
            text.Append(' ', node.Depth * 2).Append(string.IsNullOrWhiteSpace(node.Label) ? TextKey("Studio.Node." + node.NodeType) : node.Label)
                .Append(" · ").AppendLine(SentenceStructureExcerpts.FullText(current.Analysis.OriginalText, node));
        return Copy(text.ToString());
    }

    private Task CopyExplanation() => Copy(state?.SelectedNode is { } node ?
        string.Join(Environment.NewLine, new[] { node.Label, node.Summary, node.Translation, node.Explanation }
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct()) : null);

    private sealed class TreeLines(SentenceGraphLayoutResult layout, string? selected) : Control
    {
        internal string? SelectedId { get; set; } = selected;

        public override void Render(DrawingContext context)
        {
            var muted = this.FindResource("Muted") as IBrush ?? Brushes.SlateGray;
            var accent = this.FindResource("Accent") as IBrush ?? Brushes.SeaGreen;
            foreach (var edge in layout.Edges)
            {
                var path = new StreamGeometry();
                using (var segment = path.Open())
                {
                    segment.BeginFigure(edge.Start, false);
                    segment.CubicBezierTo(edge.First, edge.Second, edge.End);
                    segment.EndFigure(false);
                }
                var highlighted = SelectedId is not null && (edge.From == SelectedId || edge.To == SelectedId);
                context.DrawGeometry(null, new Pen(highlighted ? accent : muted, highlighted ? 2 : 1), path);
            }
        }
    }
}

internal static class StudioResources
{
    internal static void StudioResource(this StyledElement target, AvaloniaProperty property, string resource)
    {
        if (resource == "Transparent") target.SetValue(property, Brushes.Transparent);
        else target.Bind(property, new DynamicResourceExtension(resource));
    }
}
