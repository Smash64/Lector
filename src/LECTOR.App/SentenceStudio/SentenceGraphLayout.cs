#if WINDOWS
using System.Windows;
#else
using Avalonia;
#endif

namespace Lector.App.SentenceStudio;

internal sealed record SentenceGraphNode(string Id, string Label, string Text,
    double Width, double Height, string? ParentId = null, bool HasChildren = false, bool Collapsed = false,
    bool IsJunction = false);

internal sealed record PlacedSentenceNode(SentenceGraphNode Node, Rect Bounds);
internal sealed record PlacedSentenceEdge(string From, string To, Point Start, Point First, Point Second, Point End);
internal sealed record SentenceGraphLayoutResult(Size Size, IReadOnlyList<PlacedSentenceNode> Nodes,
    IReadOnlyList<PlacedSentenceEdge> Edges);

internal static class SentenceGraphLayout
{
    private const double Padding = 20;

    internal static SentenceGraphLayoutResult Tree(IReadOnlyList<SentenceGraphNode> input, bool compact)
    {
        if (input.Count == 0)
            return new(new Size(0, 0), [], []);

        var siblingGap = compact ? 15 : 25;
        var levelGap = compact ? 32 : 46;
        var lookup = input.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var children = input.Where(node => node.ParentId is not null && lookup.ContainsKey(node.ParentId))
            .ToLookup(node => node.ParentId!, StringComparer.Ordinal);
        var roots = input.Where(node => node.ParentId is null || !lookup.ContainsKey(node.ParentId)).ToArray();
        var branchHeights = new Dictionary<string, double>(StringComparer.Ordinal);
        var columnWidths = new List<double>();

        foreach (var root in roots)
            Measure(root, 0);

        var columnStarts = new double[columnWidths.Count];
        var right = Padding;
        for (var i = 0; i < columnStarts.Length; i++)
        {
            columnStarts[i] = right;
            right += columnWidths[i] + levelGap;
        }

        var nodes = new List<PlacedSentenceNode>(input.Count);
        var lines = new List<PlacedSentenceEdge>();
        var bottom = Padding;
        foreach (var root in roots)
        {
            Position(root, 0, bottom, parent: null, parentCenter: 0);
            bottom += branchHeights[root.Id] + siblingGap;
        }

        var extent = new Size(right - levelGap + Padding, bottom - siblingGap + Padding);
        return new(extent, nodes, lines);

        double Measure(SentenceGraphNode node, int depth)
        {
            if (depth == columnWidths.Count)
                columnWidths.Add(node.Width);
            else
                columnWidths[depth] = Math.Max(columnWidths[depth], node.Width);
            var childHeight = 0d;
            foreach (var child in children[node.Id])
                childHeight += Measure(child, depth + 1) + siblingGap;
            return branchHeights[node.Id] = Math.Max(node.Height, childHeight - siblingGap);
        }

        void Position(SentenceGraphNode node, int depth, double start, SentenceGraphNode? parent, double parentCenter)
        {
            var center = start + branchHeights[node.Id] / 2;
            var left = columnStarts[depth];
            nodes.Add(new(node, new Rect(left, center - node.Height / 2, node.Width, node.Height)));
            if (parent is not null)
            {
                var parentRight = columnStarts[depth - 1] + parent.Width;
                var bend = (parentRight + left) / 2;
                lines.Add(new(parent.Id, node.Id, new(parentRight, parentCenter), new(bend, parentCenter), new(bend, center), new(left, center)));
            }
            var childList = children[node.Id];
            var childrenHeight = childList.Sum(child => branchHeights[child.Id] + siblingGap) - siblingGap;
            var next = center - childrenHeight / 2;
            foreach (var child in childList)
            {
                Position(child, depth + 1, next, node, center);
                next += branchHeights[child.Id] + siblingGap;
            }
        }
    }
}
