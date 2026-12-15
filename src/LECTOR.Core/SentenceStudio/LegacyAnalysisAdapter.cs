using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace Lector.Core.SentenceStudio;

/// <summary>Accepts the Studio JSON contract and conservatively imports older text, ASCII and Markdown replies.</summary>
public static partial class LegacyAnalysisAdapter
{
    public const int MaximumResponseLength = 512_000;
    private const int MaximumLegacyLines = 320;
    private static readonly JsonSerializerOptions IdentifierFormat = new()
    {
        Converters = { new IdentifierConverter() }
    };
    private static readonly JsonSerializerOptions WireFormat = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { ConfigureIdentifiers } },
        MaxDepth = 48
    };

    private static readonly IReadOnlyDictionary<string, SyntaxNodeType> LegacyLabels =
        new Dictionary<string, SyntaxNodeType>(StringComparer.OrdinalIgnoreCase)
        {
            ["main clause"] = SyntaxNodeType.MainClause, ["proposition principale"] = SyntaxNodeType.MainClause,
            ["主句"] = SyntaxNodeType.MainClause,
            ["relative clause"] = SyntaxNodeType.SubordinateClause, ["subordinate clause"] = SyntaxNodeType.SubordinateClause,
            ["relative"] = SyntaxNodeType.SubordinateClause, ["proposition relative"] = SyntaxNodeType.SubordinateClause,
            ["从句"] = SyntaxNodeType.SubordinateClause, ["关系从句"] = SyntaxNodeType.SubordinateClause,
            ["coordinate clause"] = SyntaxNodeType.CoordinateClause, ["proposition coordonnée"] = SyntaxNodeType.CoordinateClause,
            ["并列分句"] = SyntaxNodeType.CoordinateClause,
            ["subject"] = SyntaxNodeType.Subject, ["sujet"] = SyntaxNodeType.Subject, ["主语"] = SyntaxNodeType.Subject,
            ["verb"] = SyntaxNodeType.Predicate, ["verbe"] = SyntaxNodeType.Predicate, ["predicate"] = SyntaxNodeType.Predicate,
            ["prédicat"] = SyntaxNodeType.Predicate, ["动词"] = SyntaxNodeType.Predicate, ["谓语"] = SyntaxNodeType.Predicate,
            ["direct object"] = SyntaxNodeType.DirectObject, ["cod"] = SyntaxNodeType.DirectObject,
            ["objet direct"] = SyntaxNodeType.DirectObject, ["直接宾语"] = SyntaxNodeType.DirectObject,
            ["indirect object"] = SyntaxNodeType.IndirectObject, ["coi"] = SyntaxNodeType.IndirectObject,
            ["间接宾语"] = SyntaxNodeType.IndirectObject,
            ["place complement"] = SyntaxNodeType.Complement, ["complement"] = SyntaxNodeType.Complement,
            ["complément de lieu"] = SyntaxNodeType.Complement, ["地点补语"] = SyntaxNodeType.Complement,
            ["time adverbial"] = SyntaxNodeType.Adverbial, ["adverbial"] = SyntaxNodeType.Adverbial,
            ["complément de temps"] = SyntaxNodeType.Adverbial, ["时间状语"] = SyntaxNodeType.Adverbial,
            ["地点状语"] = SyntaxNodeType.Adverbial, ["状语"] = SyntaxNodeType.Adverbial,
            ["noun phrase"] = SyntaxNodeType.NounPhrase, ["groupe nominal"] = SyntaxNodeType.NounPhrase,
            ["名词短语"] = SyntaxNodeType.NounPhrase,
            ["apposition"] = SyntaxNodeType.Apposition, ["同位语"] = SyntaxNodeType.Apposition,
            ["parenthetical"] = SyntaxNodeType.Parenthetical, ["incise"] = SyntaxNodeType.Parenthetical,
            ["插入语"] = SyntaxNodeType.Parenthetical
        };

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+(?:['’\-][\p{L}\p{M}\p{N}]+)*", RegexOptions.CultureInvariant)]
    private static partial Regex WordPattern();

    public static SentenceAnalysisValidation Convert(string originalText, string analysisText,
        string? language = null, string? provider = null, string? model = null) =>
        Convert(originalText, analysisText, language, provider, model, compactQuotes: true);

    internal static SentenceAnalysisValidation Convert(string originalText, string analysisText,
        string? language, string? provider, string? model, bool compactQuotes,
        SentenceOutlineReader.LiveRows? live = null)
    {
        ArgumentNullException.ThrowIfNull(originalText);
        ArgumentNullException.ThrowIfNull(analysisText);
        var issues = new HashSet<string>(StringComparer.Ordinal);
        var legacyText = analysisText;
        if (legacyText.Length > MaximumResponseLength)
        {
            var limit = MaximumResponseLength - (char.IsHighSurrogate(legacyText[MaximumResponseLength - 1]) ? 1 : 0);
            legacyText = legacyText[..limit];
            issues.Add("response:limit");
        }

        var analysis = new SentenceAnalysis(originalText)
        {
            Language = language,
            Metadata = new AnalysisMetadata { AnalysisProvider = provider ?? "Legacy", Model = model, Language = language },
            LegacyText = string.IsNullOrWhiteSpace(legacyText) ? null : legacyText
        };
        if (originalText.Length > SentenceAnalysisValidator.MaximumSourceLength)
            return JoinIssues(SentenceAnalysisValidator.Validate(analysis), issues);

        // A clean stream already contains the parsed outline. Always run final sibling alignment
        // and validation; noncanonical responses take the original import path.
        if (live?.Finish(analysis, issues) is { } parsed)
            return JoinIssues(SentenceAnalysisValidator.Validate(parsed), issues);

        if (!SentenceOutlineReader.TryReadLines(analysis, legacyText, issues, compactQuotes, out var structured) &&
            !TryReadJson(analysis, legacyText, issues, out structured))
        {
            issues.Add("response:legacy");
            structured = FromLegacy(analysis, legacyText);
        }
        return JoinIssues(SentenceAnalysisValidator.Validate(structured), issues);
    }

    private static SentenceAnalysisValidation JoinIssues(SentenceAnalysisValidation result, HashSet<string> parserIssues)
    {
        if (parserIssues.Count == 0)
            return result;

        parserIssues.UnionWith(result.Issues);
        return new(result.Analysis with { Metadata = result.Analysis.Metadata with { ValidationStatus = "Partial" } },
            parserIssues.ToArray());
    }

    private static bool TryReadJson(SentenceAnalysis analysis, string payload, HashSet<string> issues, out SentenceAnalysis result)
    {
        result = analysis;
        var json = SelectJson(payload);
        if (json is null)
            return false;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 48 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (ReadString(root, "originalText") is { } echoed && !string.Equals(echoed, analysis.OriginalText, StringComparison.Ordinal))
                issues.Add("source:echo-mismatch");

            var language = ReadString(root, "language") ?? analysis.Language;
            var metadata = analysis.Metadata;
            if (root.TryGetProperty("metadata", out var encoded) && encoded.ValueKind == JsonValueKind.Object)
            {
                metadata = metadata with
                {
                    AnalysisProvider = metadata.AnalysisProvider == "Legacy"
                        ? ReadString(encoded, "analysisProvider") ?? "Structured JSON" : metadata.AnalysisProvider,
                    Model = metadata.Model ?? ReadString(encoded, "model"),
                    Confidence = encoded.TryGetProperty("confidence", out var value) && value.ValueKind == JsonValueKind.Number &&
                        value.TryGetDouble(out var confidence) ? confidence : null,
                    Completeness = ReadString(encoded, "completeness")
                };
            }
            else if (metadata.AnalysisProvider == "Legacy")
                metadata = metadata with { AnalysisProvider = "Structured JSON" };

            result = analysis with
            {
                Id = ReadRootId(root) is { Length: > 0 and <= 100 } id ? id : analysis.Id,
                Language = language,
                Translation = ReadString(root, "translation"),
                Segments = ReadItems<SentenceSegment>(root, "segments", issues, ReadSegmentRow),
                Nodes = root.TryGetProperty("outline", out var outline)
                    ? SentenceOutlineReader.Read(analysis.OriginalText, outline, issues)
                    : ReadItems<SyntaxNode>(root, "nodes", issues, ReadNodeRow),
                Tokens = ReadItems<WordToken>(root, "tokens", issues),
                Dependencies = ReadItems<DependencyEdge>(root, "dependencies", issues),
                Annotations = ReadItems<Annotation>(root, "annotations", issues),
                Metadata = metadata with { Language = language }
            };
            return true;
        }
        catch (JsonException)
        {
            issues.Add("response:invalid-json");
            return false;
        }
    }

    private static string? SelectJson(string payload)
    {
        var trimmed = payload.Trim();
        if (trimmed.StartsWith('{'))
            return trimmed;
        var fence = trimmed.IndexOf("```json", StringComparison.OrdinalIgnoreCase);
        if (fence < 0 && trimmed.StartsWith("```", StringComparison.Ordinal) &&
            trimmed.Length > 3 && (trimmed[3] is '\r' or '\n'))
            fence = 0;
        if (fence < 0)
            return null;
        var start = trimmed.IndexOf('\n', fence);
        if (start < 0)
            return null;
        var end = trimmed.IndexOf("```", start + 1, StringComparison.Ordinal);
        return end > start ? trimmed[(start + 1)..end].Trim() : null;
    }

    private static string? ReadString(JsonElement parent, string property) =>
        parent.TryGetProperty(property, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static string? ReadRootId(JsonElement root) => root.TryGetProperty("id", out var id) ? ReadIdentifier(id) : null;

    private static string? ReadIdentifier(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number when value.TryGetInt64(out var number) => number.ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    private static void ConfigureIdentifiers(JsonTypeInfo type)
    {
        foreach (var property in type.Properties)
        {
            if (property.Name is "id" or "parentId" or "sentenceId" or "syntaxNodeId" or
                "headTokenId" or "dependentTokenId" or "targetNodeId" or "targetTokenId")
                property.CustomConverter = IdentifierFormat.GetConverter(typeof(string));
            else if (property.Name == "childIds")
                property.CustomConverter = new IdentifierListConverter();
        }
    }

    private sealed class IdentifierConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
                return reader.GetString();
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var number))
                return number.ToString(CultureInfo.InvariantCulture);
            throw new JsonException("An identifier must be a string or an integer.");
        }

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }

    private sealed class IdentifierListConverter : JsonConverter<IReadOnlyList<string>>
    {
        public override IReadOnlyList<string>? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            JsonSerializer.Deserialize<IReadOnlyList<string>>(ref reader, IdentifierFormat);

        public override void Write(Utf8JsonWriter writer, IReadOnlyList<string> value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, IdentifierFormat);
    }

    private static IReadOnlyList<T> ReadItems<T>(JsonElement parent, string property, HashSet<string> issues,
        Func<JsonElement, T?>? readRow = null) where T : class
    {
        if (!parent.TryGetProperty(property, out var layer) || layer.ValueKind == JsonValueKind.Null)
            return [];
        if (layer.ValueKind != JsonValueKind.Array)
        {
            issues.Add(property + ":invalid-array");
            return [];
        }

        var list = new List<T>();
        var limit = SentenceAnalysisValidator.MaximumItemsPerLayer;
        if (layer.GetArrayLength() > limit)
            issues.Add(property + ":limit");
        foreach (var item in layer.EnumerateArray().Take(limit))
        {
            if (item.ValueKind == JsonValueKind.Array && readRow is not null)
            {
                if (readRow(item) is { } row)
                    list.Add(row);
                else
                    issues.Add(property + ":invalid-json-item");
                continue;
            }

            if (item.ValueKind != JsonValueKind.Object || !RequiredFields<T>(item))
            {
                issues.Add(property + ":missing-fields");
                continue;
            }
            try
            {
                if (item.Deserialize<T>(WireFormat) is { } parsed)
                    list.Add(parsed);
                else
                    issues.Add(property + ":invalid-json-item");
            }
            catch (JsonException) { issues.Add(property + ":invalid-json-item"); }
        }
        return list;
    }

    private static SyntaxNode? ReadNodeRow(JsonElement row)
    {
        if (row.GetArrayLength() is not (5 or 6) || ReadIdentifier(row[0]) is not { } id ||
            !TryReadType(row[2], out SyntaxNodeType type) || !TryReadSpan(row[3], row[4], out var span))
            return null;

        var parentId = ReadIdentifier(row[1]);
        if (row[1].ValueKind != JsonValueKind.Null && parentId is null)
            return null;
        var label = row.GetArrayLength() == 6 && row[5].ValueKind == JsonValueKind.String ? row[5].GetString() : null;
        return new SyntaxNode(id, span, type) { ParentId = parentId, Label = label ?? "" };
    }

    private static SentenceSegment? ReadSegmentRow(JsonElement row)
    {
        if (row.GetArrayLength() != 4 || ReadIdentifier(row[0]) is not { } id ||
            !TryReadSpan(row[1], row[2], out var span) || !TryReadType(row[3], out SegmentType type))
            return null;
        return new SentenceSegment(id, span) { SegmentType = type };
    }

    private static bool TryReadSpan(JsonElement first, JsonElement last, out TextSpan span)
    {
        if (first.ValueKind == JsonValueKind.Number && first.TryGetInt32(out var start) && start >= 0 &&
            last.ValueKind == JsonValueKind.Number && last.TryGetInt32(out var end) && end > start)
        {
            span = new TextSpan(start, end - start);
            return true;
        }
        span = default;
        return false;
    }

    private static bool TryReadType<T>(JsonElement value, out T type) where T : struct, Enum
    {
        type = default;
        return value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } name &&
            char.IsLetter(name[0]) && !name.Contains(',') && Enum.TryParse(name, ignoreCase: true, out type) && Enum.IsDefined(type);
    }

    private static bool RequiredFields<T>(JsonElement item)
    {
        var type = typeof(T);
        if (typeof(LocatedAnalysisItem).IsAssignableFrom(type) &&
            (!item.TryGetProperty("startOffset", out _) || !item.TryGetProperty("length", out _)))
            return false;
        if (type == typeof(SyntaxNode))
            return item.TryGetProperty("nodeType", out _);
        if (type == typeof(SentenceSegment))
            return item.TryGetProperty("segmentType", out _);
        return type != typeof(Annotation) || item.TryGetProperty("type", out _);
    }

    private static SentenceAnalysis FromLegacy(SentenceAnalysis analysis, string payload)
    {
        var original = analysis.OriginalText;
        if (original.Length == 0)
            return analysis;

        var whole = new TextSpan(0, original.Length);
        var nodes = new List<SyntaxNode>();
        var known = new HashSet<(SyntaxNodeType Type, TextSpan Span)>();
        foreach (var line in payload.ReplaceLineEndings("\n").Split('\n').Take(MaximumLegacyLines))
        {
            var text = line.TrimStart(' ', '\t', '│', '├', '└', '─', '-', '+', '|', '*', '`');
            var split = text.IndexOfAny([':', '：']);
            if (split <= 0)
                continue;
            var label = text[..split].Trim().Trim('*', '`');
            var excerpt = text[(split + 1)..].Trim().Trim('*', '`', '"', '“', '”', '«', '»').Trim();
            if (!LegacyLabels.TryGetValue(label, out var type) || FindUnique(original, excerpt) is not { } location ||
                !known.Add((type, location)))
                continue;

            nodes.Add(new SyntaxNode($"legacy-node-{nodes.Count + 1}", location, type)
            { Label = label, ParentId = "legacy-sentence", Source = "Legacy", Text = excerpt });
        }
        if (nodes.Count > 0)
            nodes.Insert(0, new SyntaxNode("legacy-sentence", whole, SyntaxNodeType.Sentence) { Source = "Legacy" });

        var lexical = new List<WordToken>();
        foreach (var match in WordPattern().EnumerateMatches(original))
        {
            if (lexical.Count == SentenceAnalysisValidator.MaximumItemsPerLayer)
                break;
            lexical.Add(new WordToken($"legacy-token-{lexical.Count + 1}", new TextSpan(match.Index, match.Length))
                { SentenceId = "legacy-source" });
        }
        return analysis with
        {
            Segments = [new SentenceSegment("legacy-source", whole) { SegmentType = SegmentType.Fragment }],
            Nodes = nodes,
            Tokens = lexical,
            Metadata = analysis.Metadata with { Completeness = "Legacy import" }
        };
    }

    private static TextSpan? FindUnique(string source, string excerpt)
    {
        if (excerpt.Length == 0)
            return null;

        var start = source.IndexOf(excerpt, StringComparison.Ordinal);
        if (start < 0 || source.IndexOf(excerpt, start + 1, StringComparison.Ordinal) >= 0)
            return null;
        var end = start + excerpt.Length;
        if ((start > 0 && char.IsLetterOrDigit(source[start - 1]) && char.IsLetterOrDigit(source[start])) ||
            (end < source.Length && char.IsLetterOrDigit(source[end - 1]) && char.IsLetterOrDigit(source[end])))
            return null;
        return new TextSpan(start, excerpt.Length);
    }
}
