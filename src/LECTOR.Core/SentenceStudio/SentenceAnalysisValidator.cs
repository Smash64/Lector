using System.Globalization;

namespace Lector.Core.SentenceStudio;

public static class SentenceAnalysisValidator
{
    public const int MaximumSourceLength = 32_768;
    public const int MaximumItemsPerLayer = 600;
    private const int MaximumDepth = 48;
    private const int MaximumIdLength = 100;

    public static SentenceAnalysisValidation Validate(SentenceAnalysis source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(source.OriginalText);
        var issues = new HashSet<string>(StringComparer.Ordinal);
        var text = source.OriginalText;
        if (text.Length > MaximumSourceLength)
        {
            issues.Add("source:limit");
            source = source with { Segments = [], Nodes = [], Tokens = [], Dependencies = [], Annotations = [] };
            return Complete(source, issues);
        }

        var boundaries = TextBoundaries(text);

        var segments = ReadSpans(source.Segments, "segments", value => Enum.IsDefined(value.SegmentType),
            (value, exactText) => value with { Text = exactText });
        var nodes = ReadSpans(source.Nodes, "nodes", value => Enum.IsDefined(value.NodeType),
            (value, exactText) => value with
            {
                Text = exactText,
                Head = VerifiedHead(value, exactText, boundaries, issues),
                Confidence = Confidence(value.Confidence, "nodes", issues)
            });
        var segmentTree = ValidateTree(segments, "segments", value => value.ParentId, value => value.ChildIds, issues);
        var nodeTree = ValidateTree(nodes, "nodes", value => value.ParentId, value => value.ChildIds, issues);
        var tokens = ReadSpans(source.Tokens, "tokens", _ => true, (value, exactText) =>
        {
            var sentenceIsValid = value.SentenceId is null || Includes(segments, value.SentenceId, value.Span) ||
                (nodes.TryGetValue(value.SentenceId, out var sentenceNode) && sentenceNode.NodeType == SyntaxNodeType.Sentence &&
                    sentenceNode.Span.Contains(value.Span));
            var nodeIsValid = value.SyntaxNodeId is null || Includes(nodes, value.SyntaxNodeId, value.Span);
            if (!sentenceIsValid || !nodeIsValid)
                issues.Add("tokens:source-reference");

            var morphology = (value.Morphology ?? new Dictionary<string, string>())
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
                .Take(32).ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
            return value with
            {
                Text = exactText, Morphology = morphology, SentenceId = sentenceIsValid ? value.SentenceId : null,
                SyntaxNodeId = nodeIsValid ? value.SyntaxNodeId : null
            };
        });

        var dependencies = ReadDependencies(source.Dependencies, tokens, issues);
        var annotations = ReadAnnotations(source.Annotations, nodes, tokens, issues);
        return Complete(source with
        {
            Segments = segments.Values.Select(value =>
            {
                var entry = segmentTree[value.Id];
                return value with { ParentId = entry.Parent, ChildIds = entry.Children };
            }).ToArray(),
            Nodes = nodes.Values.Select(value =>
            {
                var entry = nodeTree[value.Id];
                return value with { ParentId = entry.Parent, ChildIds = entry.Children, Depth = entry.Depth,
                    IsJunction = value.IsJunction && entry.Parent is null && entry.Children.Count >= 2 &&
                        value.NodeType == SyntaxNodeType.Sentence &&
                        entry.Children.All(id => nodes[id].NodeType is SyntaxNodeType.MainClause or SyntaxNodeType.CoordinateClause) };
            }).ToArray(),
            Tokens = tokens.Values.OrderBy(value => value.StartOffset).ThenBy(value => value.Length).ToArray(),
            Dependencies = dependencies,
            Annotations = annotations
        }, issues);

        Dictionary<string, T> ReadSpans<T>(IReadOnlyList<T>? input, string layer, Func<T, bool> typeIsValid,
            Func<T, string, T> normalize) where T : LocatedAnalysisItem
        {
            var result = new Dictionary<string, T>(StringComparer.Ordinal);
            foreach (var item in Bounded(input, layer, issues))
            {
                if (item is null || !IsId(item.Id) || !typeIsValid(item))
                {
                    issues.Add(layer + ":invalid-item");
                    continue;
                }
                if (item.StartOffset < 0 || item.StartOffset >= text.Length || item.Length <= 0 ||
                    item.Length > text.Length - item.StartOffset || !boundaries[item.StartOffset] || !boundaries[item.Span.EndOffset])
                {
                    issues.Add(layer + ":invalid-span");
                    continue;
                }

                var exactText = text.Substring(item.StartOffset, item.Length);
                if (item.Text is { Length: > 0 } && !string.Equals(item.Text, exactText, StringComparison.Ordinal))
                {
                    issues.Add(layer + ":text-mismatch");
                    continue;
                }
                if (!result.TryAdd(item.Id, normalize(item, exactText)))
                    issues.Add(layer + ":duplicate-id");
            }
            return result;
        }
    }

