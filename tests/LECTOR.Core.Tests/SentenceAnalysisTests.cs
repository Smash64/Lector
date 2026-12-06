using Lector.Core.SentenceStudio;

namespace Lector.Core.Tests;

public sealed class SentenceAnalysisTests
{
    [Theory]
    [InlineData("qui … nous enchantent", true)]
    [InlineData("– parlent –", true)]
    [InlineData("nous … parlent", false)]
    [InlineData("ailleurs", false)]
    [InlineData("chant", false)]
    [InlineData("inconnu", false)]
    [InlineData("…", false)]
    public void StoredSpineMustQuoteItsOwnNodeInReadingOrder(string head, bool valid)
    {
        const string clause = "qui – parlent – nous enchantent";
        const string source = clause + " ailleurs.";
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            nodes = new[] { new { id = "clause", nodeType = "SubordinateClause", startOffset = 0, length = clause.Length, head } }
        });
        var result = LegacyAnalysisAdapter.Convert(source, json);
        var node = Assert.Single(result.Analysis.Nodes);
        Assert.Equal(clause, node.Text);
        Assert.Equal(valid ? head : null, node.Head);
        Assert.Equal(!valid, result.Issues.Contains("nodes:head-mismatch"));
    }

    [Fact]
    public void StructuredProustSentenceUsesExactSpansAndKeepsInterpretationSeparate()
    {
        const string original = "Toute la journée, je la passais dans ma chambre.";
        const string response = """
            {"language":"fr","translation":"I spent the whole day in my room.",
             "segments":[{"id":"s1","startOffset":0,"length":48,"segmentType":"sentence"}],
             "nodes":[{"id":"sentence","startOffset":0,"length":48,"nodeType":"sentence"},
                      {"id":"main","startOffset":18,"length":29,"nodeType":"mainClause","parentId":"sentence"},
                      {"id":"time","startOffset":0,"length":16,"nodeType":"adverbial","parentId":"sentence"},
                      {"id":"subj","startOffset":18,"length":2,"nodeType":"subject","parentId":"main"},
                      {"id":"obj","startOffset":21,"length":2,"nodeType":"directObject","parentId":"main"},
                      {"id":"verb","startOffset":24,"length":7,"nodeType":"predicate","parentId":"main"},
                      {"id":"place","startOffset":32,"length":15,"nodeType":"complement","parentId":"main"}],
             "tokens":[{"id":"je","startOffset":18,"length":2,"sentenceId":"s1","syntaxNodeId":"subj"},
                       {"id":"verb","startOffset":24,"length":7,"lemma":"passer","partOfSpeech":"Verb",
                        "morphology":{"Tense":"Imparfait"},"sentenceId":"s1","syntaxNodeId":"verb"},
                       {"id":"article-la","startOffset":6,"length":2},{"id":"object-la","startOffset":21,"length":2}],
             "dependencies":[{"id":"edge","headTokenId":"verb","dependentTokenId":"je","relation":"nsubj"}],
             "annotations":[{"id":"r1","type":"rhetorical","targetNodeId":"time","content":"Temporal framing"}]}
            """;

        var result = LegacyAnalysisAdapter.Convert(original, response, provider: "ChatGPT", model: "fixture");

        Assert.Empty(result.Issues);
        var analysis = result.Analysis;
        Assert.Equal(original, analysis.OriginalText);
        Assert.Equal("fr", analysis.Language);
        Assert.Equal("fixture", analysis.Metadata.Model);
        Assert.Equal("Validated", analysis.Metadata.ValidationStatus);
        Assert.Equal(new[] { "subj", "obj", "verb", "place" }, analysis.Nodes.Single(node => node.Id == "main").ChildIds);
        Assert.Equal(2, analysis.Nodes.Single(node => node.Id == "obj").Depth);
        Assert.Equal("dans ma chambre", analysis.Nodes.Single(node => node.Id == "place").Text);
        Assert.Equal(new[] { 6, 21 }, analysis.Tokens.Where(token => token.Text == "la").Select(token => token.StartOffset));
        Assert.Equal("Imparfait", analysis.Tokens.Single(token => token.Id == "verb").Morphology["Tense"]);
        Assert.Equal("nsubj", Assert.Single(analysis.Dependencies).Relation);
        Assert.Equal(AnnotationType.Rhetorical, Assert.Single(analysis.Annotations).Type);
    }

    [Fact]
    public void StructuredLongProustReplyAcceptsIntegerAndStringIdentifiersTogether()
    {
        var original = """
            Toute la journée, dans cette demeure un peu trop campagne qui
            n'avait l'air que d'un lieu de sieste entre deux promenades ou pendant
            l'averse, une de ces demeures où chaque salon a l'air d'un cabinet de
            verdure, et où sur la tenture des chambres les roses du jardin dans l'une,
            les oiseaux des arbres dans l'autre, vous ont rejoints et vous tiennent
            compagnie, – isolés du moins – car c'étaient de vieilles tentures où
            chaque rose était assez séparée pour qu'on eût pu si elle avait été
            vivante la cueillir, chaque oiseau le mettre en cage et l'apprivoiser, sans
            rien de ces grandes décorations des chambres d'aujourd'hui où sur un
            fond d'argent, tous les pommiers de Normandie sont venus se profiler en
            style japonais pour halluciner les heures que vous passez au lit ; toute la
            journée, je la passais dans ma chambre qui donnait sur les belles
            verdures du parc et les lilas de l'entrée, les feuilles vertes des grands
            arbres au bord de l'eau, étincelants de soleil, et la forêt de Méséglise.
            """.ReplaceLineEndings("\r\n");
        const string response = """
            {"id":50,"language":"fr",
             "segments":[{"id":1,"startOffset":0,"length":1006,"segmentType":"Sentence","childIds":[2,"s-main"]},
                         {"id":2,"startOffset":0,"length":778,"segmentType":"Fragment","parentId":"1"},
                         {"id":"s-main","startOffset":781,"length":224,"segmentType":"MainClause","parentId":1}],
             "nodes":[{"id":1,"parentId":null,"nodeType":"Sentence","startOffset":0,"length":1006,"childIds":[2,"3",8]},
                      {"id":2,"parentId":"1","nodeType":"Adverbial","startOffset":0,"length":16,"text":"Toute la journée"},
                      {"id":3,"parentId":1,"nodeType":"Adverbial","startOffset":18,"length":760,"childIds":[4,"5"]},
                      {"id":4,"parentId":"3","nodeType":"SubordinateClause","startOffset":58,"length":85},
                      {"id":"5","parentId":3,"nodeType":"Apposition","startOffset":145,"length":633},
                      {"id":8,"parentId":1,"nodeType":"MainClause","startOffset":781,"length":224,"childIds":[9,"10",12,11]},
                      {"id":9,"parentId":8,"nodeType":"Subject","startOffset":800,"length":2,"text":"je"},
                      {"id":10,"parentId":"8","nodeType":"DirectObject","startOffset":803,"length":2,"text":"la"},
                      {"id":12,"parentId":8,"nodeType":"Predicate","startOffset":806,"length":7,"text":"passais"},
                      {"id":11,"parentId":8,"nodeType":"SubordinateClause","startOffset":830,"length":175}],
             "tokens":[{"id":101,"startOffset":800,"length":2,"sentenceId":1,"syntaxNodeId":9},
                       {"id":"102","startOffset":803,"length":2,"sentenceId":"s-main","syntaxNodeId":"10"},
                       {"id":103,"startOffset":806,"length":7,"sentenceId":"s-main","syntaxNodeId":12}],
             "dependencies":[{"id":301,"headTokenId":103,"dependentTokenId":"101","relation":"nsubj"},
                             {"id":"d-obj","headTokenId":"103","dependentTokenId":102,"relation":"obj"}],
             "annotations":[{"id":401,"type":"Rhetorical","targetNodeId":2,"content":"Temporal framing"},
                            {"id":"a-obj","type":"Semantic","targetTokenId":102,"content":"Resumes toute la journée"}]}
            """;

        var result = LegacyAnalysisAdapter.Convert(original, response, provider: "ChatGPT", model: "fixture");

        Assert.Empty(result.Issues);
        var analysis = result.Analysis;
        Assert.Equal("50", analysis.Id);
        Assert.Equal("Validated", analysis.Metadata.ValidationStatus);
        Assert.Equal(original, analysis.OriginalText);
        Assert.Equal(1006, original.Length);
        var segment = Assert.Single(analysis.Segments, item => item.Id == "1");
        Assert.Equal(original, segment.Text);
        Assert.Equal(new[] { "2", "s-main" }, segment.ChildIds);
        var main = Assert.Single(analysis.Nodes, item => item.Id == "8");
        Assert.Equal("1", main.ParentId);
        Assert.Equal(new TextSpan(781, 224), main.Span);
        Assert.StartsWith("toute la\r\njournée, je la passais", main.Text);
        Assert.Equal(new[] { "9", "10", "12", "11" }, main.ChildIds);
        var subject = Assert.Single(analysis.Tokens, item => item.Id == "101");
        Assert.Equal("je", subject.Text);
        Assert.Equal("1", subject.SentenceId);
        Assert.Equal("9", subject.SyntaxNodeId);
        Assert.Collection(analysis.Dependencies,
            edge => Assert.Equal(("301", "103", "101"), (edge.Id, edge.HeadTokenId, edge.DependentTokenId)),
            edge => Assert.Equal(("d-obj", "103", "102"), (edge.Id, edge.HeadTokenId, edge.DependentTokenId)));
        Assert.Collection(analysis.Annotations,
            annotation => Assert.Equal(("401", "2"), (annotation.Id, annotation.TargetNodeId)),
            annotation => Assert.Equal(("a-obj", "102"), (annotation.Id, annotation.TargetTokenId)));
    }

    [Fact]
    public void NumericIdentifiersKeepDuplicateSpanAndTextValidation()
    {
        const string response = """
            {"nodes":[
                {"id":1,"startOffset":0,"length":2,"nodeType":"Subject","text":"Je"},
                {"id":"1","startOffset":3,"length":5,"nodeType":"Predicate","text":"parle"},
                {"id":2,"startOffset":3,"length":10,"nodeType":"Predicate"},
                {"id":3,"startOffset":3,"length":5,"nodeType":"Predicate","text":5},
                {"id":4,"startOffset":3,"length":5,"nodeType":"Predicate","text":"viens"}]}
            """;

        var result = LegacyAnalysisAdapter.Convert("Je parle.", response);

        Assert.Equal("Je", Assert.Single(result.Analysis.Nodes).Text);
        Assert.Contains("nodes:duplicate-id", result.Issues);
        Assert.Contains("nodes:invalid-span", result.Issues);
        Assert.Contains("nodes:invalid-json-item", result.Issues);
        Assert.Contains("nodes:text-mismatch", result.Issues);
    }

    [Fact]
    public void InvalidRelationsAreRemovedWhileValidSourceItemsRemain()
    {
        var source = new SentenceAnalysis("A B")
        {
            Nodes =
            [
                new("a", new(0, 3), SyntaxNodeType.Sentence) { ParentId = "b", ChildIds = ["missing"] },
                new("b", new(0, 3), SyntaxNodeType.MainClause) { ParentId = "a" },
                new("a", new(0, 3), SyntaxNodeType.Other),
                new("wrong-branch", new(2, 1), SyntaxNodeType.Subject) { ParentId = "tiny" },
                new("tiny", new(0, 1), SyntaxNodeType.Subject),
                new("bad-range", new(1, int.MaxValue), SyntaxNodeType.Subject)
            ],
            Tokens = [new("A", new(0, 1)), new("B", new(2, 1))],
            Dependencies = [new("edge", "A", "B", "obj"), new("return", "B", "A", "obj"), new("missing", "B", "x", "obj")],
            Annotations = [new("good", AnnotationType.Semantic, "General"),
                new Annotation("bad", AnnotationType.Semantic, "Lost target") { TargetTokenId = "unknown" }]
        };

        var result = SentenceAnalysisValidator.Validate(source);

        Assert.Equal(4, result.Analysis.Nodes.Count);
        Assert.Contains("nodes:cycle-or-depth", result.Issues);
        Assert.Contains("nodes:invalid-parent", result.Issues);
        Assert.Contains("nodes:child-links-rebuilt", result.Issues);
        Assert.Contains("nodes:duplicate-id", result.Issues);
        Assert.Contains("nodes:invalid-span", result.Issues);
        Assert.Contains("dependencies:cycle", result.Issues);
        Assert.Contains("dependencies:invalid-reference", result.Issues);
        Assert.Null(result.Analysis.Nodes.Single(node => node.Id == "wrong-branch").ParentId);
        Assert.Equal("edge", Assert.Single(result.Analysis.Dependencies).Id);
        Assert.Equal("good", Assert.Single(result.Analysis.Annotations).Id);
        Assert.Equal("Partial", result.Analysis.Metadata.ValidationStatus);
    }

    [Fact]
    public void Utf16BoundariesProtectSurrogatePairsAndCombiningAccents()
    {
        const string text = "é 🍃 e\u0301 !";
        var source = new SentenceAnalysis(text)
        {
            Tokens = [new("emoji", new(2, 2)), new("split-emoji", new(2, 1)),
                new("accent", new(5, 2)), new("split-accent", new(5, 1))]
        };

        var result = SentenceAnalysisValidator.Validate(source);

        Assert.Equal(text, result.Analysis.OriginalText);
        Assert.Equal(new[] { "🍃", "e\u0301" }, result.Analysis.Tokens.Select(token => token.Text));
        Assert.Contains("tokens:invalid-span", result.Issues);
    }

    [Fact]
    public void PartialFencedJsonKeepsGoodRowsAndUsesCallerSource()
    {
        const string response = """
            ```json
            {"originalText":"rewritten", "nodes":[null,
                {"id":"unknown-type","startOffset":0,"length":2},
                {"id":"bad-offset","startOffset":{},"length":2,"nodeType":"subject"},
                {"id":"first","startOffset":0,"length":2,"nodeType":"subject"},
                {"id":"incorrect-text","startOffset":0,"length":2,"nodeType":"subject","text":"Tu"}]}
            ```
            """;

        var result = LegacyAnalysisAdapter.Convert("Je parle.", response);

        Assert.Equal("Je parle.", result.Analysis.OriginalText);
        Assert.Equal("Je", Assert.Single(result.Analysis.Nodes).Text);
        Assert.Equal(response, result.Analysis.LegacyText);
        Assert.Contains("source:echo-mismatch", result.Issues);
        Assert.Contains("nodes:invalid-json-item", result.Issues);
        Assert.Contains("nodes:text-mismatch", result.Issues);
        Assert.Empty(result.Analysis.Annotations);
    }

    [Fact]
    public void LegacyCanImportUniqueLabeledTextWithoutGuessingWhichRepeatOrDependency()
    {
        const string text = "Toute la journée, je la passais dans ma chambre.";
        const string analysis = "├── Sujet: je\n├── COD: la\n└── Verbe: passais";

        var result = LegacyAnalysisAdapter.Convert(text, analysis);

        Assert.Equal(analysis, result.Analysis.LegacyText);
        Assert.Equal(SegmentType.Fragment, Assert.Single(result.Analysis.Segments).SegmentType);
        Assert.Equal(new[] { "legacy-sentence", "legacy-node-1", "legacy-node-2" }, result.Analysis.Nodes.Select(node => node.Id));
        Assert.DoesNotContain(result.Analysis.Nodes, node => node.NodeType == SyntaxNodeType.DirectObject);
        Assert.Equal(new[] { 6, 21 }, result.Analysis.Tokens.Where(token => token.Text == "la").Select(token => token.StartOffset));
        Assert.Empty(result.Analysis.Dependencies);
    }

    [Fact]
    public void ValidatorPreservesLargeAcyclicStructuresWithinItsBudget()
    {
        const int count = 135;
        var original = string.Join(" ", Enumerable.Repeat("語", count));
        var words = Enumerable.Range(0, count).Select(i => new WordToken($"t{i}", new(i * 2, 1))).ToArray();
        var nodes = words.Select(word => new SyntaxNode("n" + word.Id, word.Span, SyntaxNodeType.Other) { ParentId = "root" });
        var analysis = new SentenceAnalysis(original)
        {
            Nodes = [new("root", new(0, original.Length), SyntaxNodeType.Sentence), .. nodes],
            Tokens = words,
            Dependencies = Enumerable.Range(1, count - 1).Select(i => new DependencyEdge($"d{i}", $"t{i - 1}", $"t{i}", "dep")).ToArray()
        };

        var result = SentenceAnalysisValidator.Validate(analysis);

        Assert.Empty(result.Issues);
        Assert.Equal(count, result.Analysis.Nodes.First().ChildIds.Count);
        Assert.Equal(count - 1, result.Analysis.Dependencies.Count);
        Assert.Equal(original, result.Analysis.OriginalText);
    }
}
