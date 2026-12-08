using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace Lector.App.SentenceStudio;

internal static class SentenceStudioEmf
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
    private const int UnitsPerDip = 64;
    private const int Transparent = 1;
    private const int AdvancedGraphics = 2;
    private const int NullBrush = 5;
    private const uint AlignBaseline = 24;

    internal static byte[] Create(byte[] svg)
    {
        using var input = new MemoryStream(svg, writable: false);
        var root = XDocument.Load(input, LoadOptions.PreserveWhitespace).Root;
        if (root?.Name != Svg + "svg" || Numbers(root, "viewBox", 4) is not [var x, var y, > 0, > 0])
            throw new InvalidDataException("The sentence structure has no drawable SVG bounds.");

        // A null frame lets GDI crop the metafile to the recorded shapes and text.
        var context = CreateEnhMetaFile(0, 0, 0, 0);
        Require(context != 0);
        try
        {
            using (var drawing = new Recording(context, x, y))
                drawing.Draw(root);

            var metafile = CloseEnhMetaFile(context);
            context = 0;
            Require(metafile != 0);
            try
            {
                var size = GetEnhMetaFileBits(metafile, 0, null);
                Require(size > 0);
                var result = new byte[size];
                Require(GetEnhMetaFileBits(metafile, size, result) == size);
                return result;
            }
            finally { DeleteEnhMetaFile(metafile); }
        }
        finally
        {
            if (context != 0 && CloseEnhMetaFile(context) is var incomplete && incomplete != 0)
                DeleteEnhMetaFile(incomplete);
        }
    }

    private sealed class Recording(nint context, double left, double top) : IDisposable
    {
        private readonly Dictionary<(int Width, uint Color), nint> pens = [];
        private readonly Dictionary<uint, nint> brushes = [];
        private readonly Dictionary<(int Size, int Weight, string Face), nint> fonts = [];
        private int savedState;

        public void Draw(XElement root)
        {
            savedState = SaveDC(context);
            Require(savedState != 0);
            Require(SetGraphicsMode(context, AdvancedGraphics) != 0);
            // Subpixel input coordinates keep line widths and positions faithful at high zoom.
            const float scale = 1f / UnitsPerDip;
            Require(SetWorldTransform(context, new Transform(scale, 0, 0, scale, 0, 0)));
            Require(SetBkMode(context, Transparent) != 0);
            Require(SetTextAlign(context, AlignBaseline) != uint.MaxValue);
            Select(GetStockObject(NullBrush));

            foreach (var element in root.Descendants())
            {
                if (element.Name == Svg + "path")
                    DrawPath(element);
                else if (element.Name == Svg + "rect")
                    DrawRectangle(element);
                else if (element.Name == Svg + "text")
                    DrawText(element);
            }
        }

        private void DrawPath(XElement element)
        {
            var coordinates = Numbers(element, "d", 8);
            var points = new Point[4];
            for (var i = 0; i < points.Length; i++)
                points[i] = new Point(X(coordinates[i * 2]), Y(coordinates[i * 2 + 1]));
            Stroke(element);
            Require(PolyBezier(context, points, (uint)points.Length));
        }

        private void DrawRectangle(XElement element)
        {
            var x = Number(element, "x");
            var y = Number(element, "y");
            var width = Number(element, "width");
            var height = Number(element, "height");
            var diameter = 2 * Number(element, "rx", fallback: 0);
            Stroke(element);
            Fill(element);
            Require(RoundRect(context, X(x), Y(y), X(x + width), Y(y + height), Unit(diameter), Unit(diameter)));
        }

        private void DrawText(XElement element)
        {
            var size = Unit(Number(element, "font-size"));
            var weight = checked((int)Number(element, "font-weight", fallback: 400));
            var family = (Attribute(element, "font-family") ?? "Segoe UI").Split(',')[0].Trim();
            foreach (var line in element.Elements(Svg + "tspan"))
            {
                var value = line.Value;
                if (value.Length == 0)
                    continue;
                Require(SetTextColor(context, Color(line.Attribute("fill") is null ? element : line, "fill")) != uint.MaxValue);

                // These faces have native glyphs for the most common fallback scripts in Studio.
                var face = value.Any(character => character is >= '\u3040' and <= '\u30FF') ? "Yu Gothic UI" :
                    value.Any(character => character is >= '\u3400' and <= '\u9FFF') ? "Microsoft YaHei UI" : family;
                if (!fonts.TryGetValue((size, weight, face), out var font))
                {
                    const uint defaultCharset = 1;
                    font = CreateFont(-size, 0, 0, 0, weight, 0, 0, 0, defaultCharset, 0, 0, 0, 0, face);
                    Require(font != 0);
                    fonts.Add((size, weight, face), font);
                }
                Select(font);
                // No glyph-index flag: record the actual UTF-16 string in the metafile.
                Require(ExtTextOut(context, X(Number(line, "x")), Y(Number(line, "y")), 0, 0, value, (uint)value.Length, 0));
            }
        }

        private void Stroke(XElement element)
        {
            var width = Unit(Number(element, "stroke-width", fallback: 1));
            var color = Color(element, "stroke");
            if (!pens.TryGetValue((width, color), out var pen))
            {
                pen = CreatePen(0, width, color);
                Require(pen != 0);
                pens.Add((width, color), pen);
            }
            Select(pen);
        }

        private void Fill(XElement element)
        {
            if (Attribute(element, "fill") is null or "none")
            {
                Select(GetStockObject(NullBrush));
                return;
            }

            var color = Color(element, "fill");
            if (!brushes.TryGetValue(color, out var brush))
            {
                brush = CreateSolidBrush(color);
                Require(brush != 0);
                brushes.Add(color, brush);
            }
            Select(brush);
        }

        private void Select(nint handle)
        {
            Require(handle != 0);
            var previous = SelectObject(context, handle);
            Require(previous != 0 && previous != -1);
        }

        private int X(double value) => Unit(value - left);
        private int Y(double value) => Unit(value - top);

        public void Dispose()
        {
            if (savedState != 0)
                RestoreDC(context, savedState);
            foreach (var handle in pens.Values.Concat(brushes.Values).Concat(fonts.Values))
                DeleteObject(handle);
        }
    }

    private static int Unit(double value) => checked((int)Math.Round(value * UnitsPerDip));

    private static string? Attribute(XElement element, string name) =>
        element.AncestorsAndSelf().Select(ancestor => (string?)ancestor.Attribute(name)).FirstOrDefault(value => value is not null);

    private static double Number(XElement element, string name, double? fallback = null) =>
        Attribute(element, name) is { } value ? double.Parse(value, CultureInfo.InvariantCulture) :
        fallback ?? throw new InvalidDataException($"The SVG shape is missing {name}.");

    private static double[] Numbers(XElement element, string name, int count)
    {
        var words = ((string?)element.Attribute(name) ?? "").Split([' ', ',', 'M', 'C'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != count)
            throw new InvalidDataException($"The SVG shape has unexpected {name} coordinates.");
        return words.Select(word => double.Parse(word, CultureInfo.InvariantCulture)).ToArray();
    }

    private static uint Color(XElement element, string name)
    {
        var value = Attribute(element, name);
        if (value is not { Length: 7 } || value[0] != '#' ||
            !uint.TryParse(value.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            throw new InvalidDataException($"The SVG shape is missing a supported {name} color.");
        return ((rgb >> 16) & 255) | (rgb & 0xFF00) | ((rgb & 255) << 16);
    }

    private static void Require(bool succeeded)
    {
        if (!succeeded)
            throw new IOException("Windows could not create the enhanced metafile.");
    }

    [StructLayout(LayoutKind.Sequential)] private readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] private readonly record struct Transform(float M11, float M12, float M21, float M22, float Dx, float Dy);

    [DllImport("gdi32.dll", EntryPoint = "CreateEnhMetaFileW", ExactSpelling = true)]
    private static extern nint CreateEnhMetaFile(nint reference, nint path, nint bounds, nint description);
    [DllImport("gdi32.dll")] private static extern nint CloseEnhMetaFile(nint context);
    [DllImport("gdi32.dll")] private static extern bool DeleteEnhMetaFile(nint metafile);
    [DllImport("gdi32.dll")] private static extern uint GetEnhMetaFileBits(nint metafile, uint size, [Out] byte[]? data);
    [DllImport("gdi32.dll")] private static extern int SaveDC(nint context);
    [DllImport("gdi32.dll")] private static extern bool RestoreDC(nint context, int state);
    [DllImport("gdi32.dll")] private static extern int SetGraphicsMode(nint context, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetWorldTransform(nint context, in Transform transform);
    [DllImport("gdi32.dll")] private static extern nint GetStockObject(int index);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint context, nint handle);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(nint context, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextAlign(nint context, uint flags);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint context, uint color);
    [DllImport("gdi32.dll")] private static extern nint CreatePen(int style, int width, uint color);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern bool PolyBezier(nint context, [In] Point[] points, uint count);
    [DllImport("gdi32.dll")] private static extern bool RoundRect(nint context, int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll", EntryPoint = "CreateFontW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateFont(int height, int width, int escapement, int orientation, int weight, uint italic,
        uint underline, uint strikeOut, uint characterSet, uint outputPrecision, uint clipPrecision, uint quality, uint pitchAndFamily, string face);
    [DllImport("gdi32.dll", EntryPoint = "ExtTextOutW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool ExtTextOut(nint context, int x, int y, uint flags, nint rectangle, string text, uint length, nint advances);
}