    internal static bool[] TextBoundaries(string text)
    {
        var boundaries = new bool[text.Length + 1];
        foreach (var index in StringInfo.ParseCombiningCharacters(text))
            boundaries[index] = true;
        boundaries[text.Length] = true;
        return boundaries;
    }

    private static string? VerifiedHead(SyntaxNode node, string text, bool[] boundaries, HashSet<string> issues)
    {
        if (string.IsNullOrWhiteSpace(node.Head))
            return null;

        // Stored nodes and legacy object replies can supply a head directly, bypassing outline alignment.
        var head = node.Head.AsSpan();
        var cursor = 0;
        foreach (var range in head.Split('…'))
        {
            var quote = head[range].Trim();
            if (quote.IsEmpty)
                continue;
            var search = cursor;
            while (true)
            {
                var index = text.AsSpan(search).IndexOf(quote, StringComparison.Ordinal);
                if (index < 0)
                {
                    issues.Add("nodes:head-mismatch");
                    return null;
                }
                var start = search + index;
                var end = start + quote.Length;
                if (boundaries[node.StartOffset + start] && boundaries[node.StartOffset + end] &&
                    !InsideAlphabeticWord(text, start) && !InsideAlphabeticWord(text, end))
                {
                    cursor = end;
                    break;
                }
                search = start + 1;
            }
        }
        if (cursor > 0)
            return node.Head;
        issues.Add("nodes:head-mismatch");
        return null;
    }

    // Chinese, Japanese and Korean do not require spaces at constituent boundaries.
    internal static bool InsideAlphabeticWord(string text, int at) => at > 0 && at < text.Length &&
        IsAlphabeticWordPart(text[at - 1]) && IsAlphabeticWordPart(text[at]);

