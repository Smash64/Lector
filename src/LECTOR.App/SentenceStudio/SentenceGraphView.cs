using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Lector.Core.SentenceStudio;

namespace Lector.App.SentenceStudio;

internal sealed class SentenceGraphView : UserControl
{
    private const int NodeLimit = 240;
    private const int BackgroundLayoutThreshold = 80;
    private const double MinimumScale = 0.10;
    private const double MaximumScale = 2.5;
    private const int MouseHorizontalWheel = 0x020E;
    private const double HorizontalWheelStep = 48;

    internal static IReadOnlyList<SyntaxNode> NodesForCanvas(IReadOnlyList<SyntaxNode> nodes) =>
        nodes.Count > NodeLimit ? nodes.Take(NodeLimit).ToArray() : nodes;

    private sealed record Input(IReadOnlyList<SyntaxNode> Nodes, bool Compact, string Locale, string Source, double FontScale);
    private sealed record ViewportPosition(double Scale, double X, double Y);

    private readonly Canvas scene = new() { Background = Brushes.Transparent };
    private readonly SentenceGraphLines lines = new();
    private readonly ScaleTransform scale = new(1, 1);
    private readonly ScrollViewer viewport;
    private readonly TextBlock notice;
    private readonly TextBlock zoomLabel;
    private readonly Button zoomOut, zoomIn, fit;
    private readonly Dictionary<string, (Button Button, PlacedSentenceNode Node)> elements = new(StringComparer.Ordinal);
    private ViewportPosition? savedViewport;
    private SentenceGraphLayoutResult? layout;
    private Input? input;
    private string? selectedId;
    private bool awaitingFirstFit;
    private MouseButton? panButton;
    private Point panStart;
    private Point offsetStart;
    private int revision;
    private HwndSource? windowSource;
    private double? queuedHorizontalOffset;

    internal event Action<string>? ItemSelected;
    internal event Action<string>? ItemDoubleClicked;
    internal event Action<string>? ExpansionRequested;

