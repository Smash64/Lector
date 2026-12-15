using Lector.Core.SentenceStudio;

namespace Lector.App.SentenceStudio;

internal sealed class SentenceStudioState(SentenceAnalysis analysis)
{
    private const int MaximumRenderedRows = 300;
    private readonly Dictionary<string, SyntaxNode> byId = analysis.Nodes.ToDictionary(node => node.Id);
    private readonly SyntaxNode[] bySpecificity = analysis.Nodes.Where(node => !node.IsJunction)
        .OrderBy(node => node.Length).ThenByDescending(node => node.Depth).ToArray();
    private readonly bool hasJunction = analysis.Nodes.Any(node => node.IsJunction);
    private readonly ILookup<string?, SyntaxNode> children = analysis.Nodes.OrderBy(node => node.StartOffset)
        .ThenByDescending(node => node.Length).ToLookup(node => node.ParentId, StringComparer.Ordinal);
    private readonly HashSet<string> locallyExpanded = new(StringComparer.Ordinal);
    private readonly HashSet<string> locallyCollapsed = new(StringComparer.Ordinal);
    private int? depthLimit;
    private IReadOnlyList<SyntaxNode>? visibleNodes;

    public SentenceAnalysis Analysis { get; } = analysis;
    private IReadOnlyList<ReadingLine>? previewRows;
    internal bool IsPreview => previewRows is not null;
    internal bool HasFinalAnalysis => !IsPreview && Analysis.Nodes.Count > 0;

    // Both desktop views materialize only the latest outline and only on demand.
    // A fresh request for the same sentence must leave the verified tree intact.
    internal SentenceStudioState WithPreview(IReadOnlyList<ReadingLine> rows)
    {
        if (HasFinalAnalysis || ReferenceEquals(rows, previewRows)) return this;
        var nodes = ReadingLine.PreviewNodes(Analysis.OriginalText, rows);
        if (nodes.Count == 0) return this;
        var next = WithAnalysis(Analysis with { Nodes = nodes });
        next.previewRows = rows;
        if (!IsPreview) next.SetAll(true);
        return next;
    }

    public string? NodeId { get; private set; }
    public TextSpan? Selection { get; private set; }
    public TextSpan? Focus { get; private set; }
    public SyntaxNode? SelectedNode => NodeId is not null ? byId.GetValueOrDefault(NodeId) : null;
    public bool HasBranches => Analysis.Nodes.Any(node => node.ParentId is not null && InFocus(node));
    public bool AreAllExpanded => VisibleNodes().Count == Math.Min(MaximumRenderedRows, Analysis.Nodes.Count(InFocus));

    internal (int? Depth, string[] Expanded, string[] Collapsed) Expansion()
        => (depthLimit, locallyExpanded.ToArray(), locallyCollapsed.ToArray());

    internal SentenceStudioState WithAnalysis(SentenceAnalysis replacement)
    {
        var next = new SentenceStudioState(replacement);
        if (!string.Equals(Analysis.OriginalText, replacement.OriginalText, StringComparison.Ordinal))
            return next;

        next.depthLimit = depthLimit;
        next.Focus = Focus;
        next.Selection = Selection;
        var node = SelectedNode is { } previousNode ? next.MatchNode(previousNode) : null;
        if (node is null && Selection is { } selection)
            node = next.FindNode(selection);
        next.NodeId = node?.Id;
        CopyBranches(locallyExpanded, next.locallyExpanded);
        CopyBranches(locallyCollapsed, next.locallyCollapsed);
        return next;

        void CopyBranches(HashSet<string> previous, HashSet<string> target)
        {
            foreach (var id in previous)
                if (next.MatchNode(byId[id]) is { } matched)
                    target.Add(matched.Id);
        }
    }

    private SyntaxNode? MatchNode(SyntaxNode previous)
    {
        if (byId.TryGetValue(previous.Id, out var node) && node.NodeType == previous.NodeType && node.Span == previous.Span)
            return node;
        var exact = bySpecificity.FirstOrDefault(item => item.NodeType == previous.NodeType && item.Span == previous.Span);
        if (exact is not null || !previous.Id.StartsWith("preview-", StringComparison.Ordinal)) return exact;
        // A streamed branch grows as its children arrive. Preserve explicit folds by
        // source anchor, never by its transient row number.
        return bySpecificity.FirstOrDefault(item => item.Head == previous.Head && item.Span.Contains(previous.Span));
    }

    public bool MoveLevel(bool forward)
    {
        var levels = AdjacentLevels();
        if ((forward ? levels.Next : levels.Previous) is not { } next)
            return false;

        SetDepth(next);
        return true;
    }

    public (int? Previous, int? Next) AdjacentLevels()
    {
        var visible = VisibleNodes();
        if (visible.Count == 0)
            return (null, null);

        var ids = visible.Select(node => node.Id).ToHashSet(StringComparer.Ordinal);
        var deepest = 0;
        var shallowest = int.MaxValue;
        // Completed short branches need no alignment. An unfinished shallower branch does.
        foreach (var node in visible)
        {
            var level = Level(node);
            deepest = Math.Max(deepest, level);
            if (level < shallowest && children[node.Id].Any(child => InFocus(child) && !ids.Contains(child.Id)))
                shallowest = level;
        }
        var mixed = shallowest < deepest;
        int? previous = deepest == 0 ? null : mixed ? shallowest : deepest - 1;
        int? next = shallowest == int.MaxValue || visible.Count >= MaximumRenderedRows ? null : mixed ? deepest : deepest + 1;
        return (previous, next);
    }

    public void SetAll(bool expanded) => SetDepth(expanded ? int.MaxValue : 0);

