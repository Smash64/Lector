namespace Lector.Core.SentenceStudio;

public static class SentenceAnalysisBalance
{
    /// <summary>Repairs safe fragment boundaries in an already validated analysis and fills missing sentence ranges.</summary>
    public static SentenceAnalysis Prepare(SentenceAnalysis analysis)
    {
        var nodes = analysis.Nodes;
        if (analysis.Language is null || analysis.Language.Equals("fr", StringComparison.OrdinalIgnoreCase) ||
            analysis.Language.StartsWith("fr-", StringComparison.OrdinalIgnoreCase))
            nodes = JoinDetachedElisions(analysis);

        var segments = analysis.Segments;
        if (segments.Count == 0)
            segments = nodes.Where(node => node.ParentId is null && node.NodeType == SyntaxNodeType.Sentence)
                .Select(node => new SentenceSegment(node.Id, node.Span) { Text = node.Text }).ToArray();

        return ReferenceEquals(nodes, analysis.Nodes) && ReferenceEquals(segments, analysis.Segments)
            ? analysis
            : analysis with { Nodes = nodes, Segments = segments };
    }

    private static IReadOnlyList<SyntaxNode> JoinDetachedElisions(SentenceAnalysis analysis)
    {
        var source = analysis.OriginalText;
        var candidates = analysis.Nodes.Where(node => node is
            { ParentId: not null, ChildIds.Count: 0, Explanation: null, Translation: null } &&
            IsElisionPrefix(source.AsSpan(node.StartOffset, node.Length)) &&
            node.Span.EndOffset < source.Length && char.IsLetter(source[node.Span.EndOffset])).ToArray();
        if (candidates.Length == 0)
            return analysis.Nodes;

        var mayBeReferenced = analysis.Annotations.Select(item => item.TargetNodeId)
            .Concat(analysis.Tokens.Select(item => item.SyntaxNodeId)).ToHashSet(StringComparer.Ordinal);
        var siblings = analysis.Nodes.ToLookup(node => (node.ParentId, node.StartOffset));
        var removed = new HashSet<string>(StringComparer.Ordinal);
        var replacements = new Dictionary<string, SyntaxNode>(StringComparer.Ordinal);
        foreach (var fragment in candidates)
        {
            if (mayBeReferenced.Contains(fragment.Id))
                continue;

            // Only merge a unique, immediately adjacent sibling. Its parent already contains both spans.
            var following = siblings[(fragment.ParentId, fragment.Span.EndOffset)].Take(2).ToArray();
            if (following is not [var host] || host.NodeType == SyntaxNodeType.Sentence ||
                IsElisionPrefix(source.AsSpan(host.StartOffset, host.Length)) || replacements.ContainsKey(host.Id))
                continue;

            var span = new TextSpan(fragment.StartOffset, host.Span.EndOffset - fragment.StartOffset);
            replacements.Add(host.Id, host with { Span = span, Text = source.Substring(span.StartOffset, span.Length) });
            removed.Add(fragment.Id);
        }
        if (removed.Count == 0)
            return analysis.Nodes;

        return analysis.Nodes.Where(node => !removed.Contains(node.Id)).Select(node =>
        {
            var current = replacements.GetValueOrDefault(node.Id, node);
            return current.ChildIds.Any(removed.Contains)
                ? current with { ChildIds = current.ChildIds.Where(id => !removed.Contains(id)).ToArray() }
                : current;
        }).ToArray();
    }

    private static bool IsElisionPrefix(ReadOnlySpan<char> text)
    {
        if (text.Length is not (2 or 3) || text[^1] is not ('\'' or '’'))
            return false;
        var prefix = text[..^1];
        return prefix.Length == 1 ? char.ToLowerInvariant(prefix[0]) is 'c' or 'd' or 'j' or 'l' or 'm' or 'n' or 's' or 't'
            : prefix.Equals("qu", StringComparison.OrdinalIgnoreCase);
    }
}
