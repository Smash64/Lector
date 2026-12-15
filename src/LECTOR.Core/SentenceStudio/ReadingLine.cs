using System.Text.RegularExpressions;

namespace Lector.Core.SentenceStudio;

public sealed partial record ReadingLine(int Depth, TextSpan Span, string Label, string Head, string? Translation = null)
{
    internal SyntaxNodeType Type { get; init; } = SyntaxNodeType.Other;
    internal string? Summary { get; init; }
    internal bool IsModifierGroup { get; init; }
    public string Guide { get; init; } = "";

    // Derive the compact tree on demand, including for older archive entries.
    public static ReadingLine[] From(SentenceAnalysis analysis, string? language = null)
    {
        var lines = new List<ReadingLine>();
        var children = analysis.Nodes.ToLookup(n => n.ParentId);
        void Visit(SyntaxNode n, int depth)
        {
            var descendants = children[n.Id].OrderBy(child => child.StartOffset).ToArray();
            var head = n.Head ?? OwnWords(analysis.OriginalText, n, descendants);
            var span = n.Span;
            if (head.Length > 0 && n.Text.IndexOf(head, StringComparison.Ordinal) is var start && start >= 0 &&
                start == n.Text.LastIndexOf(head, StringComparison.Ordinal))
                span = new(n.StartOffset + start, head.Length);

            var visible = !n.IsJunction && (head.Length != 0 || n.Label.Length != 0);
            // Show preposed clauses before the matrix in reading order.
            var leading = descendants.TakeWhile(child => child.Span.EndOffset <= span.StartOffset).Count();
            foreach (var child in descendants.Take(leading)) Visit(child, depth);
            if (visible) lines.Add(new(depth, span, n.Label, head, n.Translation)
                { Type = n.NodeType, Summary = n.Summary, IsModifierGroup = n.IsModifierGroup });
            foreach (var child in descendants.Skip(leading)) Visit(child, visible ? depth + 1 : depth);
        }
        foreach (var root in children[null].OrderBy(n => n.StartOffset)) Visit(root, 0);
        if (children[null].Count() == 1 && SentencePlan.Create(analysis.OriginalText) is { Coordinated: false } plan)
        {
            var index = lines.FindIndex(row => row.Span.StartOffset >= plan.Parts[1].StartOffset);
            if (index > 0 && lines[index].Depth == 1)
                lines.Insert(index, Group(analysis.OriginalText, plan, language));
        }
        return Connect(lines);
    }

