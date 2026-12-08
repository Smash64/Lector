using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Xml;
using Lector.Core.SentenceStudio;

namespace Lector.App.SentenceStudio;

internal static class SentenceGraphSvg
{
    private const string Svg = "http://www.w3.org/2000/svg";
    private const string FontFamilies = "Segoe UI, Microsoft YaHei UI, Yu Gothic UI, Arial";
    private const string CardFill = "#F8FAFC";
    private const string Outline = "#64748B";
    private const string HeadingInk = "#334155";
    private const string BodyInk = "#0F172A";
    private const string AccentInk = "#397D68";
    private const double Padding = 10;
    private const double HeadingSize = 11;
    private const double BodySize = 14;
    private const double HeadingLine = 16;
    private const double BodyLine = 20;
    private const double TextGap = 3;
    private const double BlockWidth = 740;
    private const double BlockGap = 8;
    private const double Indentation = 15;

    private sealed record TextRows(IReadOnlyList<string> Headings, IReadOnlyList<string> Summary, IReadOnlyList<string> Body)
    {
        public double HeadingHeight => HeadingLine * (Headings.Count + Summary.Count);
        public double Gap => Headings.Count > 0 && Body.Count > 0 ? TextGap : 0;
        public double Height => HeadingHeight + BodyLine * Body.Count + Gap;
    }

    internal static byte[] RenderTree(string source, IReadOnlyList<SyntaxNode> nodes)
    {
        var rows = Prepare(source, nodes, blocks: false);
        return Render(SentenceGraphLayout.Tree(rows.Select(row => row.Node).ToArray(), compact: false), rows);
    }

    internal static byte[] RenderBlocks(string source, IReadOnlyList<SyntaxNode> nodes)
    {
        var rows = Prepare(source, nodes, blocks: true);
        var placed = new List<PlacedSentenceNode>(rows.Count);
        var top = 0d;
        foreach (var row in rows)
        {
            var box = new Rect(row.Indent, top, row.Node.Width, row.Node.Height);
            placed.Add(new(row.Node, box));
            top = box.Bottom + BlockGap;
        }
        return Render(new(new Size(BlockWidth, top - BlockGap), placed, []), rows);
    }

    private sealed record ExportRow(SentenceGraphNode Node, TextRows Text, double Indent,
        IReadOnlyList<(int Start, int End)> HeadingMarks, IReadOnlyList<(int Start, int End)> BodyMarks);

    private static IReadOnlyList<ExportRow> Prepare(string source, IReadOnlyList<SyntaxNode> nodes, bool blocks)
    {
        var excerpts = SentenceStructureExcerpts.CreateVisible(source, nodes);
        var marks = SentenceCardNumbers.Locate(source, nodes, excerpts);
        var numbers = SentenceCardNumbers.ChildNumbers(nodes);
        var family = new FontFamily(FontFamilies);
        var headingFont = new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var bodyFont = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var rows = new List<ExportRow>(nodes.Count);
        foreach (var node in nodes)
        {
            if (node.IsJunction)
            {
                rows.Add(new(new(node.Id, "", "", 12, 12, node.ParentId, IsJunction: true), new([], [], []), 10, [], []));
                continue;
            }
            var label = string.IsNullOrWhiteSpace(node.Label) ? Localizer.Text($"Studio.Node.{node.NodeType}") : node.Label;
            var excerpt = excerpts[node.Id];
            var indent = blocks ? Math.Min(node.Depth, 18) * Indentation : 0;
            var width = blocks ? BlockWidth - indent : Math.Clamp(150 + Math.Sqrt(excerpt.Length) * 10, 178, 320);
            var heading = Marked(label, numbers.TryGetValue(node.Id, out var number) ? [new(0, number)] : []);
            var body = Marked(excerpt, marks.GetValueOrDefault(node.Id) ?? []);
            var text = new TextRows(Wrap(heading.Text, headingFont, HeadingSize, width - 2 * Padding),
                string.IsNullOrWhiteSpace(node.Summary) ? [] : Wrap(node.Summary, bodyFont, HeadingSize, width - 2 * Padding),
                Wrap(body.Text, bodyFont, BodySize, width - 2 * Padding));
            var shape = new SentenceGraphNode(node.Id, label, excerpt, width, text.Height + 2 * Padding, node.ParentId);
            rows.Add(new(shape, text, indent, heading.Marks, body.Marks));
        }
        return rows;

        static (string Text, IReadOnlyList<(int Start, int End)> Marks) Marked(string text, IReadOnlyList<SentenceCardMark> marks)
        {
            if (marks.Count == 0) return (text, []);
            var value = new StringBuilder(text.Length);
            var positions = new List<(int, int)>();
            foreach (var (part, marker) in SentenceCardNumbers.Parts(text, marks))
            {
                var start = value.Length;
                value.Append(Clean(part));
                if (marker) positions.Add((start, value.Length));
            }
            return (value.ToString(), positions);
        }
    }

