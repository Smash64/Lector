using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Lector.Core.SentenceStudio;

internal static class SentenceForest
{
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { type =>
        {
            if (typeof(LocatedAnalysisItem).IsAssignableFrom(type.Type))
                foreach (var property in type.Properties)
                    if (property.Name == "text") property.ShouldSerialize = (_, _) => false;
        } } }
    };

    internal static SentenceAnalysisResult Combine(string source, IReadOnlyList<TextSpan> spans, SentenceAnalysisResult[] parts, SentencePlan? plan = null)
    {
        var nodes = new List<SyntaxNode>();
        var segments = new List<SentenceSegment>();
        var tokens = new List<WordToken>();
        var edges = new List<DependencyEdge>();
        var notes = new List<Annotation>();
        var issues = new HashSet<string>();
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i].Result;
            issues.UnionWith(part.Issues);
            var a = part.Analysis;
            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            string Id(string id)
            {
                if (!names.TryGetValue(id, out var mapped))
                    names.Add(id, mapped = $"s{i + 1}-{names.Count + 1}");
                return mapped;
            }
            string? Reference(string? id) => id is null ? null : Id(id);
            TextSpan Shift(TextSpan span) => new(spans[i].StartOffset + span.StartOffset, span.Length);
            var roots = a.Nodes.Where(n => n.ParentId is null).ToArray();
            string? sentenceRoot = null;
            if (roots.Length > 1 || roots[0].Span != new TextSpan(0, spans[i].Length))
            {
                sentenceRoot = $"s{i + 1}";
                nodes.Add(new(sentenceRoot, spans[i], SyntaxNodeType.Sentence) { ChildIds = roots.Select(n => Id(n.Id)).ToArray() });
            }
            nodes.AddRange(a.Nodes.Select(n => n with { Id = Id(n.Id), Span = Shift(n.Span), ParentId = Reference(n.ParentId) ?? sentenceRoot, ChildIds = n.ChildIds.Select(Id).ToArray() }));
            segments.AddRange(a.Segments.Select(s => s with { Id = Id(s.Id), Span = Shift(s.Span), ParentId = Reference(s.ParentId), ChildIds = s.ChildIds.Select(Id).ToArray() }));
            tokens.AddRange(a.Tokens.Select(t => t with { Id = Id(t.Id), Span = Shift(t.Span), SentenceId = Reference(t.SentenceId), SyntaxNodeId = Reference(t.SyntaxNodeId) }));
            edges.AddRange(a.Dependencies.Select(e => e with { Id = Id(e.Id), HeadTokenId = Id(e.HeadTokenId), DependentTokenId = Id(e.DependentTokenId) }));
            notes.AddRange(a.Annotations.Select(n => n with { Id = Id(n.Id), TargetNodeId = Reference(n.TargetNodeId), TargetTokenId = Reference(n.TargetTokenId) }));
        }
        if (plan is not null)
        {
            // The matrix governs the enumerated facts. Only genuinely coordinated
            // clauses get a junction. Rebuild child references after reparenting.
            var whole = new TextSpan(0, source.Length);
            var rootId = plan.Coordinated ? "junction" : nodes[0].Id;
            for (var i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (n.ParentId is not null) continue;
                if (n.Id == rootId)
                    nodes[i] = n with { Span = whole, Text = source, ChildIds = [] };
                else
                    nodes[i] = n with { ParentId = rootId, NodeType = !plan.Coordinated ? SyntaxNodeType.Apposition :
                        i == 0 ? SyntaxNodeType.MainClause : SyntaxNodeType.CoordinateClause };
            }
            if (plan.Coordinated)
                nodes.Insert(0, new(rootId, whole, SyntaxNodeType.Sentence) { IsJunction = true });
            segments = [new(rootId, whole)];
            tokens = tokens.Select(t => t with { SentenceId = rootId }).ToList();
        }
        var first = parts[0].Result.Analysis;
        var language = parts.All(p => p.Result.Analysis.Language == first.Language) ? first.Language : "mul";
        var checkedForest = SentenceAnalysisValidator.Validate(new SentenceAnalysis(source)
        {
            Language = language, Metadata = first.Metadata with { Language = language },
            Segments = segments, Nodes = nodes, Tokens = tokens, Dependencies = edges, Annotations = notes,
            Translation = parts.All(p => p.Result.Analysis.Translation is not null)
                ? string.Join(" ", parts.Select(p => p.Result.Analysis.Translation)) : null
        });
        if (checkedForest.Issues.Count > 0)
            throw new InvalidDataException("Invalid combined structure: " + string.Join(", ", checkedForest.Issues));
        var analysis = checkedForest.Analysis;
        if (issues.Count > 0) analysis = analysis with { Metadata = analysis.Metadata with { ValidationStatus = "Partial" } };
        var raw = JsonSerializer.Serialize(analysis, Format);
        if (raw.Length > SentenceAnalysisService.MaximumResponseLength)
            throw new InvalidDataException("The combined sentence analysis exceeded its limit.");
        return new(new(analysis, issues.ToArray()), raw);
    }
}
