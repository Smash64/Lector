using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using WpfMath.Parsers;
using WpfMath.Rendering;
using XamlMath;
using XamlMath.Exceptions;

namespace Lector.App;

internal static class ReplyMath
{
    private const int MaximumFormulaLength = 2048;
    private const int CacheCapacity = 192;
    private static readonly Regex FractionAliases = new(@"(?<!\\)\\[dt]frac(?!\p{L})", RegexOptions.CultureInvariant);
    private static readonly object renderGate = new();
    private static readonly Dictionary<CacheKey, DrawingImage?> drawings = [];
    private static readonly Queue<CacheKey> insertionOrder = [];

    private readonly record struct CacheKey(string Text, double FontSize, bool Display, Color Color);

    private static readonly Lazy<Task> warmUp = new(() =>
        Task.Run(() => Render(@"\frac{x^2}{\sqrt{2}}", 16, Brushes.Black, display: true)));

    internal static void WarmUp() => _ = warmUp.Value;

    // Called on the chat's WPF dispatcher. Each image uses the shared, immutable vector drawing.
    internal static FrameworkElement? TryCreate(string latex, double fontSize, Brush color, bool display)
    {
        latex = latex.Trim();
        if (latex.Length == 0 || latex.Length > MaximumFormulaLength)
            return null;

        DrawingImage? drawing;
        if (color is SolidColorBrush { Opacity: 1 } solid)
        {
            var key = new CacheKey(latex, fontSize, display, solid.Color);
            if (!drawings.TryGetValue(key, out drawing))
            {
                drawing = Render(latex, fontSize, color, display);
                if (drawings.Count == CacheCapacity)
                    drawings.Remove(insertionOrder.Dequeue());
                drawings.Add(key, drawing);
                insertionOrder.Enqueue(key);
            }
        }
        else
            drawing = Render(latex, fontSize, color, display);

        if (drawing is null)
            return null;

        var image = new Image
        {
            Source = drawing,
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly
        };
        AutomationProperties.SetName(image, latex);
        return image;
    }

    private static DrawingImage? Render(string latex, double fontSize, Brush color, bool display)
    {
        lock (renderGate)
        {
            try
            {
                // WPF-Math supports both grouped and single-token arguments for \frac.
                var formula = WpfTeXFormulaParser.Instance.Parse(FractionAliases.Replace(latex, @"\frac"));
                var environment = WpfTeXEnvironment.Create(
                    display ? TexStyle.Display : TexStyle.Text, fontSize, foreground: color.CloneCurrentValue());
                var vectors = new DrawingGroup();
                using (var canvas = vectors.Open())
                    formula.RenderTo(canvas, environment, fontSize);

                var bounds = vectors.Bounds;
                if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
                    return null;

                var image = new DrawingImage(vectors);
                image.Freeze();
                return image;
            }
            catch (Exception error) when (error is TexException or ArgumentException or InvalidOperationException
                or NotSupportedException or IndexOutOfRangeException or KeyNotFoundException or FormatException)
            {
                return null;
            }
        }
    }
}