    private static byte[] Render(SentenceGraphLayoutResult layout, IReadOnlyList<ExportRow> rows)
    {
        var texts = rows.ToDictionary(row => row.Node.Id, StringComparer.Ordinal);
        var bounds = ContentsBounds(layout);
        using var output = new MemoryStream();
        // Keep XML formatting whitespace out of selectable text split across tspans.
        using (var svg = XmlWriter.Create(output, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
        {
            svg.WriteStartElement("svg", Svg);
            svg.WriteAttributeString("width", Number(bounds.Width));
            svg.WriteAttributeString("height", Number(bounds.Height));
            svg.WriteAttributeString("viewBox", $"{PointText(bounds.TopLeft)} {Number(bounds.Width)} {Number(bounds.Height)}");

            svg.WriteStartElement("g", Svg);
            svg.WriteAttributeString("fill", "none");
            svg.WriteAttributeString("stroke", Outline);
            svg.WriteAttributeString("stroke-width", "1.2");
            foreach (var edge in layout.Edges)
            {
                svg.WriteStartElement("path", Svg);
                svg.WriteAttributeString("d", $"M {PointText(edge.Start)} C {PointText(edge.First)} {PointText(edge.Second)} {PointText(edge.End)}");
                svg.WriteEndElement();
            }
            svg.WriteEndElement();

            svg.WriteStartElement("g", Svg);
            svg.WriteAttributeString("font-family", FontFamilies + ", sans-serif");
            foreach (var node in layout.Nodes)
                WriteNode(svg, node.Bounds, texts[node.Node.Id]);
            svg.WriteEndElement();
            svg.WriteEndElement();
        }
        return output.ToArray();
    }

    private static Rect ContentsBounds(SentenceGraphLayoutResult layout)
    {
        var bounds = Rect.Empty;
        foreach (var node in layout.Nodes)
            bounds.Union(node.Bounds);
        foreach (var edge in layout.Edges)
        {
            bounds.Union(edge.Start);
            bounds.Union(edge.First);
            bounds.Union(edge.Second);
            bounds.Union(edge.End);
        }
        bounds.Inflate(3, 3);
        return bounds;
    }

    private static void WriteNode(XmlWriter svg, Rect box, ExportRow row)
    {
        svg.WriteStartElement("g", Svg);
        svg.WriteStartElement("rect", Svg);
        svg.WriteAttributeString("x", Number(box.X));
        svg.WriteAttributeString("y", Number(box.Y));
        svg.WriteAttributeString("width", Number(box.Width));
        svg.WriteAttributeString("height", Number(box.Height));
        svg.WriteAttributeString("rx", row.Node.IsJunction ? "6" : "8");
        svg.WriteAttributeString("fill", row.Node.IsJunction ? AccentInk : CardFill);
        svg.WriteAttributeString("stroke", row.Node.IsJunction ? AccentInk : Outline);
        svg.WriteEndElement();

        var x = Number(box.Left + Padding);
        var y = box.Top + Padding;
        var rows = row.Text;
        WriteRows(rows.Headings, y + HeadingSize, HeadingLine, HeadingSize, HeadingInk, row.HeadingMarks, weight: "600");
        WriteRows(rows.Summary, y + rows.Headings.Count * HeadingLine + HeadingSize, HeadingLine, HeadingSize, HeadingInk);
        WriteRows(rows.Body, y + rows.HeadingHeight + rows.Gap + BodySize, BodyLine, BodySize, BodyInk, row.BodyMarks);
        svg.WriteEndElement();

        void WriteRows(IReadOnlyList<string> lines, double baseline, double lineHeight, double fontSize, string color,
            IReadOnlyList<(int Start, int End)>? marks = null, string? weight = null)
        {
            if (lines.Count == 0)
                return;
            svg.WriteStartElement("text", Svg);
            svg.WriteAttributeString("font-size", Number(fontSize));
            svg.WriteAttributeString("fill", color);
            if (weight is not null)
                svg.WriteAttributeString("font-weight", weight);
            svg.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
            var offset = 0;
            foreach (var line in lines)
            {
                var marked = marks?.Where(mark => mark.Start < offset + line.Length && mark.End > offset).ToArray() ?? [];
                if (marked.Length == 0)
                    Span(line, x);
                else
                {
                    var cursor = 0;
                    var font = new Typeface(new FontFamily(FontFamilies), FontStyles.Normal,
                        weight is null ? FontWeights.Normal : FontWeights.SemiBold, FontStretches.Normal);
                    foreach (var (start, end) in marked)
                    {
                        var from = Math.Max(0, start - offset);
                        var to = Math.Min(line.Length, end - offset);
                        if (from > cursor) Span(line[cursor..from], Position(cursor));
                        Span(line[from..to], Position(from), marker: true);
                        cursor = to;
                    }
                    if (cursor < line.Length) Span(line[cursor..], Position(cursor));

                    string Position(int index) => index == 0 ? x : Number(box.Left + Padding +
                        new FormattedText(line[..index], CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                            font, fontSize, Brushes.Black, 1).WidthIncludingTrailingWhitespace);
                }
                offset += line.Length;
                baseline += lineHeight;
            }
            svg.WriteEndElement();

            void Span(string text, string left, bool marker = false)
            {
                svg.WriteStartElement("tspan", Svg);
                svg.WriteAttributeString("x", left);
                svg.WriteAttributeString("y", Number(baseline));
                if (marker) svg.WriteAttributeString("fill", AccentInk);
                svg.WriteString(text);
                svg.WriteEndElement();
            }
        }
    }

    private static IReadOnlyList<string> Wrap(string source, Typeface font, double size, double width)
    {
        var text = Clean(source);
        var offsets = StringInfo.ParseCombiningCharacters(text);
        var lines = new List<string>();
        for (var start = 0; start < offsets.Length;)
        {
            var low = start + 1;
            var high = Math.Min(offsets.Length, start + 12);
            while (Fits(start, high))
            {
                low = high;
                if (high == offsets.Length)
                    break;
                high = Math.Min(offsets.Length, start + 2 * (high - start));
            }
            while (low < high)
            {
                var middle = (low + high + 1) / 2;
                if (Fits(start, middle))
                    low = middle;
                else
                    high = middle - 1;
            }

            var end = low;
            if (end < offsets.Length)
                for (var wordEnd = end; wordEnd > start + 1; wordEnd--)
                    if (char.IsWhiteSpace(text[offsets[wordEnd - 1]]))
                    {
                        end = wordEnd;
                        break;
                    }
            lines.Add(text[offsets[start]..Offset(end)]);
            start = end;
        }
        return lines;

        int Offset(int element) => element == offsets.Length ? text.Length : offsets[element];
        bool Fits(int start, int end) => new FormattedText(text[offsets[start]..Offset(end)], CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight, font, size, Brushes.Black, 1).WidthIncludingTrailingWhitespace <= width;
    }

    private static string Clean(string source)
    {
        var text = new StringBuilder(source.Length);
        foreach (var character in source.ReplaceLineEndings(" ").EnumerateRunes())
        {
            if (character.Value < 0x10000 && !XmlConvert.IsXmlChar((char)character.Value))
                text.Append('�');
            else
                text.Append(character.ToString());
        }
        return text.ToString();
    }

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string PointText(Point value) => $"{Number(value.X)} {Number(value.Y)}";
}
