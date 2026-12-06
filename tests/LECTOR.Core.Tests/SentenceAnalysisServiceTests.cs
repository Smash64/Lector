using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Lector.Core;
using Lector.Core.SentenceStudio;

namespace Lector.Core.Tests;

public sealed class SentenceAnalysisServiceTests
{
    private static readonly JsonSerializerOptions WireJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [Fact]
    public async Task RequestKeepsOriginalAndRepeatedUnicodeOccurrencesWithoutChatHistory()
    {
        const string source = "Été, été 👩🏽‍💻 et été.";
        var provider = new FakeProvider(AiConnectionStatus.Connected);
        var service = new SentenceAnalysisService(provider);

        var response = Assert.IsType<SentenceAnalysisResult>(await service.AnalyzeAsync(source, "zh-Hans", "zh-Hans", "fixture", "low"));
        Assert.Equal(source, Assert.Single(response.Result.Analysis.Nodes).Text);

        var request = Assert.IsType<AiRequest>(provider.Request);
        Assert.Equal(SentenceAnalysisService.TaskName, request.Task);
        Assert.Empty(request.History);
        Assert.Null(request.Image);
        Assert.Equal("fixture", request.ModelId);
        Assert.Equal("low", request.ReasoningEffort);
        Assert.Contains("Été", request.Text, StringComparison.Ordinal);
        using var payload = JsonDocument.Parse(request.Text);
        Assert.Equal(source, payload.RootElement.GetProperty("source").GetString());
        Assert.Single(payload.RootElement.EnumerateObject());
    }

