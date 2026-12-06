using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Lector.App;

internal static partial class ReplyMarkdown
{
    private const int MaximumFormattedLength = 64_000;
    private const int MaximumFormulaLength = 1_500;
    private const int MaximumInlineDepth = 6;
    private static readonly FontFamily CodeFont = new("Consolas");

    [GeneratedRegex(@"^ {0,3}(?<level>#{1,6})[ \t]+(?<text>.+)$")]
    private static partial Regex HeadingPattern();

    [GeneratedRegex(@"^ {0,3}(?:(?<number>[0-9]{1,9})[.)]|[-+*])[ \t]+(?<text>.*)$")]
    private static partial Regex ListPattern();

    internal static FlowDocument Create(string text, double fontSize)
    {
        var document = new FlowDocument
        {
            PagePadding = new Thickness(0),
            TextAlignment = TextAlignment.Left,
            FontSize = fontSize,
            LineHeight = fontSize * 1.5,
            IsHyphenationEnabled = false
        };
        document.SetResourceReference(FlowDocument.ForegroundProperty, "Ink");
        if (text.Length > MaximumFormattedLength)
        {
            document.Blocks.Add(new Paragraph(new Run(text)) { Margin = new Thickness(0) });
            return document;
        }

        var ink = Application.Current?.TryFindResource("Ink") as Brush ?? SystemColors.WindowTextBrush;
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        for (var line = 0; line < lines.Length;)
        {
            var value = lines[line];
            if (string.IsNullOrWhiteSpace(value))
            {
                line++;
                continue;
            }

            if (TryFence(value, out var fence, out var count))
                document.Blocks.Add(ReadCodeBlock(lines, ref line, fence, count));
            else if (TryDisplayFormula(lines, line, out var formula, out var consumed))
            {
                var visual = ReplyMath.TryCreate(formula, fontSize + 1, ink, display: true);
                document.Blocks.Add(visual is null
                    ? new Paragraph(new Run(string.Join("\n", lines, line, consumed))) { Margin = new Thickness(0, 0, 0, 9) }
                    : DisplayFormula(visual, formula));
                line += consumed;
            }
            else if (HeadingPattern().Match(value) is { Success: true } heading)
            {
                document.Blocks.Add(Header(heading.Groups["text"].Value.TrimEnd(' ', '#'), heading.Groups["level"].Length,
                    fontSize, ink, document.Blocks.Count > 0));
                line++;
            }
            else if (IsBoldHeading(value) && (line + 1 == lines.Length || string.IsNullOrWhiteSpace(lines[line + 1])))
            {
                var trimmed = value.Trim();
                document.Blocks.Add(Header(trimmed[2..^2], 3, fontSize, ink, document.Blocks.Count > 0));
                line++;
            }
            else if (TryReadTable(lines, ref line, fontSize, ink) is { } table)
                document.Blocks.Add(table);
            else if (ListPattern().Match(value) is { Success: true } bullet)
                document.Blocks.Add(ReadList(lines, ref line, bullet, fontSize, ink));
            else if (value.TrimStart().StartsWith('>'))
                document.Blocks.Add(ReadQuote(lines, ref line, fontSize, ink));
            else
            {
                var start = line++;
                while (line < lines.Length && !StartsBlock(lines[line]))
                    line++;
                document.Blocks.Add(Body(string.Join("\n", lines, start, line - start), fontSize, ink));
            }
        }

        return document;
    }

    private static bool StartsBlock(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.Length == 0 || trimmed.StartsWith('>') || StartsDisplayFormula(trimmed) ||
            TryFence(line, out _, out _) || HeadingPattern().IsMatch(line) || ListPattern().IsMatch(line) ||
            IsBoldHeading(trimmed);
    }

    private static bool IsBoldHeading(string line)
    {
        var trimmed = line.AsSpan().Trim();
        return trimmed.Length is >= 5 and <= 80 && trimmed.StartsWith("**", StringComparison.Ordinal)
            && trimmed.EndsWith("**", StringComparison.Ordinal) && !trimmed[2..^2].Contains("**", StringComparison.Ordinal);
    }

