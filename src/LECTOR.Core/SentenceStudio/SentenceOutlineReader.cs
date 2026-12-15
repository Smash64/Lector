using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Lector.Core.SentenceStudio;

/// <summary>Aligns an ordered reading outline to the source. Only the linguistic decisions come from the model.</summary>
internal sealed partial class SentenceOutlineReader
{
    private const string DetailsPrefix = "=|";
    private readonly record struct Anchor(string Text, bool RestoreGap);
    private sealed record Row(string Id, SyntaxNodeType Type, string Label, Anchor[] Pieces, bool IsModifierGroup)
    {
        internal List<Row> Children { get; } = [];
        internal Match? UniqueQuote { get; set; }
        internal string? Summary { get; private set; }
        internal string? Translation { get; private set; }
        internal bool IsJunction => Label.Length == 0 && Pieces.Length == 0 &&
            Children.Count >= 2 && Children.All(child => child.Type is SyntaxNodeType.MainClause or SyntaxNodeType.CoordinateClause);

        internal void SetDetails(ReadOnlySpan<char> values)
        {
            var separator = values.IndexOf('|');
            if (separator < 0 || Summary is not null || Translation is not null)
                return;
            var summary = values[..separator].Trim();
            var translation = values[(separator + 1)..].Trim();
            if (!summary.IsEmpty) Summary = summary.ToString();
            if (!translation.IsEmpty) Translation = translation.ToString();
        }
    }

    private readonly record struct Match(int Start, int End, string? Head, int[]? Positions = null)
    {
        public bool AgreesWith(Match? other) => other is { } match && Start == match.Start && End == match.End &&
            Positions.AsSpan().SequenceEqual(match.Positions);
    }
    private readonly string original;
    private readonly string searchable;
    private readonly int[] originalOffsets;
    private readonly bool[] boundaries;
    private readonly HashSet<string> issues;
    private readonly List<SyntaxNode> nodes = [];

    private SentenceOutlineReader(string source, HashSet<string> problems)
    {
        original = source;
        issues = problems;
        var offsets = new List<int>(source.Length + 1);
        searchable = Normalize(source, offsets);
        originalOffsets = offsets.ToArray();
        boundaries = SentenceAnalysisValidator.TextBoundaries(source);
    }

