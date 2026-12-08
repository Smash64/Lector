using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Lector.Core.SentenceStudio;

namespace Lector.App.SentenceStudio;

internal static partial class SentenceStructureExcerpts
{
    private const int MinimumRetainedLettersOrDigits = 12;
    private const int MaximumExpandedLength = 210;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^(?:(?:et|ou|mais)\s+)?(?:(?:jusqu['’]à ce que|tandis que|comme si|parce que|bien que|dès que|où|qui|que|dont|lorsque|puisque|quand|si|et|ou|mais|where|which|while|because|who)(?![\p{L}\p{M}\p{N}])|qu['’])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OpeningConnective();

    [GeneratedRegex(@"(?<=\s)(?:qui\b|que\b|qu['’]|où\b|dont\b|which\b|who\b|whose\b)|[;；:：]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClauseBoundary();

    internal static IReadOnlyDictionary<string, string> CreateVisible(string source, IReadOnlyList<SyntaxNode> nodes)
    {
        var children = nodes.ToLookup(node => node.ParentId, StringComparer.Ordinal);
        var excerpts = new Dictionary<string, string>(nodes.Count, StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            excerpts.Add(node.Id, node.IsModifierGroup && node.Head is { Length: > 0 } group ? group :
                children.Contains(node.Id) ? Excerpt(node, children[node.Id], source) : FullText(source, node));
        }
        return excerpts;
    }

    internal static string FullText(string source, SyntaxNode node) =>
        source.AsSpan(node.StartOffset, node.Length).SequenceEqual(node.Text) ? node.Text : source.Substring(node.StartOffset, node.Length);

    private static bool HasSubstantialText(SyntaxNode node) => node.Length >=
        (node.NodeType is SyntaxNodeType.MainClause or SyntaxNodeType.SubordinateClause or SyntaxNodeType.CoordinateClause ? 24 : 40);

    private static string Excerpt(SyntaxNode parent, IEnumerable<SyntaxNode> children, string source)
    {
        // New analyses carry the verified reading spine; offsets still cover the entire clause.
        if (parent.Head is { Length: > 0 and <= MaximumExpandedLength } head &&
            head[^1] is not ('\'' or '’') && !(head.Length <= 12 && OpeningConnective().Match(head) is
                { Success: true } onlyConnective && onlyConnective.Length == head.Length))
            return head;

        var branches = children.Where(child => parent.Span.Contains(child.Span)).ToArray();
        var coordinated = branches.Count(IsCoordinate) > 1;
        var ranges = branches.Where(child => HasSubstantialText(child) || coordinated && IsCoordinate(child))
            .Select(child => (child.Span, Series: coordinated && IsCoordinate(child)))
            .OrderBy(range => range.Span.StartOffset).ToArray();
        if (ranges.Length == 0)
        {
            var full = FullText(source, parent);
            return full.Length <= MaximumExpandedLength ? full : ReadingLead(full);
        }

        var text = new StringBuilder();
        var cursor = parent.StartOffset;
        for (var i = 0; i < ranges.Length; i++)
        {
            var (range, series) = ranges[i];
            var end = range.EndOffset;
            while (i + 1 < ranges.Length)
            {
                var (next, nextSeries) = ranges[i + 1];
                if (next.StartOffset >= end && !(series && nextSeries && IsSeriesSeparator(source.AsSpan(end, next.StartOffset - end))))
                    break;
                end = Math.Max(end, next.EndOffset);
                series &= nextSeries;
                i++;
            }

            text.Append(source.AsSpan(cursor, range.StartOffset - cursor));
            var branch = source.AsSpan(range.StartOffset, range.Length).TrimStart();
            foreach (var connective in OpeningConnective().EnumerateMatches(branch))
            {
                var lead = branch[..connective.Length];
                text.Append(lead);
                if (lead[^1] is not ('\'' or '’'))
                    text.Append(' ');
            }
            text.Append('…');
            cursor = end;
        }
        text.Append(source.AsSpan(cursor, parent.Span.EndOffset - cursor));
        var excerpt = Normalize(text.ToString());
        if (HasEnoughText(excerpt))
            return excerpt.Length <= MaximumExpandedLength ? excerpt : ReadingLead(excerpt);

        // Legacy analyses can stack multiple nodes over exactly the same source range.
        // Recover a useful source phrase when the children cover the parent's entire text.
        return ReadingLead(FullText(source, parent));
    }

    private static bool HasEnoughText(ReadOnlySpan<char> text)
    {
        var retained = 0;
        foreach (var rune in text.EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune) && ++retained >= MinimumRetainedLettersOrDigits)
                return true;
        return false;
    }

    private static string ReadingLead(string text)
    {
        var line = Normalize(text);
        // With a dash-delimited insertion near the start, bring the governing verb back into view.
        var opening = line.IndexOfAny(['–', '—']);
        if (opening is > 0 and < 95 && char.IsWhiteSpace(line[opening - 1]))
        {
            var closing = line.IndexOf(line[opening], opening + 1);
            if (closing > opening + 1 && closing + 1 < line.Length && char.IsWhiteSpace(line[closing + 1]))
                line = line[..opening] + "…" + line[(closing + 1)..];
        }

        const int target = 95;
        foreach (var boundary in ClauseBoundary().EnumerateMatches(line))
        {
            if (boundary.Index > target)
                break;
            if (HasEnoughText(line.AsSpan(0, boundary.Index)))
                return Omitted(line, boundary.Index);
        }
        if (line.Length <= target)
            return line;

        var cut = line.LastIndexOf(' ', target);
        if (cut < target / 2)
        {
            // Scripts without spaces still end on a complete Unicode text element.
            var elements = StringInfo.GetTextElementEnumerator(line);
            while (elements.MoveNext() && elements.ElementIndex <= target)
                cut = elements.ElementIndex;
            if (cut <= 0)
                cut = StringInfo.GetNextTextElementLength(line);
        }
        return Omitted(line, cut);
    }

    private static string Omitted(string text, int end) => text[..end].TrimEnd(' ', ',', '…') + " …";

    private static bool IsCoordinate(SyntaxNode node) => node.NodeType == SyntaxNodeType.CoordinateClause;

    private static bool IsSeriesSeparator(ReadOnlySpan<char> text)
    {
        text = text.Trim().Trim(',').Trim();
        return text.IsEmpty || text.Equals("et", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("and", StringComparison.OrdinalIgnoreCase) || text is "及" or "和";
    }

    private static string Normalize(string text) => Whitespace().Replace(text.Trim(), " ");
}
