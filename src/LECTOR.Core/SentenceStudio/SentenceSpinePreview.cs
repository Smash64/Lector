using System.Text;

namespace Lector.Core.SentenceStudio;

public sealed record SentenceSpinePreview(string Label, string Head, string? BranchLabel = null, string? BranchHead = null);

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
}