    [Fact]
    public async Task DisconnectedAndOversizedSourcesDoNotStartAnAiStream()
    {
        var provider = new FakeProvider(AiConnectionStatus.SignedOut);
        var service = new SentenceAnalysisService(provider);

        Assert.Null(await service.RequestAsync("Une phrase.", null, null, null, null));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.RequestAsync(
            new string('x', SentenceAnalysisService.MaximumSourceLength + 1), null, null, null, null));
        Assert.Null(provider.Request);
    }

    private const string StructurePrefix = """
        {"nodes":[{"id":"n1","nodeType":"MainClause","startOffset":0,"length":7,"label":"Main [\"quoted\"]"}
        """;

    private const string CompactPrefix = """
        {"nodes":[[1,null,"MainClause",0,7,"Main [\"quoted\"]"]
        """;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ReturnsOneCompleteAnalysisOnceTheTransportFinishes(bool longPassage, bool compact)
    {
        const string opening = "Je lis.";
        var source = longPassage ? opening + string.Concat(Enumerable.Repeat(" Pourtant, les chambres reviennent à l’esprit.", 12)) : opening;
        var prefix = compact ? CompactPrefix : StructurePrefix;
        var provider = new PausedProvider(prefix[..^4], prefix[^4..]);
        var service = new SentenceAnalysisService(provider);
        var analysis = service.AnalyzeAsync(source, null, null, "configured", "high");
        try
        {
            await provider.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.False(analysis.IsCompleted);
            Assert.Equal(longPassage ? SentenceAnalysisService.LongTaskName : SentenceAnalysisService.TaskName, provider.Request?.Task);
        }
        finally { provider.Release.TrySetResult("]}"); }

        var completed = Assert.IsType<SentenceAnalysisResult>(await analysis.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.Equal("resolved-model", completed.Result.Analysis.Metadata.Model);
        var node = Assert.Single(completed.Result.Analysis.Nodes);
        Assert.Equal("Main [\"quoted\"]", node.Label);
        Assert.Equal(opening, node.Text);
    }

    [Theory]
    [InlineData(',')]
    [InlineData('；')]
    [InlineData(' ')]
    public async Task DensePassagesUseLongAnalysisBelowTheLengthThreshold(char separator)
    {
        var source = string.Join($"{separator} ", Enumerable.Repeat("s’éveiller dans la chambre", 10));
        var provider = new FakeProvider(AiConnectionStatus.Connected);
        var service = new SentenceAnalysisService(provider);

        await service.RequestAsync(source, null, null, null, null);

        var request = Assert.IsType<AiRequest>(provider.Request);
        Assert.Equal(separator == ' ' ? SentenceAnalysisService.TaskName : SentenceAnalysisService.LongTaskName, request.Task);
        using var payload = JsonDocument.Parse(request.Text);
        Assert.Equal(source, payload.RootElement.GetProperty("source").GetString());
    }

    [Fact]
    public async Task InitialDeadlineReturnsEvenWhenTheProviderDoesNotObserveItsCancellationToken()
    {
        var provider = new PausedProvider();
        var service = CreateWithShortDeadlines(provider);
        try
        {
            var request = service.AnalyzeAsync("Je lis.", null, null, null, null);
            await Assert.ThrowsAsync<TimeoutException>(async () => await request.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(request.IsCompleted);
            Assert.False(provider.Release.Task.IsCompleted);
        }
        finally { provider.Release.TrySetResult(""); }
    }

    [Theory]
    [InlineData(StructurePrefix)]
    [InlineData(CompactPrefix)]
    public async Task IdleDeadlineDoesNotReturnAnUnbalancedPrefix(string prefix)
    {
        var provider = new PausedProvider(prefix, ",[2");
        var service = CreateWithShortDeadlines(provider);
        try
        {
            var pending = service.AnalyzeAsync("Je lis.", null, null, null, null);
            await Assert.ThrowsAsync<TimeoutException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally { provider.Release.TrySetResult("]}"); }
    }

    [Fact]
    public async Task ATruncatedObjectIsRejectedAtCompletion()
    {
        var provider = new PausedProvider(CompactPrefix);
        provider.Release.SetResult("");
        var service = new SentenceAnalysisService(provider);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.AnalyzeAsync("Je lis.", null, null, null, null));
    }

    [Fact]
    public async Task CancellationDoesNotReturnAnInterruptedResult()
    {
        var provider = new PausedProvider(StructurePrefix);
        var service = new SentenceAnalysisService(provider);
        using var cancel = new CancellationTokenSource();
        var request = service.AnalyzeAsync("Je lis.", "fr", null, "configured", "high", cancel.Token);
        try
        {
            await provider.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(SentenceAnalysisService.TaskName, provider.Request?.Task);
            Assert.Equal("high", provider.Request?.ReasoningEffort);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await request.WaitAsync(TimeSpan.FromSeconds(4)));
        }
        finally { provider.Release.TrySetResult("]}"); }
    }

    private static SentenceAnalysisService CreateWithShortDeadlines(IAiProvider provider)
    {
        var time = new SentenceAnalysisDeadlines(TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(120),
            TimeSpan.FromSeconds(2));
        return new(provider, time);
    }

    [Theory]
    [InlineData('’')]
    [InlineData('\'')]
    public async Task WholeAnalysisJoinsAnAttachedCliticAndKeepsAnIndependentShortSubject(char apostrophe)
    {
        var source = $"C{apostrophe}étaient les chambres, et je lis.";
        var comma = source.IndexOf(',');
        var coordinate = source.IndexOf("et ", StringComparison.Ordinal);
        var subject = source.IndexOf("je ", StringComparison.Ordinal);
        object?[][] rows =
        [
            [1, null, "Sentence", 0, source.Length, "Sentence"],
            [2, 1, "MainClause", 0, comma, "The rooms"],
            [3, 2, "Subject", 0, 2, "This"],
            [4, 2, "Predicate", 2, comma, "Were the rooms"],
            [5, 1, "CoordinateClause", coordinate, source.Length, "Reading"],
            [6, 5, "Subject", subject, subject + 2, "I"]
        ];
        var raw = JsonSerializer.Serialize(new { language = "fr", nodes = rows }, WireJson);
        var provider = new PausedProvider(raw);
        provider.Release.SetResult("");

        var result = Assert.IsType<SentenceAnalysisResult>(await new SentenceAnalysisService(provider)
            .AnalyzeAsync(source, null, null, null, null));
        var analysis = result.Result.Analysis;
        Assert.Empty(result.Result.Issues);
        Assert.DoesNotContain(analysis.Nodes, node => node.Id == "3");
        var predicate = Assert.Single(analysis.Nodes, node => node.Id == "4");
        Assert.Equal(source[..comma], predicate.Text);
        Assert.Equal(new TextSpan(0, comma), predicate.Span);
        Assert.Equal(["4"], Assert.Single(analysis.Nodes, node => node.Id == "2").ChildIds);
        Assert.Equal("je", Assert.Single(analysis.Nodes, node => node.Id == "6").Text);
        Assert.Equal(source, Assert.Single(analysis.Segments).Text);
        using var input = JsonDocument.Parse(provider.Request!.Text);
        Assert.Equal(source, input.RootElement.GetProperty("source").GetString());
    }

    [Fact]
    public async Task CompactWireContractKeepsDeepStructureWithSubstantiallyLessData()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SentenceSamples", "Proust-rooms.json")));
        var root = fixture.RootElement;
        var source = root.GetProperty("originalText").GetString()!;
        var nodes = root.GetProperty("nodes");
        var segments = root.GetProperty("segments");
        var language = root.GetProperty("language").GetString();
        var verbose = JsonSerializer.Serialize(new { nodes, language, segments }, WireJson);
        var compact = JsonSerializer.Serialize(new
        {
            nodes = nodes.EnumerateArray().Select(node => new object?[]
            {
                node.GetProperty("id").GetString(),
                node.GetProperty("parentId").GetString(),
                node.GetProperty("nodeType").GetString(),
                node.GetProperty("startOffset").GetInt32(),
                node.GetProperty("startOffset").GetInt32() + node.GetProperty("length").GetInt32(),
                node.GetProperty("label").GetString()
            }),
            language,
            segments = segments.EnumerateArray().Select(segment => new object?[]
            {
                segment.GetProperty("id").GetString(),
                segment.GetProperty("startOffset").GetInt32(),
                segment.GetProperty("startOffset").GetInt32() + segment.GetProperty("length").GetInt32(),
                segment.GetProperty("segmentType").GetString()
            })
        }, WireJson);
        var provider = new PausedProvider(compact);
        provider.Release.SetResult("");
        var service = new SentenceAnalysisService(provider);

        var expected = LegacyAnalysisAdapter.Convert(source, verbose);
        var result = Assert.IsType<SentenceAnalysisResult>(await service.AnalyzeAsync(source, null, null, null, null));
        Assert.Empty(result.Result.Issues);
        Assert.Equal(103, result.Result.Analysis.Nodes.Count);
        Assert.Equal(expected.Analysis.Nodes.Select(NodeStructure), result.Result.Analysis.Nodes.Select(NodeStructure));
        Assert.Equal(expected.Analysis.Segments.Select(segment => (segment.Id, segment.Span, segment.SegmentType)),
            result.Result.Analysis.Segments.Select(segment => (segment.Id, segment.Span, segment.SegmentType)));
        Assert.Equal(expected.Analysis.Language, result.Result.Analysis.Language);
        Assert.True(Encoding.UTF8.GetByteCount(compact) < Encoding.UTF8.GetByteCount(verbose) * 0.70);

        var request = Assert.IsType<AiRequest>(provider.Request);
        Assert.Equal(SentenceAnalysisService.LongTaskName, request.Task);
        using var payload = JsonDocument.Parse(request.Text);
        Assert.Equal(source, payload.RootElement.GetProperty("source").GetString());
        Assert.Single(payload.RootElement.EnumerateObject());

        static object NodeStructure(SyntaxNode node) => new
        {
            node.Id, node.ParentId, node.NodeType, node.Span, node.Label, node.Text, node.Depth,
            Children = string.Join(',', node.ChildIds)
        };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WholeOutlineReconstructsTheInterruptedPredicateAndItsNestedInvertedSubjectLocally(bool lines)
    {
        const string source = "C’étaient des chambres qui – de même que des feux que nous voyons – nous enchantent des odeurs qu’y dégagent les fleurs et les herbes.";
        const string response = """
            {"language":"fr","outline":[[0,"Sentence","主干","C'étaient des chambres"],
              [1,"SubordinateClause","qui 回指 chambres","qui ... nous enchantent des odeurs"],
              [2,"Parenthetical","插入的比较","de même que des feux"],
              [3,"SubordinateClause","que 回指 feux","que nous voyons"],
              [2,"NounPhrase","宾语","des odeurs"],
              [3,"SubordinateClause","qu’ 回指 odeurs","qu'y dégagent"],
              [4,"NounPhrase","后置主语","les fleurs et les herbes"]]}
            """;
        const string outline = """
            @fr
            0 S|主干|C'étaient des chambres
            1 R|qui 回指 chambres|qui ... nous enchantent des odeurs
            2 I|插入的比较|de même que des feux
            3 R|que 回指 feux|que nous voyons
            2 N|宾语|des odeurs
            3 R|qu’ 回指 odeurs|qu'y dégagent
            4 N|后置主语|les fleurs et les herbes
            @end
            """;
        var provider = new PausedProvider(lines ? outline : response);
        provider.Release.SetResult("");
        var result = Assert.IsType<SentenceAnalysisResult>(await new SentenceAnalysisService(provider)
            .AnalyzeAsync(source, "zh-Hans", null, null, null));
        Assert.Empty(result.Result.Issues);
        var analysis = result.Result.Analysis;
        Assert.Equal("fr", analysis.Language);
        Assert.Equal(7, analysis.Nodes.Count);
        Assert.Equal(source, analysis.Nodes[0].Text);
        Assert.Equal("C’étaient des chambres", analysis.Nodes[0].Head);
        Assert.Equal("qui … nous enchantent des odeurs", analysis.Nodes[1].Head);
        Assert.Equal("de même que des feux que nous voyons", analysis.Nodes[2].Text);
        Assert.Equal("qu’y dégagent les fleurs et les herbes", analysis.Nodes[5].Text);
        Assert.All(analysis.Nodes, n => Assert.Equal(source.Substring(n.StartOffset, n.Length), n.Text));
        Assert.Equal(["3","5"], analysis.Nodes[1].ChildIds);
        Assert.Equal("6", analysis.Nodes[6].ParentId);
    }

    [Fact]
    public void OutlineUsesOrderedNeighborsForRepeatsAndPreservesInterveningTextAndOriginalTypography()
    {
        const string source = "Été, été et été, puis l’eau   de la mer 🌊.";
        const string response = """
            {"outline":[[0,"Sentence","Ensemble","Été"],[1,"Other","1","Été"],
                [1,"Other","2","été"],[1,"Other","3","été"],[1,"Other","4","l'eau de … 🌊"]]}
            """;
        var result = LegacyAnalysisAdapter.Convert(source, response);
        var nodes = result.Analysis.Nodes;
        Assert.Equal(source, nodes[0].Text);
        Assert.Equal([0, 5, 12], nodes.Skip(1).Take(3).Select(n => n.StartOffset));
        Assert.Equal("l’eau   de la mer 🌊", nodes[4].Text);
        Assert.Equal("l’eau   de … 🌊", nodes[4].Head);
    }

    [Fact]
    public void OutlineNeverHighlightsAnAmbiguousOrInventedQuote()
    {
        const string source = "Les yeux levés, les yeux baissés.";
        const string response = """
            {"outline":[[0,"Sentence","Gestes","Les yeux levés"],[1,"NounPhrase","Ambigu","les yeux"],
                [1,"Other","Absent","le regard"],[1,"Modifier","Dernier geste","baissés"]]}
            """;
        var result = LegacyAnalysisAdapter.Convert(source, response);
        Assert.Contains("outline:unresolved-head", result.Issues);
        Assert.Equal(["Gestes","Dernier geste"], result.Analysis.Nodes.Select(n => n.Label));
        Assert.Equal("baissés", result.Analysis.Nodes[1].Text);
    }

    [Fact]
    public void ARelativeContainingAnotherIdenticalPronounUsesItsAsideToLocateTheGoverningPronoun()
    {
        const string source = "Ces sons qui – comme des oiseaux qui volent – nous enchantent.";
        const string response = """
            {"outline":[[0,"Sentence","主干","Ces sons"],[1,"SubordinateClause","关系从句","qui … nous enchantent"],
                [2,"Parenthetical","比喻","comme des oiseaux"],[3,"SubordinateClause","修饰 oiseaux","qui volent"]]}
            """;
        var result = LegacyAnalysisAdapter.Convert(source, response);
        Assert.Empty(result.Issues);
        Assert.Equal("qui – comme des oiseaux qui volent – nous enchantent", result.Analysis.Nodes[1].Text);
        Assert.Equal("qui … nous enchantent", result.Analysis.Nodes[1].Head);
        Assert.Equal("3", result.Analysis.Nodes[3].ParentId);
    }

    [Theory]
    [InlineData("{\"outline\":[]}")]
    [InlineData("{\"outline\":[[0,\"Sentence\",\"titre\",\"Imaginaire\"]]}")]
    [InlineData("{\"outline\":[[0,\"Sentence\",\"titre\",\"je lis\"],[2,\"Other\",\"verbe\",\"lis\"]]}")]
    [InlineData("{\"outline\":[[0,\"Sentence\",\"titre\",\"je lis\"],[1,\"Other\",\"verbe\",\"mange\"]]}")]
    [InlineData("@fr\n0 S|主干|Je lis.")]
    [InlineData("@fr\n0 S|主干|Je lis.\n@end\n1 X|verbe|lis")]
    [InlineData("@fr\n0 S|主干|Je lis.\n3 X|verbe|lis\n@end")]
    public async Task UnusableOutlineDoesNotReplaceAnExistingAnalysis(string response)
    {
        var provider = new PausedProvider(response);
        provider.Release.SetResult("");
        await Assert.ThrowsAsync<InvalidDataException>(() => new SentenceAnalysisService(provider)
            .AnalyzeAsync("Je lis.", null, null, null, null));
    }

    [Fact]
    public void AParaphrasedHeadingKeepsItsVerifiableChildrenWithinTheAdjacentBranches()
    {
        const string source = "En hiver, je lis des livres que tu me prêtes, puis je dors.";
        const string response = """
            {"outline":[[0,"Sentence","主干","En hiver … je dors"],
                [1,"Modifier","时间","En hiver"],[1,"VerbPhrase","释义","je dévore des livres"],
                [2,"SubordinateClause","关系从句","que tu me prêtes"],[1,"CoordinateClause","后续动作","puis je dors"]]}
            """;
        var result = LegacyAnalysisAdapter.Convert(source, response);
        Assert.Contains("outline:unresolved-head", result.Issues);
        var relative = Assert.Single(result.Analysis.Nodes, n => n.NodeType == SyntaxNodeType.SubordinateClause);
        Assert.Equal("que tu me prêtes", relative.Text);
        Assert.Equal("1", relative.ParentId);
        Assert.DoesNotContain(result.Analysis.Nodes, n => n.Id == "3");
    }

    [Fact]
    public void CompactRowsKeepValidUnicodeSpansAndRejectMalformedRows()
    {
        const string source = "Été 👩🏽‍💻";
        const string response = """
            {"nodes":[[1,null,"Sentence",0,11,"Opening"],[2,"1","NounPhrase",0,3,"Summer"],
             [3,1,"Other",4,11,"Emoji"],[4,1,"Other",5,11,"Broken grapheme"],
             [5,1,"Other",0,2147483647],[6,1,"Unknown",0,3],[7,1,"Other",3,0]],
             "language":"fr","segments":[[1,0,11,"Sentence"]]}
            """;
        var result = LegacyAnalysisAdapter.Convert(source, response);

        Assert.Equal(["1", "2", "3"], result.Analysis.Nodes.Select(node => node.Id));
        Assert.Equal(["2", "3"], result.Analysis.Nodes[0].ChildIds);
        Assert.Equal("👩🏽‍💻", result.Analysis.Nodes[2].Text);
        Assert.Equal("1", Assert.Single(result.Analysis.Segments).Id);
        Assert.Contains("nodes:invalid-span", result.Issues);
        Assert.Contains("nodes:invalid-json-item", result.Issues);
    }

    [Theory]
    [InlineData("Proust-short.json", 7, 9)]
    [InlineData("Proust-long.json", 19, 10)]
    public void PackagedExamplesKeepTheExactSourceAndTheirStructures(string name, int nodeCount, int tokenCount)
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SentenceSamples", name));
        using var parsed = JsonDocument.Parse(json);
        var source = parsed.RootElement.GetProperty("originalText").GetString()!;
        var result = LegacyAnalysisAdapter.Convert(source, json);

        Assert.Equal(source, result.Analysis.OriginalText);
        Assert.Equal(nodeCount, result.Analysis.Nodes.Count);
        Assert.Equal(tokenCount, result.Analysis.Tokens.Count);
        Assert.NotEmpty(result.Analysis.Dependencies);
        Assert.NotEmpty(result.Analysis.Annotations);
    }

    private sealed class FakeProvider(AiConnectionStatus status) : IAiProvider
    {
        public AiRequest? Request { get; private set; }
        public Task<AiConnectionStatus> GetStatusAsync(CancellationToken ct) => Task.FromResult(status);
        public Task<IReadOnlyList<AiModelInfo>> GetModelsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AiModelInfo>>([]);
        public Task SignInAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SignOutAsync(CancellationToken ct) => Task.CompletedTask;

        public async IAsyncEnumerable<AiStreamEvent> StreamResponseAsync(AiRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Request = request;
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            using var input = JsonDocument.Parse(request.Text);
            var source = input.RootElement.GetProperty("source").GetString()!;
            yield return new AiStreamEvent("{\"nodes\":[");
            yield return new AiStreamEvent($"[1,null,\"Sentence\",0,{source.Length}]]}}");
        }
    }

    private sealed class PausedProvider(params string[] initial) : IAiProvider
    {
        public AiRequest? Request { get; private set; }
        public TaskCompletionSource<string> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<AiConnectionStatus> GetStatusAsync(CancellationToken ct) => Task.FromResult(AiConnectionStatus.Connected);
        public Task<IReadOnlyList<AiModelInfo>> GetModelsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AiModelInfo>>([]);
        public Task SignInAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SignOutAsync(CancellationToken ct) => Task.CompletedTask;

        public async IAsyncEnumerable<AiStreamEvent> StreamResponseAsync(AiRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Request = request;
            foreach (var piece in initial)
                yield return new AiStreamEvent(piece) { ModelId = "resolved-model" };
            Waiting.TrySetResult();
            yield return new AiStreamEvent(await Release.Task);
        }
    }
}