    private static bool IsAlphabeticWordPart(char value) => char.IsLetterOrDigit(value) &&
        value is not (>= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff' or >= '\uac00' and <= '\ud7a3');

    private sealed record Entry(string? Parent, IReadOnlyList<string> Children, int Depth);

    private static Dictionary<string, Entry> ValidateTree<T>(Dictionary<string, T> items, string layer,
        Func<T, string?> parentId, Func<T, IReadOnlyList<string>> childIds, HashSet<string> issues)
        where T : LocatedAnalysisItem
    {
        var parents = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var item in items.Values)
        {
            var parent = parentId(item);
            if (parent is not null && (!Includes(items, parent, item.Span) || parent == item.Id))
            {
                issues.Add(layer + ":invalid-parent");
                parent = null;
            }
            parents.Add(item.Id, parent);
        }

        foreach (var id in items.Keys)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal) { id };
            var current = id;
            while (parents[current] is { } next)
            {
                if (visited.Count > MaximumDepth || !visited.Add(next))
                {
                    issues.Add(layer + ":cycle-or-depth");
                    parents[current] = null;
                    break;
                }
                current = next;
            }
        }

        var children = items.Values.Where(item => parents[item.Id] is not null)
            .OrderBy(item => item.StartOffset).ThenByDescending(item => item.Length)
            .ToLookup(item => parents[item.Id]!, item => item.Id, StringComparer.Ordinal);
        return items.Values.ToDictionary(item => item.Id, item =>
        {
            var actualChildren = children[item.Id].ToArray();
            var statedChildren = childIds(item);
            if (statedChildren is { Count: > 0 } && (statedChildren.Count != actualChildren.Length ||
                !actualChildren.ToHashSet(StringComparer.Ordinal).SetEquals(statedChildren)))
                issues.Add(layer + ":child-links-rebuilt");
            var depth = 0;
            for (var current = parents[item.Id]; current is not null; current = parents[current])
                depth++;
            return new Entry(parents[item.Id], actualChildren, depth);
        }, StringComparer.Ordinal);
    }

    private static IReadOnlyList<DependencyEdge> ReadDependencies(IReadOnlyList<DependencyEdge>? input,
        Dictionary<string, WordToken> tokens, HashSet<string> issues)
    {
        var result = new Dictionary<string, DependencyEdge>(StringComparer.Ordinal);
        var outgoing = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var relations = new HashSet<(string Head, string Dependent, string Relation)>();
        foreach (var edge in Bounded(input, "dependencies", issues))
        {
            if (edge is null || !IsId(edge.Id) || !IsId(edge.HeadTokenId) || !IsId(edge.DependentTokenId) ||
                !tokens.ContainsKey(edge.HeadTokenId) || !tokens.ContainsKey(edge.DependentTokenId) ||
                string.IsNullOrWhiteSpace(edge.Relation))
            {
                issues.Add("dependencies:invalid-reference");
                continue;
            }
            if (HasPath(edge.DependentTokenId, edge.HeadTokenId, outgoing))
            {
                issues.Add("dependencies:cycle");
                continue;
            }
            var relation = edge.Relation.Trim();
            if (result.ContainsKey(edge.Id) || !relations.Add((edge.HeadTokenId, edge.DependentTokenId, relation)))
            {
                issues.Add("dependencies:duplicate");
                continue;
            }
            result.Add(edge.Id, edge with { Relation = relation, Confidence = Confidence(edge.Confidence, "dependencies", issues) });
            if (!outgoing.TryGetValue(edge.HeadTokenId, out var dependents))
                outgoing.Add(edge.HeadTokenId, dependents = []);
            dependents.Add(edge.DependentTokenId);
        }
        return result.Values.ToArray();
    }

    private static bool HasPath(string start, string end, Dictionary<string, List<string>> outgoing)
    {
        var pending = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        pending.Push(start);
        while (pending.TryPop(out var current))
        {
            if (current == end)
                return true;
            if (visited.Add(current) && outgoing.TryGetValue(current, out var neighbors))
                foreach (var id in neighbors)
                    pending.Push(id);
        }
        return false;
    }

    private static IReadOnlyList<Annotation> ReadAnnotations(IReadOnlyList<Annotation>? input,
        Dictionary<string, SyntaxNode> nodes, Dictionary<string, WordToken> tokens, HashSet<string> issues)
    {
        var result = new Dictionary<string, Annotation>(StringComparer.Ordinal);
        foreach (var annotation in Bounded(input, "annotations", issues))
        {
            if (annotation is null || !IsId(annotation.Id) || !Enum.IsDefined(annotation.Type) ||
                string.IsNullOrWhiteSpace(annotation.Content))
            {
                issues.Add("annotations:invalid-item");
                continue;
            }
            var nodeIsValid = annotation.TargetNodeId is { } node && nodes.ContainsKey(node);
            var tokenIsValid = annotation.TargetTokenId is { } token && tokens.ContainsKey(token);
            if (annotation.TargetNodeId is not null && !nodeIsValid || annotation.TargetTokenId is not null && !tokenIsValid)
            {
                issues.Add("annotations:invalid-target");
                if (!nodeIsValid && !tokenIsValid)
                    continue;
            }
            if (!result.TryAdd(annotation.Id, annotation with
            {
                TargetNodeId = nodeIsValid ? annotation.TargetNodeId : null,
                TargetTokenId = tokenIsValid ? annotation.TargetTokenId : null,
                Confidence = Confidence(annotation.Confidence, "annotations", issues)
            }))
                issues.Add("annotations:duplicate-id");
        }
        return result.Values.ToArray();
    }

    private static IEnumerable<T> Bounded<T>(IReadOnlyList<T>? items, string layer, HashSet<string> issues)
    {
        if (items is null)
            return [];
        if (items.Count > MaximumItemsPerLayer)
            issues.Add(layer + ":limit");
        return items.Take(MaximumItemsPerLayer);
    }

    private static bool Includes<T>(Dictionary<string, T> items, string id, TextSpan range) where T : LocatedAnalysisItem =>
        items.TryGetValue(id, out var item) && item.Span.Contains(range);

    private static bool IsId(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= MaximumIdLength;

    private static double? Confidence(double? confidence, string layer, HashSet<string> issues)
    {
        if (confidence is null or (>= 0 and <= 1))
            return confidence;
        issues.Add(layer + ":confidence");
        return null;
    }

    private static SentenceAnalysisValidation Complete(SentenceAnalysis source, HashSet<string> issues)
    {
        var metadata = source.Metadata ?? new AnalysisMetadata();
        var confidence = Confidence(metadata.Confidence, "metadata", issues);
        var hasAnalysis = source.Nodes.Count > 0 || source.Tokens.Count > 0 || source.Annotations.Count > 0;
        return new(source with { Metadata = metadata with
        {
            Confidence = confidence, ValidationStatus = hasAnalysis && issues.Count == 0 ? "Validated" : "Partial"
        } }, issues.ToArray());
    }
}
