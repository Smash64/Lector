using System.Text.RegularExpressions;

namespace Lector.Core.SentenceStudio;

public static partial class SentenceAnalysisBalance
{
    /// <summary>Consolidates small details in a validated analysis and fills missing sentence ranges.</summary>
    public static SentenceAnalysis Prepare(SentenceAnalysis analysis)
    {
        var nodes = analysis.Nodes;
        var french = analysis.Language is null || analysis.Language.Equals("fr", StringComparison.OrdinalIgnoreCase) ||
            analysis.Language.StartsWith("fr-", StringComparison.OrdinalIgnoreCase);
        var referenced = analysis.Annotations.Select(item => item.TargetNodeId)
            .Concat(analysis.Tokens.Select(item => item.SyntaxNodeId)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (french)
            nodes = JoinDetachedElisions(nodes, analysis.OriginalText, referenced);
        nodes = GroupAdjacentModifiers(nodes, analysis.OriginalText, referenced, french);
        nodes = MergeMinorCards(nodes, referenced, french);

        var segments = analysis.Segments;
        if (segments.Count == 0)
            segments = nodes.Where(node => node.ParentId is null && node.NodeType == SyntaxNodeType.Sentence)
                .Select(node => new SentenceSegment(node.Id, node.Span) { Text = node.Text }).ToArray();

        return ReferenceEquals(nodes, analysis.Nodes) && ReferenceEquals(segments, analysis.Segments)
            ? analysis
            : analysis with { Nodes = nodes, Segments = segments };
    }

    private static IReadOnlyList<SyntaxNode> GroupAdjacentModifiers(IReadOnlyList<SyntaxNode> nodes, string source,
        HashSet<string> referenced, bool french)
    {
        var updates = new Dictionary<string, SyntaxNode>(StringComparer.Ordinal);
        var merged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var siblings in nodes.Where(node => node.ParentId is not null).GroupBy(node => node.ParentId))
        {
            var series = new List<SyntaxNode>();
            foreach (var node in siblings.OrderBy(node => node.StartOffset).ThenByDescending(node => node.Length))
            {
                if (node.ChildIds.Count != 0 || referenced.Contains(node.Id) || !IsMinorCard(node, french) ||
                    !(IsModifier(node) || french && FrenchGerund().IsMatch(node.Text.AsSpan().Trim())))
                {
                    Commit();
                    continue;
                }
                if (series.Count > 0)
                {
                    var end = series[^1].Span.EndOffset;
                    if (node.StartOffset < end || !ModifierSeparator().IsMatch(source.AsSpan(end, node.StartOffset - end)))
                        Commit();
                }
                series.Add(node);
            }
            Commit();

            void Commit()
            {
                if (series.Count >= 2)
                {
                    var first = series[0];
                    var span = new TextSpan(first.StartOffset, series[^1].Span.EndOffset - first.StartOffset);
                    updates.Add(first.Id, first with
                    {
                        Span = span, Text = source.Substring(span.StartOffset, span.Length),
                        Head = null, Label = "", NodeType = SyntaxNodeType.Modifier, IsModifierGroup = true,
                        Summary = Join(series.Select(node => node.Summary)),
                        Translation = Join(series.Select(node => node.Translation)),
                        Explanation = Join(series.Select(node => node.Explanation))
                    });
                    foreach (var node in series.Skip(1)) merged.Add(node.Id);
                }
                series.Clear();
            }
        }
        if (merged.Count == 0) return nodes;
        return nodes.Where(node => !merged.Contains(node.Id)).Select(node =>
        {
            var current = updates.GetValueOrDefault(node.Id, node);
            return current.ChildIds.Any(merged.Contains)
                ? current with { ChildIds = current.ChildIds.Where(id => !merged.Contains(id)).ToArray() }
                : current;
        }).ToArray();

        static string? Join(IEnumerable<string?> values)
        {
            var parts = values.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().ToArray();
            return parts.Length == 0 ? null : string.Join(" · ", parts);
        }
    }

