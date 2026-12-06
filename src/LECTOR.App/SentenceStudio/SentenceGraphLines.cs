using System.Windows;
using System.Windows.Media;

namespace Lector.App.SentenceStudio;

// One lightweight visual draws all links. Keyboard and automation operate on the real node buttons.
internal sealed class SentenceGraphLines : FrameworkElement
{
    private static readonly DependencyProperty LineBrushProperty = Color(nameof(LineBrush));
    private static readonly DependencyProperty HighlightBrushProperty = Color(nameof(HighlightBrush));
    private IReadOnlyList<(PlacedSentenceEdge Edge, Geometry Curve)> geometry = [];
    private string? selection;

    public SentenceGraphLines()
    {
        IsHitTestVisible = false;
        SetResourceReference(LineBrushProperty, "Muted");
        SetResourceReference(HighlightBrushProperty, "Accent");
    }

    public Brush LineBrush => (Brush)GetValue(LineBrushProperty);
    public Brush HighlightBrush => (Brush)GetValue(HighlightBrushProperty);

    internal void UpdateEdges(IReadOnlyList<PlacedSentenceEdge> edges)
    {
        geometry = edges.Select(edge => (edge, Curve(edge))).ToArray();
        InvalidateVisual();
    }

    internal void Highlight(string? id)
    {
        if (selection == id)
            return;
        selection = id;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var line = new Pen(LineBrush, 1);
        var highlighted = new Pen(HighlightBrush, 2.2);
        foreach (var (edge, curve) in geometry)
            dc.DrawGeometry(null, IsSelected(edge) ? highlighted : line, curve);
    }

    private bool IsSelected(PlacedSentenceEdge edge) =>
        selection is not null && (edge.From == selection || edge.To == selection);

    private static DependencyProperty Color(string property) => DependencyProperty.Register(property, typeof(Brush),
        typeof(SentenceGraphLines), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    private static Geometry Curve(PlacedSentenceEdge edge)
    {
        var path = new StreamGeometry();
        using (var draw = path.Open())
        {
            draw.BeginFigure(edge.Start, false, false);
            draw.BezierTo(edge.First, edge.Second, edge.End, true, false);
        }
        path.Freeze();
        return path;
    }
}