    // A temporary view of the same rows, never an analysis suitable for export or history.
    // Compute the extent of each visible branch once, bottom-up. Only use source offsets:
    // searching for the displayed head again would lose interruptions and repeated words.
    public static IReadOnlyList<SyntaxNode> PreviewNodes(string source, IReadOnlyList<ReadingLine> rows)
    {
        var nodes = new List<SyntaxNode>(rows.Count);
        var parents = new List<int>(rows.Count);
        var path = new Stack<int>();
        foreach (var line in rows)
        {
            // Section headings in the compact outline carry no quoted words of their own.
            if (line.Head.Length == 0) continue;
            if (line.Span.StartOffset < 0 || line.Span.Length <= 0 ||
                line.Span.StartOffset > source.Length - line.Span.Length) continue;
            while (path.Count > 0 && nodes[path.Peek()].Depth >= line.Depth) path.Pop();
            var parent = path.Count == 0 ? -1 : path.Peek();
            parents.Add(parent);
            path.Push(nodes.Count);
            var id = "preview-" + nodes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            nodes.Add(new(id, line.Span, line.Type)
            {
                ParentId = parent < 0 ? null : nodes[parent].Id,
                Depth = line.Depth, Label = line.Label, Head = line.Head, Summary = line.Summary,
                Translation = line.Translation, IsModifierGroup = line.IsModifierGroup
            });
        }
        var children = nodes.ToLookup(n => n.ParentId);
        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            var node = nodes[i];
            nodes[i] = node with
            {
                ChildIds = children[node.Id].Select(child => child.Id).ToArray(),
                Text = source.Substring(node.StartOffset, node.Length)
            };
            var parent = parents[i];
            if (parent < 0) continue;
            var ancestor = nodes[parent];
            var start = Math.Min(ancestor.StartOffset, node.StartOffset);
            var end = Math.Max(ancestor.Span.EndOffset, node.Span.EndOffset);
            nodes[parent] = ancestor with { Span = new TextSpan(start, end - start) };
        }
        return nodes;
    }

    // Legacy analyses and locally consolidated modifiers may not have an explicit spine.
    private static string OwnWords(string source, SyntaxNode node, SyntaxNode[] children)
    {
        if (children.Length == 0) return node.Text;
        var cursor = node.StartOffset;
        var fragments = new List<string>();
        foreach (var end in children)
        {
            if (cursor < end.StartOffset) Append(end.StartOffset);
            cursor = Math.Max(cursor, end.Span.EndOffset);
        }
        if (cursor < node.Span.EndOffset) Append(node.Span.EndOffset);
        return string.Join(" … ", fragments);

        void Append(int end)
        {
            var fragment = source[cursor..end].Trim();
            if (fragment.Any(char.IsLetterOrDigit)) fragments.Add(fragment);
        }
    }

    internal static ReadingLine Group(string text, SentencePlan plan, string? language)
    {
        var span = new TextSpan(plan.Parts[1].StartOffset, text.Length - plan.Parts[1].StartOffset);
        var heading = language?.StartsWith("zh") == true ? "并列说明" :
            language?.StartsWith("fr") == true ? "Développement en parallèle" : "Parallel elaboration";
        return new(0, span, heading, "");
    }

    internal static ReadingLine[] Connect(IEnumerable<ReadingLine> rows)
    {
        var result = rows.ToArray();
        var number = 0;
        var continuing = new bool[9];
        for (var i = 0; i < result.Length; i++)
        {
            var row = result[i];
            var last = i + 1;
            while (last < result.Length && result[last].Depth > row.Depth) last++;
            string guide;
            if (row.Depth == 0)
            {
                guide = (++number) switch
                {
                    1 => "Ⅰ", 2 => "Ⅱ", 3 => "Ⅲ", 4 => "Ⅳ", 5 => "Ⅴ",
                    _ => number.ToString(System.Globalization.CultureInfo.InvariantCulture)
                };
            }
            else
            {
                var depth = Math.Min(row.Depth, continuing.Length);
                continuing[depth - 1] = last < result.Length && result[last].Depth == row.Depth;
                guide = string.Concat(continuing.Take(depth - 1).Select(t => t ? "│ " : "  ")) +
                    (continuing[depth - 1] ? "├─" : "└─");
            }
            result[i] = row with { Guide = guide };
        }
        return result;
    }

    [GeneratedRegex(@"\b(?:comment|(?:et )?selon|depuis|jusqu['’]aux|quand|lorsque|tandis que|parce que|although|whereas|because|while|when)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Cue();

    internal static ReadingLine[] Local(string source, TextSpan range, string? language, int depth)
    {
        var text = source.Substring(range.StartOffset, range.Length);
        var cuts = SentencePlan.Separators(text).ToArray();
        var front = SentencePlan.FrontedEnd(text, cuts);
        var zh = language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;
        var fr = language?.StartsWith("fr", StringComparison.OrdinalIgnoreCase) == true;
        var rows = new List<ReadingLine>();
        void Add(int start, int end, int level, string label)
        {
            var span = SentencePlan.Trim(text, start, end);
            if (span.Length == 0) return;
            var quote = text.Substring(span.StartOffset, span.Length);
            if (label.Length == 0 && Cue().Match(quote) is { Success: true, Index: 0 } cue)
                label = cue.Value.ToLowerInvariant() switch
                {
                    "selon" or "et selon" => zh ? "依据" : fr ? "Critère" : "Criterion",
                    "depuis" => zh ? "起点" : fr ? "Point de départ" : "Starting point",
                    "jusqu’aux" or "jusqu'aux" => zh ? "终点" : fr ? "Limite" : "Endpoint",
                    "parce que" or "because" => zh ? "原因" : fr ? "Cause" : "Reason",
                    "quand" or "lorsque" or "when" => zh ? "时间" : fr ? "Temps" : "Time",
                    "comment" when front >= 0 => zh ? "间接疑问" : fr ? "Question indirecte" : "Indirect question",
                    _ => cue.Value
                };
            rows.Add(new(level + depth, new(range.StartOffset + span.StartOffset, span.Length), label, quote));
        }
        var opening = front >= 0 ? (zh ? "前置副动词结构" : fr ? "Gérondif initial" : "Initial gerund") :
            depth > 0 ? (zh ? "并列说明" : fr ? "Développement" : "Elaboration") : "";
        var stop = front >= 0 ? front : text.Length;
        var marks = cuts.Where(i => i < stop && text[i] is ':' or '：' or ';' or '；').Select(i => i + 1)
            .Concat(Cue().Matches(text).Select(m => m.Index)).Order().Distinct();
        var cursor = 0;
        foreach (var mark in marks)
        {
            if (mark - cursor < 16 || mark + 18 > stop || rows.Count >= 32) continue;
            Add(cursor, mark, cursor == 0 ? 0 : 1, cursor == 0 ? opening : "");
            cursor = mark;
        }
        Add(cursor, stop, cursor == 0 ? 0 : 1, cursor == 0 ? opening : "");
        if (front >= 0) Add(front + 1, text.Length, 0, zh ? "主句" : fr ? "Principale" : "Main clause");
        return rows.ToArray();
    }
}

// A per-request read-only projection. Only source-aligned rows are shown; it is never persisted.
internal sealed class ReadingFeed(IProgress<SentenceSpinePreview> target, ReadingLine[][] parts, string source, SentencePlan? plan, string? language)
{
    private readonly object gate = new();
    internal void Set(int index, ReadingLine[] lines)
    {
        lock (gate)
        {
            if (lines.Length != 0)
            {
                // A streamed matrix normally arrives first. Keep the opening in place until
                // its own translation arrives, then read the children before the matrix.
                if (index == 0 && plan is { Coordinated: false } && lines[0].Span.StartOffset > 0 &&
                    lines[0].Depth == 0 && source.AsSpan(0, lines[0].Span.StartOffset).Trim().Length > 0)
                {
                    var main = lines[0];
                    var leading = lines.Skip(1).TakeWhile(line => line.Span.EndOffset <= main.Span.StartOffset).ToArray();
                    if (leading.Length == 0 && lines.Length == 1)
                        lines = parts[0].TakeWhile(line => line.Span.EndOffset <= main.Span.StartOffset).Append(main).ToArray();
                    else if (leading.Length != 0)
                        lines = leading.Select(line => line with { Depth = Math.Max(0, line.Depth - 1) })
                            .Append(main).Concat(lines.Skip(1 + leading.Length)).ToArray();
                }
                parts[index] = lines;
            }
            var rows = ReadingLine.Connect(plan is { Coordinated: false }
                ? parts[0].Append(ReadingLine.Group(source, plan, language)).Concat(parts.Skip(1).SelectMany(p => p))
                : parts.SelectMany(p => p));
            if (rows.Length == 0) return;
            var next = rows.ElementAtOrDefault(1);
            target.Report(new(rows[0].Label, rows[0].Head, next?.Label, next?.Head) { Lines = rows, IsBranched = plan is not null });
        }
    }
}