    private static IReadOnlyList<SyntaxNode> JoinDetachedElisions(IReadOnlyList<SyntaxNode> nodes, string source,
        HashSet<string> referenced)
    {
        var candidates = nodes.Where(node => node is
            { ParentId: not null, ChildIds.Count: 0, Explanation: null, Summary: null, Translation: null } &&
            IsElisionPrefix(source.AsSpan(node.StartOffset, node.Length)) &&
            node.Span.EndOffset < source.Length && char.IsLetter(source[node.Span.EndOffset])).ToArray();
        if (candidates.Length == 0)
            return nodes;

        var siblings = nodes.ToLookup(node => (node.ParentId, node.StartOffset));
        var removed = new HashSet<string>(StringComparer.Ordinal);
        var replacements = new Dictionary<string, SyntaxNode>(StringComparer.Ordinal);
        foreach (var fragment in candidates)
        {
            if (referenced.Contains(fragment.Id))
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
            return nodes;

        return nodes.Where(node => !removed.Contains(node.Id)).Select(node =>
        {
            var current = replacements.GetValueOrDefault(node.Id, node);
            return current.ChildIds.Any(removed.Contains)
                ? current with { ChildIds = current.ChildIds.Where(id => !removed.Contains(id)).ToArray() }
                : current;
        }).ToArray();
    }

    private static IReadOnlyList<SyntaxNode> MergeMinorCards(IReadOnlyList<SyntaxNode> nodes, HashSet<string> referenced, bool french)
    {
        var removed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes.OrderByDescending(node => node.Depth))
        {
            if (node.ParentId is not null && !referenced.Contains(node.Id) &&
                node.ChildIds.All(removed.Contains) && IsMinorCard(node, french))
                removed.Add(node.Id);
        }
        if (removed.Count == 0)
            return nodes;

        var merged = nodes.Where(node => removed.Contains(node.Id)).ToLookup(node => node.ParentId, StringComparer.Ordinal);
        return nodes.Where(node => !removed.Contains(node.Id)).Select(node =>
        {
            if (!merged.Contains(node.Id))
                return node;

            // Recompute the expanded excerpt from the remaining child spans if the model omitted a folded phrase.
            var rejoined = merged[node.Id].Where(child => node.Head?.Contains(child.Text.Trim(), StringComparison.Ordinal) != true).ToArray();
            var translation = node.Translation;
            if (!string.IsNullOrWhiteSpace(translation) && rejoined.Length > 0)
            {
                var details = rejoined.Select(child => child.Translation).OfType<string>()
                    .Where(detail => detail.Length > 0 && !translation.Contains(detail, StringComparison.Ordinal))
                    .Distinct(StringComparer.Ordinal);
                translation = string.Join("\n", details.Prepend(translation));
            }
            return node with
            {
                ChildIds = node.ChildIds.Where(id => !removed.Contains(id)).ToArray(),
                Head = rejoined.Length > 0 ? null : node.Head,
                Translation = translation
            };
        }).ToArray();
    }

    private static bool IsMinorCard(SyntaxNode node, bool french)
    {
        var text = node.Text.AsSpan().Trim();
        if (node.IsModifierGroup || text.IsEmpty || UnsegmentedScript().IsMatch(text) && text.Length > 1)
            return false;
        var words = 0;
        foreach (var _ in Word().EnumerateMatches(text))
            if (++words > 5)
                return false;
        if (words == 1)
            return true;
        if (words == 0 || text.ContainsAny(",;:，；：–—") || ClauseLink().IsMatch(text))
            return false;

        var modifier = IsModifier(node);
        return modifier && words <= 3 ||
            french && (modifier || node.NodeType is SyntaxNodeType.VerbPhrase or SyntaxNodeType.Other) && FrenchGerund().IsMatch(text);
    }

    private static bool IsModifier(SyntaxNode node) => node.NodeType is SyntaxNodeType.Modifier or SyntaxNodeType.Adverbial or
        SyntaxNodeType.AdverbPhrase or SyntaxNodeType.PrepositionalPhrase or SyntaxNodeType.Attribute or SyntaxNodeType.AdjectivePhrase;

    [GeneratedRegex(@"^(?:[\s,，、]|\b(?:et|ou|and|or)\b)*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ModifierSeparator();

    [GeneratedRegex(@"[\p{L}\p{Nd}][\p{L}\p{M}\p{Nd}]*(?:['’\-‐‑][\p{L}\p{M}\p{Nd}]+)*")]
    private static partial Regex Word();

    [GeneratedRegex(@"[\u0E00-\u0EFF\u1000-\u109F\u1780-\u17FF\u3040-\u30FF\u3400-\u9FFF\uD800-\uDFFF]")]
    private static partial Regex UnsegmentedScript();

    [GeneratedRegex(@"\b(?:qui|que|dont|où|lorsque|puisque|tandis|comme|et|ou|while|because|which|where|when|who|and|or)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClauseLink();

    [GeneratedRegex(@"^(?:tout\s+)?en\s+(?:(?:ne|me|te|se|nous|vous|y|le|la|les|lui|leur)\s+|[mtsn]['’])*[\p{L}\p{M}]+ant\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FrenchGerund();

    internal static bool IsElisionPrefix(ReadOnlySpan<char> text)
    {
        if (text.Length is not (2 or 3) || text[^1] is not ('\'' or '’'))
            return false;
        var prefix = text[..^1];
        return prefix.Length == 1 ? char.ToLowerInvariant(prefix[0]) is 'c' or 'd' or 'j' or 'l' or 'm' or 'n' or 's' or 't'
            : prefix.Equals("qu", StringComparison.OrdinalIgnoreCase);
    }
}
