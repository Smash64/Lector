using System.Text.Json.Serialization;

namespace Lector.Core.SentenceStudio;

/// <summary>A half-open range in the unchanged original .NET string, in UTF-16 code units.</summary>
public readonly record struct TextSpan(int StartOffset, int Length)
{
    public int EndOffset => checked(StartOffset + Length);
    public bool Contains(int offset) => StartOffset <= offset && offset < EndOffset;
    public bool Contains(TextSpan other) => StartOffset <= other.StartOffset && other.EndOffset <= EndOffset;
    public bool Overlaps(TextSpan other) => StartOffset < other.EndOffset && other.StartOffset < EndOffset;
}

public enum SyntaxNodeType
{
    Sentence, MainClause, SubordinateClause, CoordinateClause, NounPhrase, VerbPhrase, AdjectivePhrase,
    AdverbPhrase, PrepositionalPhrase, Subject, Predicate, DirectObject, IndirectObject, Complement,
    Attribute, Adverbial, Apposition, Modifier, Parenthetical, Other
}

public enum SegmentType { Sentence, Fragment, MainClause, SubordinateClause, CoordinateClause, Other }

public enum AnnotationType { Semantic, Discourse, Rhetorical, Contextual, Literary, Cultural, Stylistic, Translation, Vocabulary }

public sealed record SentenceAnalysis(string OriginalText)
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string? Language { get; init; }
    public string? Translation { get; init; }
    public IReadOnlyList<SentenceSegment> Segments { get; init; } = [];
    public IReadOnlyList<SyntaxNode> Nodes { get; init; } = [];
    public IReadOnlyList<WordToken> Tokens { get; init; } = [];
    public IReadOnlyList<DependencyEdge> Dependencies { get; init; } = [];
    public IReadOnlyList<Annotation> Annotations { get; init; } = [];
    public AnalysisMetadata Metadata { get; init; } = new();
    public string? LegacyText { get; init; }
}

public abstract record LocatedAnalysisItem(string Id, [property: JsonIgnore] TextSpan Span)
{
    public int StartOffset { get => Span.StartOffset; init => Span = Span with { StartOffset = value }; }
    public int Length { get => Span.Length; init => Span = Span with { Length = value }; }
    public string Text { get; init; } = "";
}

public sealed record SentenceSegment(string Id, TextSpan Span) : LocatedAnalysisItem(Id, Span)
{
    public SegmentType SegmentType { get; init; } = SegmentType.Sentence;
    public string? ParentId { get; init; }
    public IReadOnlyList<string> ChildIds { get; init; } = [];
    public string? Translation { get; init; }
}

public sealed record SyntaxNode(string Id, TextSpan Span, SyntaxNodeType NodeType) : LocatedAnalysisItem(Id, Span)
{
    public string? ParentId { get; init; }
    public IReadOnlyList<string> ChildIds { get; init; } = [];
    public string? GrammaticalFunction { get; init; }
    public string Label { get; init; } = "";
    // Source-aligned grammatical spine shown when this node's children are visible.
    public string? Head { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsJunction { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsModifierGroup { get; init; }
    public string? Explanation { get; init; }
    public string? Summary { get; init; }
    public string? Translation { get; init; }
    public int Depth { get; init; }
    public double? Confidence { get; init; }
    public bool IsOptional { get; init; }
    public string? Source { get; init; }
}

public sealed record WordToken(string Id, TextSpan Span) : LocatedAnalysisItem(Id, Span)
{
    public string? Lemma { get; init; }
    public string? PartOfSpeech { get; init; }
    public IReadOnlyDictionary<string, string> Morphology { get; init; } = new Dictionary<string, string>();
    public string? SentenceId { get; init; }
    public string? SyntaxNodeId { get; init; }
    public string? Translation { get; init; }
    public string? Explanation { get; init; }
}

public sealed record DependencyEdge(string Id, string HeadTokenId, string DependentTokenId, string Relation)
{
    public string? Explanation { get; init; }
    public double? Confidence { get; init; }
}

public sealed record Annotation(string Id, AnnotationType Type, string Content)
{
    public string? TargetNodeId { get; init; }
    public string? TargetTokenId { get; init; }
    public string? Title { get; init; }
    public string? Explanation { get; init; }
    public string? Language { get; init; }
    public string? Source { get; init; }
    public double? Confidence { get; init; }
}

public sealed record AnalysisMetadata
{
    public string? AnalysisProvider { get; init; }
    public string? Model { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public string Version { get; init; } = "2";
    public string? Language { get; init; }
    public string? Completeness { get; init; }
    public double? Confidence { get; init; }
    public string ValidationStatus { get; init; } = "Unvalidated";
}

public sealed record SentenceAnalysisValidation(SentenceAnalysis Analysis, IReadOnlyList<string> Issues);
