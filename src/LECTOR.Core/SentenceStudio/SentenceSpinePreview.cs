using System.Text;

namespace Lector.Core.SentenceStudio;

public sealed record SentenceSpinePreview(string Label, string Head, string? BranchLabel = null, string? BranchHead = null)
{
    public bool IsBranched { get; init; }
    public IReadOnlyList<ReadingLine> Lines { get; init; } = [];
}

internal sealed partial class SentenceOutlineReader
{
    // Only the first spine and its first attachment are previews. The full response has its own validation pass.
    internal sealed class PreviewReader(string source, IProgress<SentenceSpinePreview> progress)
    {
        private readonly StringBuilder pendingLine = new();
        private readonly List<Row> roots = [];
        private readonly List<Row> stack = [];
        private readonly bool compact = !source.Contains(" ~ ", StringComparison.Ordinal);
        private readonly bool longPassage = SentenceAnalysisService.IsLongSentence(source);
        private SentenceOutlineReader? aligner;
        private bool finished;
        private bool showedRoot;
        private int rows;

        internal void Append(ReadOnlySpan<char> delta)
        {
            while (!finished && !delta.IsEmpty)
            {
                var newline = delta.IndexOfAny('\r', '\n');
                var part = newline < 0 ? delta : delta[..newline];
                if (pendingLine.Length + part.Length > SentenceAnalysisService.MaximumSourceLength + 512)
                {
                    finished = true;
                    return;
                }
                pendingLine.Append(part);
                if (newline < 0) return;
                ReadLine(pendingLine.ToString().AsSpan().Trim());
                pendingLine.Clear();
                delta = delta[(newline + 1)..];
            }
        }

        private void ReadLine(ReadOnlySpan<char> line)
        {
            if (line.IsEmpty || line.StartsWith(DetailsPrefix, StringComparison.Ordinal)) return;
            if (aligner is null)
            {
                if (line.StartsWith("```")) return;
                if (line[0] == '@' && IsLanguageTag(line[1..].Trim()))
                    aligner = new SentenceOutlineReader(source, []);
                else
                    finished = true;
                return;
            }
            // Bound the extra work even if the model starts with an unlocatable, deeply nested branch.
            if (++rows > 32 || !TryReadRow(line, rows, stack.Count, out var depth, out var row, compact) ||
                (depth == 0 && roots.Count > 0))
            {
                finished = true;
                return;
            }
            AddRow(roots, stack, depth, row);
            if (depth > 2) return;

            var root = roots[0];
            if (root.Label.Length == 0 && root.Pieces.Length == 0)
            {
                if (root.Children.Count == 0) return;
                root = root.Children[0];
            }
            var end = aligner.searchable.Length;
            var main = aligner.FindWithContext(root, 0, end, verifyInterior: true);
            if (main?.Head is not { Length: > 0 } head) return;
            if (root.Children.Count > 0)
            {
                var first = root.Children[0];
                if (root.Children.Count > 1)
                {
                    // The next sibling closes this branch and can disambiguate repeated words.
                    var neighbor = aligner.FindWithContext(root.Children[1], main.Value.Start, end, verifyInterior: true);
                    end = neighbor?.Start ?? end;
                    finished = true;
                }
                var branch = aligner.FindWithContext(first, main.Value.Start, end, verifyInterior: true);
                if (branch?.Head is { Length: > 0 } phrase)
                {
                    progress.Report(new(Label(root), head, Label(first), phrase));
                    finished = true;
                    return;
                }
            }
            if (!showedRoot)
            {
                progress.Report(new(Label(root), head));
                showedRoot = true;
            }
        }

        private string Label(Row row) => longPassage ? SentenceAnalysisService.FitLongLabel(row.Label) : row.Label;
    }
    // Incremental reading ignores unverified quotations. The final pass resolves ambiguous
    // repetitions using both neighbors and enforces the full tree invariants.
    internal sealed class LiveRows(string source, int offset, int baseDepth, bool compact, Action<ReadingLine[]> publish)
    {
        private readonly StringBuilder buffer = new();
        private readonly SentenceOutlineReader aligner = new(source, []);
        private readonly List<ReadingLine> lines = [];
        private readonly LineTree tree = new(compact);
        private readonly List<int> childLevels = [];
        private string? language;
        private bool done, attach, dirty, fallback;

        internal void Append(ReadOnlySpan<char> chunk)
        {
            // EnumerateLines also recognizes Unicode line separators. Leave those and fenced
            // payloads to the whole-payload importer so an embedded line cannot evade validation.
            if (chunk.ContainsAny("\v\f\u0085\u2028\u2029")) fallback = true;
            while (!chunk.IsEmpty && !done)
            {
                var end = chunk.IndexOfAny('\r', '\n');
                buffer.Append(end == -1 ? chunk : chunk[..end]);
                if (buffer.Length > SentenceAnalysisService.MaximumSourceLength + 512) { done = true; break; }
                if (end < 0) break;
                Read(buffer.ToString().AsSpan().Trim());
                buffer.Clear();
                chunk = chunk[(end + 1)..];
            }
            // A provider may pause indefinitely after a burst. Never depend on another
            // token to flush completed rows. The active view coalesces layout work.
            if (dirty)
            {
                publish(lines.ToArray());
                dirty = false;
            }
        }

        private void Read(ReadOnlySpan<char> line)
        {
            if (line.IsEmpty) return;
            if (line.StartsWith("```")) { fallback = true; return; }
            if (language is null)
            {
                if (line[0] == '@' && IsLanguageTag(line[1..].Trim()))
                    language = line[1..].Trim().ToString();
                else done = true;
                return;
            }
            if (!tree.Accept(line)) { done = true; return; }
            if (tree.Complete || tree.Current is not { } row) return;
            if (line.StartsWith(DetailsPrefix, StringComparison.Ordinal))
            {
                if (attach)
                {
                    lines[^1] = lines[^1] with { Translation = row.Translation, Summary = row.Summary };
                    dirty = true;
                }
                return;
            }
            attach = false;
            var match = aligner.FindWithContext(row, 0, aligner.searchable.Length, verifyInterior: true);
            // An empty junction or an ambiguous quote is not a visible parent.
            // Its children must not attach to the previous sibling by accident.
            if (childLevels.Count > tree.Depth) childLevels.RemoveRange(tree.Depth, childLevels.Count - tree.Depth);
            var level = childLevels.Count == 0 ? baseDepth : childLevels[^1];
            childLevels.Add(match?.Head is { Length: > 0 } ? level + 1 : level);
            if (match?.Head is not { Length: > 0 } head) return;
            row.UniqueQuote = match;
            var start = aligner.originalOffsets[match.Value.Start];
            var span = new TextSpan(offset + start, aligner.originalOffsets[match.Value.End] - start);
            lines.Add(new(level, span, SentenceAnalysisService.FitLongLabel(row.Label), head)
                { Type = row.Type, IsModifierGroup = row.IsModifierGroup });
            dirty = attach = true;
        }

        internal SentenceAnalysis? Finish(SentenceAnalysis analysis, HashSet<string> issues)
        {
            if (fallback || done) return null;
            if (buffer.Length != 0) Read(buffer.ToString().AsSpan().Trim());
            if (fallback || done || language is null || !tree.Complete) return null;
            var result = tree.Build(analysis, language, aligner);
            issues.UnionWith(aligner.issues);
            return result;
        }
    }
}
