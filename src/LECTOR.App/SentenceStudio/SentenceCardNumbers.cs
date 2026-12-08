using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Lector.Core.SentenceStudio;

namespace Lector.App.SentenceStudio;

internal readonly record struct SentenceCardMark(int Offset, int Number, int Remove = 0)
{
    public string Text => $" [{Number.ToString(CultureInfo.InvariantCulture)}] ";
}

internal sealed record SentenceCardBody(string Text, IReadOnlyList<SentenceCardMark> Marks);

public static class SentenceCardNumbers
{
    public static readonly DependencyProperty BodyProperty = DependencyProperty.RegisterAttached("Body",
        typeof(object), typeof(SentenceCardNumbers),
        new PropertyMetadata(null, (sender, change) =>
        {
            if (sender is TextBlock text && change.NewValue is SentenceCardBody body)
                SetText(text, body.Text, body.Marks);
        }));

    public static void SetBody(DependencyObject element, object value) => element.SetValue(BodyProperty, value);
    public static object GetBody(DependencyObject element) => element.GetValue(BodyProperty);

    internal static Dictionary<string, int> ChildNumbers(IReadOnlyList<SyntaxNode> nodes)
    {
        var junctions = nodes.Where(node => node.IsJunction).Select(node => node.Id).ToHashSet(StringComparer.Ordinal);
        return nodes.Where(node => node.ParentId is not null && !junctions.Contains(node.ParentId))
            .OrderBy(node => node.StartOffset).ThenByDescending(node => node.Length).GroupBy(node => node.ParentId)
            .SelectMany(siblings => siblings.Select((node, index) => (node.Id, Number: index + 1)))
            .ToDictionary(item => item.Id, item => item.Number, StringComparer.Ordinal);
    }

    internal static string Prefix(int number) => number > 0 ? $"[{number.ToString(CultureInfo.InvariantCulture)}] " : "";

    internal static IReadOnlyDictionary<string, SentenceCardMark[]> Locate(string source, IReadOnlyList<SyntaxNode> nodes,
        IReadOnlyDictionary<string, string> excerpts)
    {
        var ordered = nodes.OrderBy(node => node.StartOffset).ThenByDescending(node => node.Length);
        var children = ordered.ToLookup(node => node.ParentId, StringComparer.Ordinal);
        return nodes.Where(node => !node.IsJunction && children.Contains(node.Id)).ToDictionary(node => node.Id,
            node => LocateChildren(source, node, excerpts[node.Id], children[node.Id]), StringComparer.Ordinal);
    }

    internal static SentenceCardMark[] LocateChildren(string source, SyntaxNode node, string text, IEnumerable<SyntaxNode> children)
    {
        var quoteLocations = LocateQuotes(source, node, text);
        var marks = new List<SentenceCardMark>();
        var number = 0;
        foreach (var child in children)
        {
            number++;
            if (child.IsModifierGroup && child.Head is { } head &&
                LocateQuotes(source, child, head) is { Count: > 0 } group)
            {
                foreach (var (begin, length, _) in group)
                {
                    var offset = Offset(begin);
                    var remove = text.AsSpan(offset).StartsWith(source.AsSpan(begin, length), StringComparison.Ordinal) ? length : 0;
                    if (!marks.Contains(new SentenceCardMark(offset, number, remove)))
                        marks.Add(new(offset, number, remove));
                }
                continue;
            }
            var position = child.Span == node.Span ? text.Length : Offset(child.StartOffset);
            var groupLength = child.IsModifierGroup && text.AsSpan(position)
                .StartsWith(source.AsSpan(child.StartOffset, child.Length), StringComparison.Ordinal) ? child.Length : 0;
            marks.Add(new(position, number, groupLength));
        }
        return marks.ToArray();

        int Offset(int position)
        {
            var prior = 0;
            foreach (var (begin, length, offset) in quoteLocations)
            {
                if (position < begin)
                {
                    var ellipsis = text.AsSpan(prior, offset - prior).LastIndexOf('…');
                    return ellipsis < 0 ? offset : prior + ellipsis + 1;
                }
                if (position < begin + length)
                    return offset + position - begin;
                prior = offset + length;
            }
            return text.Length;
        }
    }

    private static List<(int Begin, int Length, int Offset)> LocateQuotes(string source, SyntaxNode node, string text)
    {
        var matches = new List<(int, int, int)>();
        var cursor = node.StartOffset;
        foreach (var range in text.AsSpan().Split('…'))
        {
            var (start, length) = range.GetOffsetAndLength(text.Length);
            var part = text.AsSpan(start, length);
            var fragment = part.Trim();
            if (fragment.IsEmpty) continue;
            var position = source.AsSpan(cursor, node.Span.EndOffset - cursor).IndexOf(fragment, StringComparison.Ordinal);
            if (position < 0) continue;
            var begin = cursor + position;
            matches.Add((begin, fragment.Length, start + part.Length - part.TrimStart().Length));
            cursor = begin + fragment.Length;
        }
        return matches;
    }

    internal static void SetText(TextBlock target, string text, IReadOnlyList<SentenceCardMark> marks)
    {
        if (marks.Count == 0)
        {
            target.Text = text;
            return;
        }
        target.Inlines.Clear();
        foreach (var (part, marker) in Parts(text, marks))
        {
            var run = new Run(part);
            if (marker)
            {
                run.SetResourceReference(TextElement.ForegroundProperty, "Accent");
                run.FontWeight = FontWeights.SemiBold;
            }
            target.Inlines.Add(run);
        }
    }

    internal static IEnumerable<(string Text, bool Marker)> Parts(string text, IReadOnlyList<SentenceCardMark> marks)
    {
        var start = 0;
        foreach (var mark in marks.OrderBy(mark => mark.Offset))
        {
            if (mark.Offset > start) yield return (text[start..mark.Offset], false);
            yield return (mark.Text, true);
            start = Math.Max(start, mark.Offset + mark.Remove);
        }
        if (start < text.Length) yield return (text[start..], false);
    }
}
