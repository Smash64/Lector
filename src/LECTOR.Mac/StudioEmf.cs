using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Lector.App;

// Records the same vector shapes and UTF-16 text used by the Windows exporter.
internal static class StudioEmf
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
    private const int Units = 64;

    internal static byte[] Create(byte[] source)
    {
        using var input = new MemoryStream(source, writable: false);
        var root = XDocument.Load(input).Root ?? throw new InvalidDataException("The SVG is empty.");
        var view = Numbers(root.Attribute("viewBox")?.Value ?? "");
        if (root.Name != Svg + "svg" || view.Length != 4 || view[2] <= 0 || view[3] <= 0)
            throw new InvalidDataException("The SVG has no drawable bounds.");
        using var stream = new MemoryStream();
        using var output = new BinaryWriter(stream, Encoding.Unicode, leaveOpen: true);
        output.Write(new byte[108]);
        var count = 1;
        var handle = 0u;
        var pens = new Dictionary<(int Width, uint Color), uint>();
        var brushes = new Dictionary<uint, uint>();
        var fonts = new Dictionary<(int Size, int Weight, string Face), uint>();
        Record(18, writer => writer.Write(1));
        Record(22, writer => writer.Write(24));
        Record(35, writer =>
        {
            writer.Write(1f / Units); writer.Write(0f); writer.Write(0f);
            writer.Write(1f / Units); writer.Write(0f); writer.Write(0f);
        });
        foreach (var element in root.Descendants())
        {
            if (element.Name == Svg + "path")
            {
                var points = Numbers(element.Attribute("d")?.Value ?? "");
                if (points.Length != 8) throw new InvalidDataException("The diagram contains an unsupported path.");
                Stroke(element);
                Record(2, writer =>
                {
                    writer.Write((int)Math.Floor(points.Where((_, index) => index % 2 == 0).Min() - view[0]));
                    writer.Write((int)Math.Floor(points.Where((_, index) => index % 2 != 0).Min() - view[1]));
                    writer.Write((int)Math.Ceiling(points.Where((_, index) => index % 2 == 0).Max() - view[0]));
                    writer.Write((int)Math.Ceiling(points.Where((_, index) => index % 2 != 0).Max() - view[1]));
                    writer.Write(4);
                    for (var index = 0; index < 8; index += 2) { writer.Write(X(points[index])); writer.Write(Y(points[index + 1])); }
                });
            }
            else if (element.Name == Svg + "rect")
            {
                Stroke(element);
                Fill(element);
                Record(44, writer =>
                {
                    var x = Number(element, "x"); var y = Number(element, "y");
                    Bounds(writer, x, y, x + Number(element, "width"), y + Number(element, "height"));
                    writer.Write(Unit(Number(element, "rx") * 2)); writer.Write(Unit(Number(element, "rx") * 2));
                });
            }
            else if (element.Name == Svg + "text")
            {
                var size = Unit(Number(element, "font-size"));
                var weight = (int)Number(element, "font-weight", 400);
                foreach (var span in element.Elements(Svg + "tspan"))
                {
                    var text = span.Value;
                    if (text.Length == 0) continue;
                    var face = text.Any(character => character is >= '\u3400' and <= '\u9FFF') ? "Microsoft YaHei UI" :
                        text.Any(character => character is >= '\u3040' and <= '\u30FF') ? "Yu Gothic UI" : "Arial";
                    if (!fonts.TryGetValue((size, weight, face), out var font))
                    {
                        font = ++handle;
                        fonts.Add((size, weight, face), font);
                        Record(82, writer =>
                        {
                            writer.Write(font);
                            writer.Write(-size); writer.Write(0); writer.Write(0); writer.Write(0); writer.Write(weight);
                            writer.Write(new byte[] { 0, 0, 0, 1, 0, 0, 0, 0 });
                            var name = new byte[64];
                            Encoding.Unicode.GetBytes(face.AsSpan(0, Math.Min(face.Length, 31)), name);
                            writer.Write(name);
                            writer.Write(new byte[228]);
                        });
                    }
                    Select(font);
                    Record(24, writer => writer.Write(Color(span.Attribute("fill") is null ? element : span, "fill")));
                    Record(84, writer =>
                    {
                        writer.Write(0); writer.Write(0); writer.Write((int)Math.Ceiling(view[2])); writer.Write((int)Math.Ceiling(view[3]));
                        writer.Write(2); writer.Write(1f); writer.Write(1f);
                        writer.Write(X(Number(span, "x"))); writer.Write(Y(Number(span, "y")));
                        writer.Write(text.Length); writer.Write(76); writer.Write(0);
                        writer.Write(new byte[16]); writer.Write(0);
                        writer.Write(Encoding.Unicode.GetBytes(text));
                    });
                }
            }
        }
        foreach (var item in pens.Values.Concat(brushes.Values).Concat(fonts.Values)) Record(40, writer => writer.Write(item));
        Record(14, writer => { writer.Write(0); writer.Write(0); writer.Write(20); });
        var length = checked((int)stream.Length);
        stream.Position = 0;
        output.Write(1); output.Write(108);
        output.Write(0); output.Write(0); output.Write((int)Math.Ceiling(view[2])); output.Write((int)Math.Ceiling(view[3]));
        output.Write(0); output.Write(0); output.Write((int)Math.Ceiling(view[2] * 2540 / 96)); output.Write((int)Math.Ceiling(view[3] * 2540 / 96));
        output.Write(0x464D4520); output.Write(0x10000); output.Write(length); output.Write(count);
        output.Write(checked((ushort)(handle + 1))); output.Write((ushort)0);
        output.Write(0); output.Write(0); output.Write(0);
        output.Write(1920); output.Write(1080); output.Write(508); output.Write(286);
        output.Write(0); output.Write(0); output.Write(0); output.Write(508000); output.Write(286000);
        return stream.ToArray();

        void Record(int type, Action<BinaryWriter> write)
        {
            var start = stream.Position;
            output.Write(type); output.Write(0);
            write(output);
            while ((stream.Position - start) % 4 != 0) output.Write((byte)0);
            var end = stream.Position;
            stream.Position = start + 4;
            output.Write(checked((int)(end - start)));
            stream.Position = end;
            count++;
        }
        void Select(uint item) => Record(37, writer => writer.Write(item));
        void Stroke(XElement element)
        {
            var key = (Unit(Number(element, "stroke-width", 1)), Color(element, "stroke"));
            if (!pens.TryGetValue(key, out var pen))
            {
                pen = ++handle;
                pens.Add(key, pen);
                Record(38, writer => { writer.Write(pen); writer.Write(0); writer.Write(key.Item1); writer.Write(0); writer.Write(key.Item2); });
            }
            Select(pen);
        }
        void Fill(XElement element)
        {
            if (element.Attribute("fill")?.Value is null or "none") { Select(0x80000005); return; }
            var color = Color(element, "fill");
            if (!brushes.TryGetValue(color, out var brush))
            {
                brush = ++handle;
                brushes.Add(color, brush);
                Record(39, writer => { writer.Write(brush); writer.Write(0); writer.Write(color); writer.Write(0); });
            }
            Select(brush);
        }
        void Bounds(BinaryWriter writer, double x, double y, double right, double bottom)
        {
            writer.Write(X(x)); writer.Write(Y(y)); writer.Write(X(right)); writer.Write(Y(bottom));
        }
        int X(double value) => Unit(value - view[0]);
        int Y(double value) => Unit(value - view[1]);
    }

    private static int Unit(double value) => checked((int)Math.Round(value * Units));
    private static double Number(XElement element, string name, double fallback = 0) =>
        double.TryParse(element.Attribute(name)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : fallback;
    private static double[] Numbers(string value) => Regex.Matches(value, @"[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?")
        .Select(match => double.Parse(match.Value, CultureInfo.InvariantCulture)).ToArray();
    private static uint Color(XElement element, string attribute)
    {
        var hex = element.Attribute(attribute)?.Value.TrimStart('#') ?? "000000";
        if (hex.Length != 6 || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)) return 0;
        return ((value & 255) << 16) | (value & 0xFF00) | ((value >> 16) & 255);
    }
}