    private static Paragraph Header(string text, int level, double fontSize, Brush ink, bool hasPrevious)
    {
        var size = fontSize * (level == 1 ? 1.32 : level == 2 ? 1.22 : 1.12);
        var paragraph = Body(text, size, ink);
        paragraph.FontSize = size;
        paragraph.FontWeight = FontWeights.SemiBold;
        paragraph.LineHeight = size * 1.35;
        paragraph.Margin = new Thickness(0, hasPrevious ? 6 : 0, 0, 6);
        return paragraph;
    }

    private static Paragraph Body(string text, double fontSize, Brush ink)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 9) };
        AddInlines(paragraph.Inlines, text, fontSize, ink);
        return paragraph;
    }

    private static Paragraph ReadCodeBlock(string[] lines, ref int line, char fence, int count)
    {
        var start = ++line;
        while (line < lines.Length && !IsClosingFence(lines[line], fence, count))
            line++;

        var paragraph = new Paragraph(new Run(string.Join("\n", lines, start, line - start)))
        {
            FontFamily = CodeFont,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 6, 9, 6),
            Margin = new Thickness(0, 1, 0, 10)
        };
        paragraph.SetResourceReference(Block.BorderBrushProperty, "Line");
        paragraph.SetResourceReference(TextElement.BackgroundProperty, "AccentSoft");
        if (line < lines.Length)
            line++;
        return paragraph;
    }

    private static bool TryFence(string line, out char fence, out int count)
    {
        var content = line.AsSpan().TrimStart();
        fence = content.IsEmpty ? '\0' : content[0];
        count = 0;
        if (line.Length - content.Length > 3 || fence is not ('`' or '~'))
            return false;
        while (count < content.Length && content[count] == fence)
            count++;
        return count >= 3;
    }

    private static bool IsClosingFence(string line, char fence, int count) =>
        TryFence(line, out var end, out var length) && end == fence && length >= count &&
        line.AsSpan().TrimStart()[length..].Trim().IsEmpty;

    private static List ReadList(string[] lines, ref int line, Match item, double fontSize, Brush ink)
    {
        var number = item.Groups["number"];
        var list = new List
        {
            MarkerStyle = number.Success ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
            StartIndex = number.Success ? Math.Max(1, int.Parse(number.Value, CultureInfo.InvariantCulture)) : 1,
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(fontSize * 1.6, 0, 0, 0)
        };
        while (item.Success && item.Groups["number"].Success == number.Success)
        {
            var paragraph = Body(item.Groups["text"].Value, fontSize, ink);
            paragraph.Margin = new Thickness(0, 0, 0, 3);
            list.ListItems.Add(new ListItem(paragraph));
            line++;
            if (line == lines.Length)
                break;
            item = ListPattern().Match(lines[line]);
        }
        return list;
    }

    private static Paragraph ReadQuote(string[] lines, ref int line, double fontSize, Brush ink)
    {
        var quote = new StringBuilder();
        while (line < lines.Length && lines[line].TrimStart() is { } value && value.StartsWith('>'))
        {
            if (quote.Length != 0)
                quote.Append('\n');
            quote.Append(value.AsSpan(1).TrimStart());
            line++;
        }

        var paragraph = Body(quote.ToString(), fontSize, ink);
        paragraph.BorderThickness = new Thickness(2, 0, 0, 0);
        paragraph.Padding = new Thickness(9, 1, 0, 1);
        paragraph.SetResourceReference(Block.BorderBrushProperty, "Line");
        paragraph.SetResourceReference(TextElement.ForegroundProperty, "Muted");
        return paragraph;
    }

    private static Table? TryReadTable(string[] lines, ref int line, double fontSize, Brush ink)
    {
        if (line + 1 >= lines.Length || !TrySplitTableRow(lines[line], out var headings) ||
            !TrySplitTableRow(lines[line + 1], out var separators) || separators.Length != headings.Length)
            return null;

        var alignments = new TextAlignment[separators.Length];
        for (var i = 0; i < separators.Length; i++)
        {
            var separator = separators[i].AsSpan().Trim();
            var dashes = separator.Trim(':');
            if (dashes.Length < 3 || dashes.ContainsAnyExcept('-') || separator.Length - dashes.Length > 2)
                return null;
            alignments[i] = separator[^1] != ':' ? TextAlignment.Left
                : separator[0] == ':' ? TextAlignment.Center : TextAlignment.Right;
        }

        var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 3, 0, 12), BorderThickness = new Thickness(1) };
        table.SetResourceReference(Block.BorderBrushProperty, "Line");
        var rows = new TableRowGroup();
        table.RowGroups.Add(rows);
        AddRow(headings, isHeader: true);
        line += 2;
        while (line < lines.Length && TrySplitTableRow(lines[line], out var cells) && cells.Length == headings.Length)
        {
            AddRow(cells, isHeader: false);
            line++;
        }
        return table;

        void AddRow(string[] cells, bool isHeader)
        {
            var row = new TableRow();
            if (isHeader)
                row.SetResourceReference(TextElement.BackgroundProperty, "AccentSoft");
            for (var i = 0; i < cells.Length; i++)
            {
                var paragraph = Body(cells[i].Trim(), fontSize, ink);
                paragraph.TextAlignment = alignments[i];
                paragraph.Margin = new Thickness(0);
                if (isHeader)
                    paragraph.FontWeight = FontWeights.SemiBold;
                var cell = new TableCell(paragraph) { Padding = new Thickness(7, 4, 7, 4), BorderThickness = new Thickness(0, 0, 0, 1) };
                cell.SetResourceReference(TableCell.BorderBrushProperty, "Line");
                row.Cells.Add(cell);
            }
            rows.Rows.Add(row);
        }
    }

    private static bool TrySplitTableRow(string line, out string[] cells)
    {
        cells = [];
        if (!line.Contains('|') || line.Contains(@"\|", StringComparison.Ordinal))
            return false;
        cells = line.Trim().Trim('|').Split('|');
        return cells.Length is >= 2 and <= 8;
    }

    private static BlockUIContainer DisplayFormula(FrameworkElement visual, string formula)
    {
        visual.HorizontalAlignment = HorizontalAlignment.Center;
        return new BlockUIContainer(new ScrollViewer
        {
            Content = visual,
            ToolTip = formula,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false
        })
        {
            Margin = new Thickness(0, 1, 0, 10),
            Padding = new Thickness(6, 5, 6, 5)
        };
    }

    private static bool StartsDisplayFormula(string text) =>
        text.StartsWith(@"\[", StringComparison.Ordinal) || text.StartsWith("$$", StringComparison.Ordinal);

    private static bool TryDisplayFormula(string[] lines, int first, out string formula, out int consumed)
    {
        var start = lines[first].TrimStart();
        formula = "";
        consumed = 0;
        if (!StartsDisplayFormula(start))
            return false;

        var close = start[0] == '$' ? "$$" : @"\]";
        var body = new StringBuilder();
        for (var i = first; i < lines.Length && body.Length < MaximumFormulaLength; i++)
        {
            var part = i == first ? start.AsSpan(2) : lines[i].AsSpan();
            var end = part.IndexOf(close, StringComparison.Ordinal);
            if (end < 0)
            {
                if (body.Length + part.Length >= MaximumFormulaLength)
                    return false;
                body.Append(part).Append('\n');
                continue;
            }

            if (!part[(end + 2)..].Trim().IsEmpty || body.Length + end > MaximumFormulaLength)
                return false;
            body.Append(part[..end]);
            formula = body.ToString().Trim();
            consumed = i - first + 1;
            return formula.Length != 0;
        }

        return false;
    }

    private static void AddInlines(InlineCollection inlines, string source, double fontSize, Brush ink, int depth = 0)
    {
        var start = 0;
        for (var index = 0; index < source.Length; index++)
        {
            var value = source[index];
            if (value == '\n')
            {
                AppendText(index);
                inlines.Add(new LineBreak());
                start = index + 1;
                continue;
            }
            if (value == '`' && (index == 0 || source[index - 1] != '`') && !IsEscaped(source, index) &&
                TryInlineCode(source, index, out var code, out var codeEnd))
            {
                AppendText(index);
                var run = new Run(code) { FontFamily = CodeFont };
                run.SetResourceReference(TextElement.BackgroundProperty, "AccentSoft");
                inlines.Add(run);
                start = codeEnd;
                index = start - 1;
                continue;
            }
            if (value is ('\\' or '$') && TryMath(source, index, out var math, out var mathEnd, out var display))
            {
                AppendText(index);
                var visual = ReplyMath.TryCreate(math, fontSize, ink, display);
                if (visual is null)
                    inlines.Add(new Run(source[index..mathEnd]));
                else
                {
                    visual.ToolTip = math;
                    inlines.Add(new InlineUIContainer(visual) { BaselineAlignment = BaselineAlignment.Center });
                }
                start = mathEnd;
                index = start - 1;
                continue;
            }
            if (value is ('*' or '_' or '~') && depth < MaximumInlineDepth &&
                TryEmphasis(source, index, out var emphasis, out var emphasisEnd, out var width))
            {
                AppendText(index);
                Span span = value == '~'
                    ? new Span { TextDecorations = TextDecorations.Strikethrough }
                    : width == 2 ? new Bold() : new Italic();
                AddInlines(span.Inlines, emphasis, fontSize, ink, depth + 1);
                inlines.Add(span);
                start = emphasisEnd;
                index = start - 1;
            }
        }
        AppendText(source.Length);

        void AppendText(int end)
        {
            if (start < end)
                inlines.Add(new Run(source[start..end]));
        }
    }

    private static bool TryInlineCode(string source, int start, out string code, out int end)
    {
        var index = start + 1;
        while (index < source.Length && source[index] == '`')
            index++;
        var delimiter = source[start..index];
        var close = source.IndexOf(delimiter, index, StringComparison.Ordinal);
        end = close + delimiter.Length;
        code = close > index ? source[index..close] : "";
        return code.Length > 0 && !code.Contains('\n');
    }

    private static bool TryMath(string source, int start, out string math, out int end, out bool display)
    {
        math = "";
        end = 0;
        var remaining = source.AsSpan(start);
        var dollar = remaining[0] == '$';
        display = StartsDisplayFormula(source[start..Math.Min(source.Length, start + 2)]);
        if (IsEscaped(source, start) || (!dollar && !display && !remaining.StartsWith(@"\(", StringComparison.Ordinal)))
            return false;

        var openingLength = dollar && !display ? 1 : 2;
        if (remaining.Length <= openingLength || (openingLength == 1 &&
            (char.IsWhiteSpace(remaining[1]) || (start > 0 && source[start - 1] == '$'))))
            return false;

        var closing = dollar ? display ? "$$" : "$" : display ? @"\]" : @"\)";
        var contentAt = start + openingLength;
        var length = Math.Min(source.Length - contentAt, MaximumFormulaLength + closing.Length);
        var content = source.AsSpan(contentAt, length);
        if (!display && content.IndexOf('\n') is var newline and >= 0)
            content = content[..newline];

        for (var offset = 0; offset < content.Length;)
        {
            var position = content[offset..].IndexOf(closing, StringComparison.Ordinal);
            if (position < 0)
                break;
            position += offset;
            offset = position + closing.Length;
            if (position == 0 || IsEscaped(source, contentAt + position))
                continue;
            end = contentAt + offset;
            if (openingLength == 1 && (char.IsWhiteSpace(content[position - 1]) ||
                content[position - 1] == '$' || (end < source.Length && (source[end] == '$' || char.IsDigit(source[end])))))
                continue;
            math = content[..position].Trim().ToString();
            return math.Length > 0;
        }
        return false;
    }

    private static bool TryEmphasis(string source, int start, out string text, out int end, out int width)
    {
        text = "";
        end = 0;
        var marker = source[start];
        width = start + 1 < source.Length && source[start + 1] == marker ? 2 : 1;
        if (IsEscaped(source, start) || (marker == '~' && width == 1) ||
            (start > 0 && (source[start - 1] == marker || marker == '_' && char.IsLetterOrDigit(source[start - 1]))))
            return false;
        var body = start + width;
        if (body == source.Length || char.IsWhiteSpace(source[body]) || source[body] == marker)
            return false;
        var delimiter = source.AsSpan(start, width);
        var limit = Math.Min(source.Length, body + 6000);
        for (var close = body + 1; close + width <= limit && source[close] != '\n'; close++)
        {
            if (source[close] != marker || !source.AsSpan(close, width).SequenceEqual(delimiter) ||
                source[close - 1] == marker || char.IsWhiteSpace(source[close - 1]) || IsEscaped(source, close))
                continue;
            end = close + width;
            if (end < source.Length && (source[end] == marker || marker == '_' && char.IsLetterOrDigit(source[end])))
                continue;
            text = source[body..close];
            return true;
        }
        return false;
    }

    private static bool IsEscaped(string source, int index)
    {
        var count = 0;
        while (index > 0 && source[--index] == '\\')
            count++;
        return (count & 1) != 0;
    }
}