    private void SetDepth(int depth)
    {
        depthLimit = depth;
        locallyExpanded.Clear();
        locallyCollapsed.Clear();
        visibleNodes = null;
    }

    public bool ToggleBranch(string id)
    {
        if (!HasChildren(id))
            return false;

        if (VisibleNodes().Any(node => node.ParentId == id))
        {
            locallyExpanded.Remove(id);
            locallyCollapsed.Add(id);
        }
        else
        {
            locallyCollapsed.Remove(id);
            locallyExpanded.Add(id);
            // Keep the children folded even if a later analysis gives them descendants.
            foreach (var child in children[id])
                locallyCollapsed.Add(child.Id);
        }
        visibleNodes = null;
        return true;
    }

    public bool HasChildren(string id) => children.Contains(id);

    public IReadOnlyList<SyntaxNode> VisibleNodes()
        => visibleNodes ??= BuildVisibleNodes();

    private IReadOnlyList<SyntaxNode> BuildVisibleNodes()
    {
        var result = new List<SyntaxNode>();
        foreach (var node in children[null])
            Visit(node, true);
        return result;

        void Visit(SyntaxNode node, bool locallyVisible)
        {
            if (result.Count >= MaximumRenderedRows || (!locallyVisible && !VisibleByDepth(node)) || !InFocus(node))
                return;

            var index = result.Count;
            result.Add(node);
            if (!locallyCollapsed.Contains(node.Id))
            {
                var showNextLevel = locallyExpanded.Contains(node.Id);
                foreach (var child in children[node.Id])
                    Visit(child, showNextLevel);
            }
            // The junction is a full sentence card until its matrix clauses are visible.
            if (node.IsJunction && result.Count == index + 1)
                result[index] = node with { IsJunction = false };
        }
    }

    private bool InFocus(SyntaxNode node) => Focus is not { } focus || focus.Contains(node.Span) || node.Span.Contains(focus);

    public bool Select(string id)
    {
        if (!byId.TryGetValue(id, out var node) ||
            node.IsJunction && VisibleNodes().Any(item => item.Id == id && item.IsJunction))
            return false;
        Choose(node.Span, node);
        return true;
    }

    public void SelectOriginal(TextSpan span)
    {
        var node = FindNode(span);
        if (span.Length == 0 && node is not null)
            span = node.Span;
        Choose(span, node);
    }

    public bool FocusCurrent(int? originalOffset = null)
    {
        var selection = Selection ?? (originalOffset is { } caret ? new TextSpan(caret, 0) : null);
        var next = FocusScope(SelectedNode, selection);
        if (next.Length == 0)
            return false;
        Focus = next;
        visibleNodes = null;
        return true;
    }

    private TextSpan FocusScope(SyntaxNode? node, TextSpan? selection)
    {
        while (node is not null && node.NodeType is not (SyntaxNodeType.Sentence or SyntaxNodeType.MainClause
               or SyntaxNodeType.SubordinateClause or SyntaxNodeType.CoordinateClause))
            node = Parent(node);

        var segment = Analysis.Segments.Where(item =>
                selection is not { } selected || (selected.Length == 0
                    ? item.Span.Contains(selected.StartOffset)
                    : item.Span.Contains(selected)))
            .MinBy(item => item.Length);
        if (node is not null && (segment is null || node.Length <= segment.Length))
            return node.Span;
        return segment?.Span ?? selection ?? new TextSpan(0, Analysis.OriginalText.Length);
    }

    public bool ClearFocus()
    {
        if (Focus is null)
            return false;
        Focus = null;
        visibleNodes = null;
        return true;
    }

    private bool VisibleByDepth(SyntaxNode node) => depthLimit is { } depth ? Level(node) <= depth :
        !HasJunctionAncestor(node) && node.Depth <= 2 && node.NodeType is (SyntaxNodeType.Sentence or SyntaxNodeType.MainClause or
            SyntaxNodeType.Subject or SyntaxNodeType.Predicate or SyntaxNodeType.DirectObject or
            SyntaxNodeType.IndirectObject or SyntaxNodeType.Complement or SyntaxNodeType.Adverbial);

    private SyntaxNode? Parent(SyntaxNode node) => node.ParentId is not null ? byId.GetValueOrDefault(node.ParentId) : null;

    internal int Level(SyntaxNode node) => node.Depth;

    private bool HasJunctionAncestor(SyntaxNode node)
    {
        if (hasJunction)
            for (var parent = Parent(node); parent is not null; parent = Parent(parent))
                if (parent.IsJunction) return true;
        return false;
    }

    private SyntaxNode? FindNode(TextSpan span) => bySpecificity.FirstOrDefault(node =>
        span.Length == 0 ? node.Span.Contains(span.StartOffset) : node.Span.Contains(span));

    internal SyntaxNode? NodeAt(int offset) => FindNode(new TextSpan(offset, 0));
    internal SyntaxNode? NodeById(string? id) => id is not null ? byId.GetValueOrDefault(id) : null;

    private void Choose(TextSpan span, SyntaxNode? node)
    {
        Selection = span.Length > 0 ? span : null;
        NodeId = node?.Id;
        if (Focus is { } focus && span.Length > 0 && !focus.Contains(span) && !span.Contains(focus))
        {
            Focus = FocusScope(node, span);
            visibleNodes = null;
        }
        // A selection originating outside the tree reveals its path in all structural views.
        for (var child = node; child is not null && Parent(child) is { } parent; child = parent)
        {
            var opened = locallyCollapsed.Remove(parent.Id);
            if (!VisibleByDepth(child))
                opened |= locallyExpanded.Add(parent.Id);
            if (opened)
                visibleNodes = null;
        }
    }
}