    internal SentenceGraphView()
    {
        var root = new DockPanel();
        Content = root;
        var toolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);
        zoomOut = AddTool(toolbar, "−", () => ZoomAt(scale.ScaleX / 1.2, ViewportCenter()));
        zoomIn = AddTool(toolbar, "+", () => ZoomAt(scale.ScaleX * 1.2, ViewportCenter()));
        zoomLabel = new TextBlock { MinWidth = 43, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 5, 5) };
        zoomLabel.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        toolbar.Children.Add(zoomLabel);
        fit = AddTool(toolbar, "", () => Fit(auto: false));
        notice = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6), Visibility = Visibility.Collapsed };
        notice.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        DockPanel.SetDock(notice, Dock.Top);
        root.Children.Add(notice);

        scene.LayoutTransform = scale;
        viewport = new ScrollViewer
        {
            Content = scene,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            PanningMode = PanningMode.Both,
            BorderThickness = new Thickness(1),
            Focusable = false
        };
        viewport.SetResourceReference(Control.BorderBrushProperty, "Line");
        viewport.SetResourceReference(Control.BackgroundProperty, "Page");
        root.Children.Add(viewport);
        viewport.SizeChanged += (_, _) => QueueFirstFit();
        viewport.ScrollChanged += (_, e) =>
        {
            if (IsVisible && !awaitingFirstFit && e.ViewportHeight > 0 && input is not null &&
                (e.HorizontalChange != 0 || e.VerticalChange != 0))
                savedViewport = CurrentViewport();
        };
        IsVisibleChanged += (_, e) =>
        {
            if (!(bool)e.NewValue)
                return;
            if (savedViewport is { } saved)
                ChangeViewport(saved);
            else
                QueueFirstFit();
        };
        viewport.PreviewMouseWheel += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
                return;
            ZoomAt(scale.ScaleX * (e.Delta > 0 ? 1.14 : 1 / 1.14), e.GetPosition(viewport));
            e.Handled = true;
        };
        scene.PreviewMouseDown += StartPan;
        viewport.PreviewMouseMove += MovePan;
        viewport.PreviewMouseUp += (_, e) =>
        {
            if (panButton != e.ChangedButton)
                return;
            viewport.ReleaseMouseCapture();
            e.Handled = true;
        };
        viewport.LostMouseCapture += (_, _) =>
        {
            panButton = null;
            viewport.ClearValue(CursorProperty);
        };
        Loaded += (_, _) =>
        {
            if (windowSource is null && PresentationSource.FromVisual(this) is HwndSource source)
            {
                windowSource = source;
                source.AddHook(OnWindowMessage);
            }
        };
        Unloaded += (_, _) =>
        {
            if (windowSource is { IsDisposed: false } source)
                source.RemoveHook(OnWindowMessage);
            windowSource = null;
            queuedHorizontalOffset = null;
        };
        RefreshLabels();
        UpdateZoomLabel();
    }

    internal void Update(IReadOnlyList<SyntaxNode> nodes, string? selectedNodeId, bool compact, string source, double fontScale)
    {
        var selectionChanged = selectedId != selectedNodeId;
        selectedId = selectedNodeId;
        var next = new Input(nodes, compact, Localizer.Language, source, fontScale);
        if (input == next)
        {
            if (selectionChanged)
                ApplySelection();
            return;
        }

        if (input?.Locale != next.Locale)
            RefreshLabels();
        input = next;
        RenderGraph();
    }

    internal void ResetViewport()
    {
        revision++;
        input = null;
        layout = null;
        elements.Clear();
        scene.Children.Clear();
        savedViewport = null;
        awaitingFirstFit = false;
    }

    private ViewportPosition? SelectedViewport(double zoom)
    {
        if (selectedId is not { } id || !elements.TryGetValue(id, out var item))
            return null;
        var bounds = item.Node.Bounds;
        return new(zoom, (bounds.X + bounds.Width / 2) * zoom - viewport.ViewportWidth / 2,
            (bounds.Y + bounds.Height / 2) * zoom - viewport.ViewportHeight / 2);
    }

    private async void RenderGraph()
    {
        if (input is not { } data)
            return;
        var request = ++revision;
        var visible = NodesForCanvas(data.Nodes);
        var omitted = visible.Count < data.Nodes.Count;
        var expandedParents = data.Nodes.Select(node => node.ParentId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var excerpts = SentenceStructureExcerpts.CreateVisible(data.Source, visible);
        var marks = SentenceCardNumbers.Locate(data.Source, visible, excerpts);
        var numbers = SentenceCardNumbers.ChildNumbers(visible);
        var visuals = visible.Select(node => CreateNode(node, expandedParents.Contains(node.Id), data.Compact,
            excerpts[node.Id], data.Source, marks.GetValueOrDefault(node.Id) ?? [],
            numbers.GetValueOrDefault(node.Id), data.FontScale)).ToArray();
        var nodes = visuals.Select(visual => visual.Node).ToArray();
        var buttons = visuals.ToDictionary(visual => visual.Node.Id, visual => visual.Button, StringComparer.Ordinal);

        // Layout uses immutable input arrays and plain coordinates. Only the dispatcher creates WPF controls.
        var extensive = nodes.Length > BackgroundLayoutThreshold;
        scene.IsHitTestVisible = !extensive;
        if (extensive)
        {
            var positions = await Task.Run(() => SentenceGraphLayout.Tree(nodes, data.Compact)).ConfigureAwait(false);
            _ = Dispatcher.InvokeAsync(() => Commit(positions), DispatcherPriority.Background);
        }
        else
            Commit(SentenceGraphLayout.Tree(nodes, data.Compact));

        void Commit(SentenceGraphLayoutResult positions)
        {
            if (request != revision)
                return;
            var initializeViewport = layout is null;
            layout = positions;
            elements.Clear();
            scene.Children.Clear();
            scene.IsHitTestVisible = true;
            scene.Width = positions.Size.Width;
            scene.Height = positions.Size.Height;
            lines.Width = positions.Size.Width;
            lines.Height = positions.Size.Height;
            lines.UpdateEdges(positions.Edges);
            scene.Children.Add(lines);
            foreach (var item in positions.Nodes)
                AddNode(item, buttons[item.Node.Id]);
            SetNotice(positions, omitted);
            ApplySelection();
            if (initializeViewport && positions.Nodes.Count > 0)
            {
                if (savedViewport is { } saved)
                {
                    awaitingFirstFit = false;
                    ChangeViewport(saved);
                }
                else
                    awaitingFirstFit = true;
            }
            if (positions.Nodes.Count > 0)
                QueueFirstFit();
        }
    }

    private (SentenceGraphNode Node, Button Button) CreateNode(SyntaxNode node, bool expanded,
        bool compact, string text, string source, IReadOnlyList<SentenceCardMark> marks, int number, double fontScale)
    {
        if (node.IsJunction)
            return (new SentenceGraphNode(node.Id, "", "", 12, 12, node.ParentId, IsJunction: true), new Button
            {
                MinHeight = 0, Padding = new Thickness(0), Margin = new Thickness(0), IsHitTestVisible = false, Focusable = false
            });
        var label = string.IsNullOrWhiteSpace(node.Label) ? Localizer.Text($"Studio.Node.{node.NodeType}") : node.Label;
        var hasChildren = node.ChildIds.Count > 0;
        var maximumWidth = compact ? 192 : Math.Clamp(224 + (text.Length - 250) * 0.28, 224, 510);
        var width = Math.Clamp(58 + TextUnits(text) * 5.5, compact ? 108 : 128, maximumWidth) * fontScale;
        var titleSize = (compact ? 10 : 11) * fontScale;
        var panel = new StackPanel();
        var title = new TextBlock { Text = label, FontSize = titleSize,
            FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        if (number > 0) SentenceCardNumbers.SetText(title, label, [new(0, number)]);
        panel.Children.Add(title);
        if (!string.IsNullOrWhiteSpace(node.Summary))
        {
            var summary = new TextBlock { Text = node.Summary, TextWrapping = TextWrapping.Wrap,
                FontSize = titleSize, Margin = new Thickness(0, 2, 0, 3) };
            summary.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            panel.Children.Add(summary);
        }
        var body = new TextBlock
        {
            FontSize = (compact ? 13 : 14) * fontScale,
            LineHeight = (compact ? 17 : 19) * fontScale,
            TextWrapping = TextWrapping.Wrap
        };
        SentenceCardNumbers.SetText(body, text, marks);
        panel.Children.Add(body);
        var button = new Button
        {
            Content = panel, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            FontFamily = FontFamily, Language = Language,
            Width = width, Padding = new Thickness(9, 5, hasChildren ? 32 : 9, 5), Margin = new Thickness(0),
            Cursor = Cursors.Hand
        };
        var hover = node.Translation;
        if (string.IsNullOrWhiteSpace(hover) && !source.AsSpan(node.StartOffset, node.Length).SequenceEqual(text))
            hover = SentenceStructureExcerpts.FullText(source, node);
        if (!string.IsNullOrWhiteSpace(hover))
        {
            button.ToolTip = new TextBlock { Text = hover, FontSize = 14 * fontScale, MaxWidth = 420, TextWrapping = TextWrapping.Wrap };
            ToolTipService.SetInitialShowDelay(button, 350);
            AutomationProperties.SetHelpText(button, hover);
        }
        // Measure the card at its final width so long clauses keep every wrapped line.
        button.Measure(new Size(width, double.PositiveInfinity));
        var height = Math.Ceiling(button.DesiredSize.Height) + 2;
        return (new SentenceGraphNode(node.Id, label, text, width, height, node.ParentId, hasChildren, !expanded), button);
    }

    private void AddNode(PlacedSentenceNode item, Button button)
    {
        var node = item.Node;
        AutomationProperties.SetName(button, $"{node.Label} · {node.Text}");
        button.Click += (_, _) => ItemSelected?.Invoke(node.Id);
        button.MouseDoubleClick += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left)
                return;
            ItemDoubleClicked?.Invoke(node.Id);
            e.Handled = true;
        };
        Position(button, item.Bounds);
        elements.Add(node.Id, (button, item));
        if (!node.HasChildren)
            return;

        var glyph = node.Collapsed ? "+" : "−";
        var tool = node.Collapsed ? GraphText("expand") : GraphText("collapse");
        var expansion = new Button
        {
            Content = glyph, ToolTip = tool, Padding = new Thickness(0), Margin = new Thickness(0),
            FontSize = 12, MinHeight = 0
        };
        AutomationProperties.SetName(expansion, $"{tool} · {node.Label}");
        expansion.Click += (_, _) => ExpansionRequested?.Invoke(node.Id);
        Position(expansion, new Rect(item.Bounds.Right - 27, item.Bounds.Top + 7, 20, 20));
    }

    private void Position(FrameworkElement element, Rect bounds)
    {
        element.Width = bounds.Width;
        element.Height = bounds.Height;
        Canvas.SetLeft(element, bounds.X);
        Canvas.SetTop(element, bounds.Y);
        scene.Children.Add(element);
    }

    private void ApplySelection()
    {
        var adjacent = new HashSet<string>(StringComparer.Ordinal);
        if (selectedId is not null && layout is { } current)
            foreach (var edge in current.Edges)
                if (edge.From == selectedId || edge.To == selectedId)
                    adjacent.Add(edge.From == selectedId ? edge.To : edge.From);
        foreach (var (id, item) in elements)
        {
            var junction = item.Node.Node.IsJunction;
            item.Button.SetResourceReference(Control.BackgroundProperty, junction ? "Accent" : id == selectedId ? "AccentSoft" : "CardSurface");
            item.Button.SetResourceReference(Control.BorderBrushProperty, junction || adjacent.Contains(id) || id == selectedId ? "Accent" : "Line");
        }
        lines.Highlight(selectedId);
    }

    private void SetNotice(SentenceGraphLayoutResult result, bool omitted)
    {
        notice.Text = result.Nodes.Count == 0
            ? GraphText("emptyTree")
            : omitted ? GraphText("limited") : "";
        notice.Visibility = notice.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        fit.IsEnabled = zoomIn.IsEnabled = zoomOut.IsEnabled = result.Nodes.Count > 0;
    }

    private static int TextUnits(string text) => text.Sum(character => character >= '\u2E80' ? 2 : 1);

    private static Button AddTool(Panel panel, string text, Action action)
    {
        var button = new Button { Content = text, MinHeight = 30, Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(0, 0, 4, 5) };
        button.Click += (_, _) => action();
        panel.Children.Add(button);
        return button;
    }

    private void RefreshLabels()
    {
        SetToolLabel(zoomOut, "zoomOut");
        SetToolLabel(zoomIn, "zoomIn");
        fit.Content = GraphText("fit");
        SetToolLabel(fit, "fit");
        viewport.ToolTip = GraphText("move");
    }

    private void SetToolLabel(Button button, string key)
    {
        button.ToolTip = GraphText(key);
        AutomationProperties.SetName(button, GraphText(key));
    }

    private void StartPan(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle &&
            (e.ChangedButton != MouseButton.Left || !ReferenceEquals(e.OriginalSource, scene)))
            return;
        if (!viewport.CaptureMouse())
            return;
        panButton = e.ChangedButton;
        panStart = e.GetPosition(viewport);
        offsetStart = new Point(viewport.HorizontalOffset, viewport.VerticalOffset);
        viewport.Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    private void MovePan(object sender, MouseEventArgs e)
    {
        if (panButton is null)
            return;
        var shift = e.GetPosition(viewport) - panStart;
        ScrollTo(offsetStart.X - shift.X, offsetStart.Y - shift.Y);
        e.Handled = true;
    }

    private nint OnWindowMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != MouseHorizontalWheel || !IsVisible || windowSource is null || viewport.ScrollableWidth <= 0)
            return 0;

        // Coordinates and the delta are signed. Precision touchpads can send fractions of a wheel notch.
        var coordinates = unchecked((int)lParam);
        var screenPoint = new Point(unchecked((short)coordinates), unchecked((short)(coordinates >> 16)));
        var local = viewport.PointFromScreen(screenPoint);
        if (!new Rect(0, 0, viewport.ViewportWidth, viewport.ViewportHeight).Contains(local))
            return 0;

        var delta = unchecked((short)((int)wParam >> 16));
        if (delta == 0)
            return 0;

        var current = queuedHorizontalOffset ?? viewport.HorizontalOffset;
        var next = Math.Clamp(current + delta / 120d * HorizontalWheelStep, 0, viewport.ScrollableWidth);
        if (queuedHorizontalOffset is null)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ApplyHorizontalWheel));
        queuedHorizontalOffset = next;
        handled = true;
        return 0;
    }

    private void ApplyHorizontalWheel()
    {
        var offset = queuedHorizontalOffset;
        queuedHorizontalOffset = null;
        if (offset is { } x && IsVisible && windowSource is not null)
            viewport.ScrollToHorizontalOffset(x);
    }

    private Point ViewportCenter() => new(viewport.ViewportWidth / 2, viewport.ViewportHeight / 2);

    private ViewportPosition CurrentViewport() => new(scale.ScaleX, viewport.HorizontalOffset, viewport.VerticalOffset);

    private void ZoomAt(double proposed, Point reference)
    {
        if (layout?.Nodes.Count is not > 0)
            return;
        var zoom = Math.Clamp(proposed, MinimumScale, MaximumScale);
        var multiplier = zoom / scale.ScaleX;
        ChangeViewport(new(zoom, (viewport.HorizontalOffset + reference.X) * multiplier - reference.X,
            (viewport.VerticalOffset + reference.Y) * multiplier - reference.Y));
    }

    private void Fit(bool auto)
    {
        if (layout?.Nodes.Count is not > 0 || viewport.ViewportWidth <= 0 || viewport.ViewportHeight <= 0)
            return;
        awaitingFirstFit = false;
        var fitScale = Math.Min(viewport.ViewportWidth / layout.Size.Width, viewport.ViewportHeight / layout.Size.Height);
        var zoom = Math.Clamp(fitScale, auto ? 0.55 : MinimumScale, 1);
        var position = auto ? SelectedViewport(zoom) : null;
        ChangeViewport(position ?? new(zoom, 0, 0));
    }

    private void QueueFirstFit()
    {
        if (awaitingFirstFit)
            AfterLayout(() =>
            {
                if (awaitingFirstFit)
                    Fit(auto: true);
            });
    }

    private void ChangeViewport(ViewportPosition position)
    {
        scale.ScaleX = scale.ScaleY = position.Scale;
        UpdateZoomLabel();
        AfterLayout(() => ScrollTo(position.X, position.Y));
    }

    private void UpdateZoomLabel() => zoomLabel.Text = scale.ScaleX.ToString("P0", Localizer.Culture);

    private void ScrollTo(double x, double y)
    {
        viewport.ScrollToHorizontalOffset(Math.Max(0, x));
        viewport.ScrollToVerticalOffset(Math.Max(0, y));
    }

    private void AfterLayout(Action action)
    {
        var version = revision;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (version == revision && IsVisible)
                action();
        }));
    }

    private static string GraphText(string key)
    {
        var phrases = key switch
        {
            "zoomOut" => ("缩小", "Zoom out", "Zoom arrière"),
            "zoomIn" => ("放大", "Zoom in", "Zoom avant"),
            "fit" => ("适应窗口", "Fit", "Ajuster"),
            "expand" => ("展开子结构", "Expand children", "Développer les enfants"),
            "collapse" => ("折叠子结构", "Collapse children", "Replier les enfants"),
            "move" => ("双指横滑或拖动空白处可平移。按 Ctrl 滚动可缩放。", "Swipe sideways with two fingers or drag the background to pan. Ctrl and wheel zoom.", "Balayez horizontalement avec deux doigts ou glissez le fond. Ctrl et molette pour zoomer."),
            "emptyTree" => ("展开句子层级以查看语法节点。", "Increase the detail level to view grammar nodes.", "Augmentez le niveau de détail pour afficher les nœuds."),
            "limited" => ("图中只显示部分结构。缩小聚焦范围可查看更多细节。", "Only part of the graph is shown. Narrow the focus to inspect more detail.", "Une partie du graphe est visible. Resserrez la portée pour voir plus de détails."),
            _ => (key, key, key)
        };
        return Localizer.Culture.TwoLetterISOLanguageName switch
        {
            "zh" => phrases.Item1,
            "fr" => phrases.Item3,
            _ => phrases.Item2
        };
    }
}