    internal static IReadOnlyList<SyntaxNode> Read(string source, JsonElement outline, HashSet<string> issues)
    {
        if (outline.ValueKind != JsonValueKind.Array || outline.GetArrayLength() is 0 or > SentenceAnalysisValidator.MaximumItemsPerLayer)
        {
            issues.Add("outline:invalid-array");
            return [];
        }
        var roots = new List<Row>();
        var stack = new List<Row>();
        var count = 0;
        foreach (var item in outline.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 4 ||
                item[0].ValueKind != JsonValueKind.Number || !item[0].TryGetInt32(out var depth) ||
                depth < 0 || depth > stack.Count || depth > 48 ||
                item[1].ValueKind != JsonValueKind.String || item[2].ValueKind != JsonValueKind.String ||
                item[3].ValueKind != JsonValueKind.String)
            {
                issues.Add("outline:invalid-row");
                return [];
            }
            var type = Enum.TryParse<SyntaxNodeType>(item[1].GetString(), true, out var parsed) && Enum.IsDefined(parsed)
                ? parsed : SyntaxNodeType.Other;
            AddRow(roots, stack, depth, CreateRow(++count, depth, type, item[2].GetString()!, item[3].GetString()!, compact: false));
        }
        return Align(source, issues, roots, count);
    }

    internal static bool TryReadLines(SentenceAnalysis analysis, string payload, HashSet<string> issues, bool compactQuotes,
        out SentenceAnalysis result)
    {
        var body = payload.AsSpan().Trim();
        if (body.StartsWith("```") && body.EndsWith("```"))
        {
            var newline = body.IndexOf('\n');
            if (newline >= 3 && newline < body.Length - 3)
                body = body[(newline + 1)..^3].Trim();
        }
        result = analysis;
        if (!body.StartsWith("@", StringComparison.Ordinal))
            return false;
        var lines = body.EnumerateLines();
        lines.MoveNext();
        var language = lines.Current.Trim()[1..].Trim();
        if (!IsLanguageTag(language))
        {
            issues.Add("outline:invalid-language");
            return true;
        }
        var rows = new LineTree(compactQuotes && !analysis.OriginalText.Contains(" ~ ", StringComparison.Ordinal));
        while (lines.MoveNext())
        {
            if (!rows.Accept(lines.Current.Trim()))
            {
                issues.Add("outline:invalid-row");
                return true;
            }
        }
        if (!rows.Complete)
        {
            issues.Add("outline:incomplete");
            return true;
        }
        result = rows.Build(analysis, language.ToString(), new SentenceOutlineReader(analysis.OriginalText, issues));
        return true;
    }

    // Exactly the same grammar for streamed responses and whole-payload imports.
    private sealed class LineTree(bool compact)
    {
        private readonly List<Row> roots = [];
        private readonly List<Row> stack = [];
        private int count;
        private bool ended;
        internal bool Complete => ended && count > 0;
        internal Row? Current => stack.LastOrDefault();
        internal int Depth => stack.Count - 1;

        internal bool Accept(ReadOnlySpan<char> line)
        {
            if (line.IsEmpty) return true;
            if (ended) return false;
            if (line.SequenceEqual("@end"))
            {
                ended = true;
                return true;
            }
            if (line.StartsWith(DetailsPrefix, StringComparison.Ordinal))
            {
                Current?.SetDetails(line[DetailsPrefix.Length..]);
                return true;
            }
            if (count >= SentenceAnalysisValidator.MaximumItemsPerLayer ||
                !TryReadRow(line, count + 1, stack.Count, out var depth, out var row, compact))
                return false;
            count++;
            AddRow(roots, stack, depth, row);
            return true;
        }

        internal SentenceAnalysis Build(SentenceAnalysis analysis, string language, SentenceOutlineReader reader) =>
            analysis with
            {
                Language = language,
                Metadata = analysis.Metadata with { Language = language },
                Nodes = reader.Align(roots, count)
            };
    }

    private static bool IsLanguageTag(ReadOnlySpan<char> tag) =>
        tag.Length is >= 2 and <= 35 && !tag.ContainsAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-");

    private static bool TryReadRow(ReadOnlySpan<char> line, int number, int maxDepth, out int depth, out Row row,
        bool compact)
    {
        row = null!;
        depth = 0;
        var space = line.IndexOf(' ');
        var first = line.IndexOf('|');
        var second = first < 0 ? -1 : line[(first + 1)..].IndexOf('|');
        if (space < 1 || first <= space + 1 || second < 0 ||
            !int.TryParse(line[..space], NumberStyles.None, CultureInfo.InvariantCulture, out depth) || depth > maxDepth || depth > 48)
            return false;
        second += first + 1;
        var code = line[(space + 1)..first].Trim();
        var type = code switch
        {
            "S" => SyntaxNodeType.Sentence, "M" => SyntaxNodeType.MainClause,
            "R" => SyntaxNodeType.SubordinateClause, "C" => SyntaxNodeType.CoordinateClause,
            "N" => SyntaxNodeType.NounPhrase, "V" => SyntaxNodeType.VerbPhrase,
            "A" => SyntaxNodeType.Apposition, "I" => SyntaxNodeType.Parenthetical,
            "D" or "G" => SyntaxNodeType.Modifier, "P" => SyntaxNodeType.Complement, _ => SyntaxNodeType.Other
        };
        var label = line[(first + 1)..second].Trim().ToString();
        var head = line[(second + 1)..].Trim().ToString();
        row = CreateRow(number, depth, type, label, head, compact, modifierGroup: depth > 0 && code.SequenceEqual("G"));
        return true;
    }

    private static Row CreateRow(int number, int depth, SyntaxNodeType type, string label, string head, bool compact,
        bool modifierGroup = false)
    {
        var display = head.Replace("[…]", "…", StringComparison.Ordinal).Replace("[...]", "…", StringComparison.Ordinal)
            .Replace("...", "…", StringComparison.Ordinal);
        var fragments = display.Split('…', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var anchors = new List<Anchor>(fragments.Length);
        for (var index = 0; index < fragments.Length; index++)
        {
            var fragment = fragments[index];
            // "chambres … ; …, et …" sketches children. Its dangling separators cannot locate source words.
            if (fragments.Length > 1 && fragment.All(c => char.IsPunctuation(c) || char.IsWhiteSpace(c)))
                continue;
            if (anchors.Count > 0 && index == fragments.Length - 1 && display.EndsWith('…') &&
                fragment.Trim(' ', ',', ';', ':') is "et" or "ou" or "and" or "or") continue;
            if (compact && fragment.Contains(" ~ ", StringComparison.Ordinal))
            {
                var endpoints = fragment.Split(" ~ ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                for (var i = 0; i < endpoints.Length; i++)
                    anchors.Add(new(Normalize(endpoints[i]), RestoreGap: i > 0));
            }
            else
                anchors.Add(new(Normalize(fragment), RestoreGap: false));
        }
        return new(number.ToString(CultureInfo.InvariantCulture), depth == 0 ? SyntaxNodeType.Sentence : type,
            label, anchors.ToArray(), modifierGroup);
    }

    private static void AddRow(List<Row> roots, List<Row> stack, int depth, Row row)
    {
        if (stack.Count > depth)
            stack.RemoveRange(depth, stack.Count - depth);
        (depth == 0 ? roots : stack[^1].Children).Add(row);
        stack.Add(row);
    }

    private static IReadOnlyList<SyntaxNode> Align(string source, HashSet<string> issues, List<Row> roots, int count)
    {
        return new SentenceOutlineReader(source, issues).Align(roots, count);
    }

    private IReadOnlyList<SyntaxNode> Align(List<Row> roots, int count)
    {
        AlignSiblings(roots, null, 0, searchable.Length);
        if (nodes.Count == 1 && count > 1)
            issues.Add("outline:no-structure");
        if (nodes.FirstOrDefault() is { IsJunction: true } junction &&
            nodes.Count(node => node.ParentId == junction.Id) < 2)
            issues.Add("outline:no-structure");
        return nodes;
    }

    // Siblings are in reading order. Comparing the leftmost and rightmost possible alignments
    // resolves repeated phrases when their neighbors disambiguate them; otherwise they are not highlighted.
    private int AlignSiblings(List<Row> rows, string? parentId, int start, int end)
    {
        // The stream checked every fragment in both directions over the entire
        // source. An unambiguous quote stays unique inside any containing window.
        // Ambiguous rows still use both neighbours and the normal context pass.
        Match? Locate(Row row, int from, int to, bool reverse) =>
            row.UniqueQuote is { } quote && quote.Start >= from && quote.End <= to
                ? quote : Find(row.Pieces, from, to, reverse);

        var earliest = new Match?[rows.Count];
        var cursor = start;
        for (var i = 0; i < rows.Count; i++)
        {
            earliest[i] = Locate(rows[i], cursor, end, reverse: false);
            if (earliest[i] is { } found)
                cursor = found.End;
        }
        cursor = end;
        for (var i = rows.Count - 1; i >= 0; i--)
        {
            if (earliest[i] is not { } first)
                continue;
            var latest = Locate(rows[i], start, cursor, reverse: true);
            if (latest is { } last)
                cursor = last.Start;
            var fixedOpening = parentId is null && i == 0 && first.Start == start && rows[i].Pieces.Length == 1;
            if (!fixedOpening && !first.AgreesWith(latest))
                earliest[i] = null;
        }

        var lastOriginalEnd = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            var next = i + 1;
            while (next < rows.Count && earliest[next] is null)
                next++;
            var limit = next < rows.Count ? earliest[next]!.Value.Start : end;
            var match = earliest[i];
            var row = rows[i];
            var previousEnd = lastOriginalEnd == 0 ? start : Array.BinarySearch(originalOffsets, lastOriginalEnd);
            var junction = parentId is null && rows.Count == 1 && row.IsJunction;
            if (junction)
                match = new Match(start, start, null);
            if (match is null && previousEnd >= start && previousEnd < limit)
                match = FindWithContext(row, previousEnd, limit);
            if (match is null)
            {
                issues.Add(row.Pieces.Any(piece => piece.RestoreGap) ? "outline:unresolved-range" : "outline:unresolved-head");
                // The only root is the complete input, so its children can still be located safely.
                if (parentId is not null || rows.Count != 1 || rows[i].Children.Count == 0)
                {
                    // A paraphrased heading need not discard a whole valid subtree. Only promote
                    // uniquely anchored children found between the surrounding siblings.
                    if (parentId is not null && rows[i].Children.Count > 0)
                    {
                        if (previousEnd >= start && previousEnd < limit)
                            lastOriginalEnd = Math.Max(lastOriginalEnd, AlignSiblings(rows[i].Children, parentId, previousEnd, limit));
                    }
                    continue;
                }
                match = new Match(start, start, null);
            }
            var firstOffset = originalOffsets[match.Value.Start];
            var index = nodes.Count;
            var head = match.Value.Head;
            var hasDetails = !SentenceAnalysisBalance.IsElisionPrefix(head.AsSpan());
            var node = new SyntaxNode(row.Id, default, row.Type)
            {
                ParentId = parentId, Label = row.Label, Head = head, IsJunction = junction, IsModifierGroup = row.IsModifierGroup,
                Summary = hasDetails && !junction ? row.Summary : null,
                Translation = hasDetails && !junction ? row.Translation : null
            };
            nodes.Add(node);
            var lastOffset = originalOffsets[match.Value.End];
            if (row.Children.Count > 0)
            {
                // A matrix head can follow a long fronted clause. Its children may start
                // anywhere inside this root, including before its first quoted word.
                var childStart = parentId is null && rows.Count == 1 ? start : match.Value.Start;
                lastOffset = Math.Max(lastOffset, AlignSiblings(row.Children, row.Id, childStart, limit));
            }
            if (parentId is null)
            {
                if (i == 0) firstOffset = 0;
                lastOffset = originalOffsets[limit];
                while (lastOffset > firstOffset && char.IsWhiteSpace(original[lastOffset - 1]))
                    lastOffset--;
            }
            nodes[index] = node with { Span = new TextSpan(firstOffset, lastOffset - firstOffset) };
            lastOriginalEnd = Math.Max(lastOriginalEnd, lastOffset);
        }
        return lastOriginalEnd;
    }

    private Match? FindWithContext(Row row, int start, int end, bool verifyInterior = false)
    {
        // A preview can contain more than two quoted fragments. Verify the interior occurrences as well.
        var first = Find(row.Pieces, start, end, reverse: false, verifyInterior: verifyInterior);
        if (first is null) return null;
        // An interrupted relative can contain another occurrence of "qui" before its own verb.
        // An unambiguous child (e.g. the opening of the aside) must fall after the parent's start.
        var latestStart = end;
        foreach (var child in row.Children)
        {
            var early = Find(child.Pieces, start, end, reverse: false);
            if (early is null) continue;
            var late = Find(child.Pieces, start, end, reverse: true);
            if (early.Value.Start == late?.Start)
                latestStart = Math.Min(latestStart, early.Value.Start);
        }
        var last = Find(row.Pieces, start, end, reverse: true, latestStart, verifyInterior);
        return first.Value.AgreesWith(last) ? first : null;
    }

    private Match? Find(Anchor[] pieces, int start, int end, bool reverse, int latestStart = int.MaxValue, bool verifyInterior = false)
    {
        if (pieces.Length == 0) return null;
        var positions = pieces.Length > 2 && (verifyInterior || pieces.Any(piece => piece.RestoreGap)) ? new int[pieces.Length] : null;
        var head = !reverse && pieces.Length > 1 ? new StringBuilder() : null;
        var first = -1;
        var last = -1;
        for (var step = 0; step < pieces.Length; step++)
        {
            var index = reverse ? pieces.Length - step - 1 : step;
            var piece = pieces[index].Text;
            if (reverse && index == 0 && latestStart < end)
                end = Math.Min(end, latestStart + piece.Length);
            int at;
            while (true)
            {
                var window = searchable.AsSpan(start, end - start);
                var relative = reverse ? window.LastIndexOf(piece, StringComparison.Ordinal) : window.IndexOf(piece, StringComparison.Ordinal);
                if (relative < 0) return null;
                at = start + relative;
                if (boundaries[originalOffsets[at]] && boundaries[originalOffsets[at + piece.Length]] &&
                    !SentenceAnalysisValidator.InsideAlphabeticWord(searchable, at) &&
                    !SentenceAnalysisValidator.InsideAlphabeticWord(searchable, at + piece.Length)) break;
                if (reverse) end = at + piece.Length - 1;
                else start = at + 1;
            }
            if (index == 0) first = at;
            if (index == pieces.Length - 1) last = at + piece.Length;
            if (positions is not null) positions[index] = at;
            if (head is not null)
            {
                // A tilde saves output tokens for continuous text. An ellipsis is a real break in the spine.
                var quoteStart = originalOffsets[pieces[index].RestoreGap ? start : at];
                if (index > 0 && !pieces[index].RestoreGap) head.Append(" … ");
                head.Append(original.AsSpan(quoteStart, originalOffsets[at + piece.Length] - quoteStart));
            }
            if (reverse) end = at;
            else start = at + piece.Length;
        }
        return new Match(first, last, reverse ? null : head?.ToString() ?? original[originalOffsets[first]..originalOffsets[last]], positions);
    }

    private static string Normalize(string value, List<int>? offsets = null)
    {
        var result = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsWhiteSpace(c))
            {
                if (result.Length > 0 && result[^1] == ' ') continue;
                c = ' ';
            }
            else c = c switch
            {
                '’' or '‘' or 'ʼ' => '\'',
                '–' or '—' or '‑' => '-',
                _ => char.ToUpperInvariant(c)
            };
            offsets?.Add(i);
            result.Append(c);
        }
        offsets?.Add(value.Length);
        return result.ToString();
    }
}
