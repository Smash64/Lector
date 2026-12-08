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

    [Theory]
    [InlineData("M. Proust lit la p. 15. Puis il écrit.", "M. Proust lit la p. 15.|Puis il écrit.")]
    [InlineData("« Il fait 3.14 degrés. » Elle sort.", "« Il fait 3.14 degrés. »|Elle sort.")]
    [InlineData("Il dit « Viens ! » puis sort. Enfin… il revient.", "Il dit « Viens ! » puis sort.|Enfin… il revient.")]
    [InlineData("J. R. Smith visits example.org. He reads e.g. fiction.", "J. R. Smith visits example.org.|He reads e.g. fiction.")]
    [InlineData("先读。再想！“最后呢？” 下一句", "先读。|再想！|“最后呢？”|下一句")]
    [InlineData("Les chambres ; l’hiver : la nuit.", "Les chambres ; l’hiver : la nuit.")]
    public void SentenceBoundariesKeepInternalStopsAndClosingPunctuation(string source, string expected) =>
        Assert.Equal(expected.Split('|'), SentenceBoundaries.Split(source).Select(s => source.Substring(s.StartOffset, s.Length)));

    [Fact]
    public async Task SeparateRequestsKeepRepeatedSentencesAtDistinctPositionsInOneForest()
    {
        const string source = "  Été 🌅.\r\nÉté 🌅.  Il pleut.";
        var provider = new FakeProvider(AiConnectionStatus.Connected);
        var result = Assert.IsType<SentenceAnalysisResult>(await new SentenceAnalysisService(provider)
            .AnalyzeAsync(source, "fr", null, "fixture", "low"));
        Assert.Equal(new[] { "Il pleut.", "Été 🌅.", "Été 🌅." }.Order(), provider.Seen.Order());
        var forest = result.Result.Analysis;
        Assert.Empty(result.Result.Issues);
        Assert.Equal(source, forest.OriginalText);
        Assert.Equal(SentenceBoundaries.Split(source), forest.Nodes.Select(n => n.Span));
        Assert.All(forest.Nodes, n => Assert.Null(n.ParentId));
        Assert.Equal(3, forest.Nodes.Select(n => n.Id).Distinct().Count());
        var reopened = LegacyAnalysisAdapter.Convert(source, result.Raw);
        Assert.Empty(reopened.Issues);
        Assert.Equal(forest.Nodes.Select(n => (n.Id, n.Text, n.Span)), reopened.Analysis.Nodes.Select(n => (n.Id, n.Text, n.Span)));
    }

    [Fact]
    public async Task DisjointClausesWithinOneSentenceStillHaveOneGraphRootPerSentence()
    {
        const string source = "Je lis et je dors. Je lis et je dors.";
        const string raw = """{"nodes":[[1,null,"MainClause",0,6],[2,null,"MainClause",10,17]]}""";
        var provider = new PausedProvider(raw);
        provider.Release.SetResult("");
        var result = await new SentenceAnalysisService(provider).AnalyzeAsync(source, "fr", null, null, null);
        var forest = Assert.IsType<SentenceAnalysisResult>(result).Result.Analysis;
        var roots = forest.Nodes.Where(n => n.ParentId is null).ToArray();
        Assert.Equal(2, roots.Length);
        Assert.Equal(SentenceBoundaries.Split(source), roots.Select(n => n.Span));
        Assert.All(roots, n => Assert.Equal(2, n.ChildIds.Count));
    }

    [Fact]
    public async Task FailureInOneSentenceNeverReturnsAnIncompleteForest()
    {
        var provider = new PausedProvider("@fr\n0 S|主干|Je lis\n1 V|动词|lis\n@end");
        provider.Release.SetResult("");
        await Assert.ThrowsAsync<InvalidDataException>(() => new SentenceAnalysisService(provider)
            .AnalyzeAsync("Je lis. Elle dort.", "fr", null, null, null));
    }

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
        var opening = longPassage ? "Je lis," : "Je lis.";
        var source = longPassage ? opening + string.Concat(Enumerable.Repeat(" et les chambres reviennent à nouveau à l’esprit", 12)) + "." : opening;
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
    public async Task WholeAnalysisJoinsAnAttachedCliticAndFoldsAnIsolatedSubjectIntoItsClause(char apostrophe)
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
        Assert.DoesNotContain(analysis.Nodes, node => node.Id == "6");
        var clause = Assert.Single(analysis.Nodes, node => node.Id == "5");
        Assert.Equal("et je lis.", clause.Text);
        Assert.Empty(clause.ChildIds);
        Assert.Equal(source, Assert.Single(analysis.Segments).Text);
        using var input = JsonDocument.Parse(provider.Request!.Text);
        Assert.Equal(source, input.RootElement.GetProperty("source").GetString());
    }

    [Fact]
    public void CoordinatedMainClausesShareAnEmptyJunctionAndKeepTheirOwnAttachments()
    {
        const string source = "J’avais oublié cet événement pendant mon sommeil, j’en retrouvais le souvenir aussitôt que j’avais réussi à m’éveiller pour échapper aux mains de mon grand-oncle, mais par mesure de précaution j’entourais complètement ma tête de mon oreiller avant de retourner dans le monde des rêves.";
        const string reply = """
            @fr
            0 S||
            1 M|第一主干|J’avais oublié cet événement pendant mon sommeil
            1 C|第二主干|j’en retrouvais le souvenir
            2 R|时间从句|aussitôt que j’avais réussi à m’éveiller
            3 P|目的|pour échapper aux mains de mon grand-oncle
            1 C|转折主干|mais par mesure de précaution j’entourais complètement ma tête de mon oreiller
            2 R|时间补语|avant de retourner dans le monde des rêves
            @end
            """;
        var result = LegacyAnalysisAdapter.Convert(source, reply);
        Assert.Empty(result.Issues);
        var root = Assert.Single(result.Analysis.Nodes, node => node.ParentId is null);
        Assert.True(root.IsJunction);
        Assert.Null(root.Head);
        Assert.Equal(["2", "3", "6"], root.ChildIds);
        Assert.Equal("3", result.Analysis.Nodes.Single(node => node.Id == "4").ParentId);
        Assert.Equal("6", result.Analysis.Nodes.Single(node => node.Id == "7").ParentId);
        var seen = new List<SentenceSpinePreview>();
        new SentenceOutlineReader.PreviewReader(source, new InlineProgress(seen.Add)).Append(reply);
        Assert.StartsWith("J’avais oublié", seen[0].Head);
    }

    [Fact]
    public void NeighboringSimpleModifiersBecomeOneSourceAlignedCard()
    {
        const string source = "Elle avance avec prudence, en souriant, quand le garde détourne le regard.";
        const string reply = """
            @fr
            0 S|主干|Elle avance
            1 D|方式|avec prudence
            =||小心地
            1 V|副动词|en souriant
            =||微笑着
            1 R|时间|quand le garde détourne le regard
            @end
            """;
        var result = LegacyAnalysisAdapter.Convert(source, reply);
        Assert.Empty(result.Issues);
        var grouped = SentenceAnalysisBalance.Prepare(result.Analysis);
        var card = Assert.Single(grouped.Nodes, node => node.IsModifierGroup);
        Assert.Equal("avec prudence, en souriant", card.Text);
        Assert.Equal("小心地 · 微笑着", card.Translation);
        Assert.Equal(["2", "4"], grouped.Nodes[0].ChildIds);
        Assert.Same(grouped, SentenceAnalysisBalance.Prepare(grouped));
        Assert.Empty(SentenceAnalysisValidator.Validate(grouped).Issues);
    }

    [Fact]
    public async Task SimpleCardLeavesStayInTheGoverningTextButParallelLongAttachmentsStaySeparate()
    {
        const string source =
            "En souriant, elle évoquait avec tendresse les voix qui lui parlaient chaque soir devant la fenêtre, " +
            "les lumières que sa grand-mère allumait avant son retour, et les ombres qui s’allongeaient alors sur le mur.";
        const string response = """
            @fr
            0 S|主干|En souriant … elle évoquait … les voix
            =||微笑着，她……回想起那些声音
            1 V|副动词|En souriant
            =||微笑着
            1 N|主语|elle
            1 D|方式修饰|avec tendresse
            =||温柔地
            1 N|声音|voix
            2 R|qui -> voix|qui lui parlaient chaque soir devant la fenêtre
            1 N|灯光|lumières
            2 R|que -> lumières|que sa grand-mère allumait avant son retour
            1 N|影子|ombres
            2 R|qui -> ombres|qui s’allongeaient alors sur le mur
            @end
            """;
        var baseline = LegacyAnalysisAdapter.Convert(source, response);
        Assert.Empty(baseline.Issues);
        var prepared = SentenceAnalysisBalance.Prepare(baseline.Analysis);
        Assert.Equal(["1", "5", "6", "7", "8", "9", "10"], prepared.Nodes.Select(node => node.Id));
        var root = prepared.Nodes[0];
        Assert.Equal(source, root.Text);
        Assert.Null(root.Head);
        Assert.Equal(["5", "7", "9"], root.ChildIds);
        Assert.Contains("温柔地", root.Translation);
        Assert.Equal("voix", prepared.Nodes[1].Head);
        Assert.Equal(["6"], prepared.Nodes[1].ChildIds);
        Assert.Same(prepared, SentenceAnalysisBalance.Prepare(prepared));

        var provider = new PausedProvider(response);
        provider.Release.SetResult("");
        var result = Assert.IsType<SentenceAnalysisResult>(await new SentenceAnalysisService(provider)
            .AnalyzeAsync(source, "zh-Hans", "zh-Hans", null, null));
        Assert.Equal(prepared.Nodes.Select(node => node.Id), result.Result.Analysis.Nodes.Select(node => node.Id));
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
        var balanced = SentenceAnalysisBalance.Prepare(expected.Analysis);
        Assert.True(result.Result.Analysis.Nodes.Count < 103);
        Assert.Equal(balanced.Nodes.Select(NodeStructure), result.Result.Analysis.Nodes.Select(NodeStructure));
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

    [Fact]
    public void PreviewWaitsForAWholeRowAndForContextThatDisambiguatesTheFirstAttachment()
    {
        var seen = new List<SentenceSpinePreview>();
        var reader = new SentenceOutlineReader.PreviewReader("Ces sons qui – comme des oiseaux qui volent – nous enchantent.",
            new InlineProgress(seen.Add));
        foreach (var ch in "```text\r\n@fr\r\n0 S|主干|Ces sons")
            reader.Append(ch.ToString());
        Assert.Empty(seen);
        reader.Append("\r\n=|声音带来喜悦|这些声音……\r\n1 R|修饰 sons|qui … nous enchantent\n");
        Assert.Equal(new("主干", "Ces sons"), Assert.Single(seen));
        reader.Append("2 I|插入比较|comme des oiseaux\n3 R|修饰 oiseaux|qui volent\n@end\n");
        Assert.Equal(new("主干", "Ces sons", "修饰 sons", "qui … nous enchantent"), seen[1]);
        Assert.Equal(2, seen.Count);
    }

    [Fact]
    public async Task RichCardDetailsKeepSourceAnchorsAndLimitLongChineseLabels()
    {
        var source = "Ces chambres où nous dormions restent fraîches, " + new string('a', 465);
        const string response = """
            @fr
            0 S|一二三四五六七八九十一二三四五六七|Ces chambres … restent fraîches
            =|旧房间一直凉爽|这些房间……一直很凉爽。
            1 R|où -> chambres|où nous dormions
            =|在那里睡觉|我们在那里睡觉
            =|malformed detail
            @end
            """;
        var provider = new PausedProvider(response);
        provider.Release.SetResult("");
        var result = Assert.IsType<SentenceAnalysisResult>(await new SentenceAnalysisService(provider)
            .AnalyzeAsync(source, "zh-Hans", "zh-Hans", null, null));
        Assert.Empty(result.Result.Issues);
        Assert.Collection(result.Result.Analysis.Nodes,
            node =>
            {
                Assert.Equal("一二三四五六七八九十一二三四五…", node.Label);
                Assert.Equal("旧房间一直凉爽", node.Summary);
                Assert.Equal("这些房间……一直很凉爽。", node.Translation);
            },
            node =>
            {
                Assert.Equal("où -> chambres", node.Label);
                Assert.Equal("在那里睡觉", node.Summary);
                Assert.Equal("我们在那里睡觉", node.Translation);
                Assert.Equal("où nous dormions", node.Text);
            });
    }

    [Theory]
    [InlineData("@fr\n0 S|主干|ici\n", "Ici ou ici")]
    [InlineData("@fr\n0 S|主干|mot inventé\n", "Le mot exact")]
    [InlineData("@fr\n0 S|主干|👩\n", "👩🏽‍💻 travaille")]
    [InlineData("@fr\n0 S|主干|alpha … x … omega\n", "Alpha x puis x omega")]
    [InlineData("{\"outline\":\n", "Je lis.")]
    public void PreviewSilentlyDefersAmbiguousOrIncompleteText(string prefix, string source)
    {
        var seen = new List<SentenceSpinePreview>();
        new SentenceOutlineReader.PreviewReader(source, new InlineProgress(seen.Add)).Append(prefix);
        Assert.Empty(seen);
    }

    [Fact]
    public async Task CompactAndVerbatimProustReplaysProduceTheSameTreeBeforeAndAfterPreview()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "SentenceSamples");
        var source = SentenceSourceCleaner.Prepare(File.ReadAllText(Path.Combine(folder, "Proust-odeurs.txt")));
        var outline = File.ReadAllText(Path.Combine(folder, "Proust-odeurs-outline.txt"));
        var shorter = outline
            .Replace("les vertus, la sagesse, les habitudes, toute une vie secrète, invisible, surabondante et morale", "les vertus, ~ et morale")
            .Replace("gelée exquise, industrieuse et limpide de tous les fruits de l’année", "gelée exquise, ~ de l’année")
            .Replace("corrigeant le piquant de la gelée blanche … par la douceur du pain chaud", "corrigeant le ~ gelée blanche … par la ~ pain chaud");
        var expected = SentenceAnalysisBalance.Prepare(LegacyAnalysisAdapter.Convert(source, outline).Analysis);
        Assert.Equal(26, expected.Nodes.Count);
        Assert.True(shorter.Length < outline.Length);
        foreach (var text in new[] { outline, shorter })
        {
            var end = text.IndexOf("@end", StringComparison.Ordinal);
            var provider = new PausedProvider(text[..end]);
            var seen = new List<SentenceSpinePreview>();
            var pending = new SentenceAnalysisService(provider).AnalyzeAsync(source, "zh-Hans", null, null, null,
                default, new InlineProgress(seen.Add));
            try
            {
                await provider.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(4));
                Assert.False(pending.IsCompleted);
                Assert.Equal("C’étaient de ces chambres de province", seen[0].Head);
                Assert.Equal("qui … nous enchantent des mille odeurs", seen[^1].BranchHead);
            }
            finally { provider.Release.TrySetResult(text[end..]); }
            var result = Assert.IsType<SentenceAnalysisResult>(await pending);
            Assert.Empty(result.Result.Issues);
            Assert.Equal(JsonSerializer.Serialize(expected.Nodes), JsonSerializer.Serialize(result.Result.Analysis.Nodes));
            Assert.Equal(JsonSerializer.Serialize(expected.Segments), JsonSerializer.Serialize(result.Result.Analysis.Segments));
        }
    }

    [Fact]
    public async Task AmbiguousCompactEndpointsRetryOnceInFullWithoutDroppingTheBranch()
    {
        const string source = "Je lis les notes du matin au bureau et les notes du soir au bureau.";
        const string compact = "@fr\n0 S|主干|Je lis\n1 N|名词组|les notes ~ au bureau\n@end";
        var provider = new PausedProvider(compact)
        {
            FullQuoteResponse = compact.Replace("les notes ~ au bureau", "les notes du soir au bureau")
        };
        provider.Release.SetResult("");
        var result = Assert.IsType<SentenceAnalysisResult>(await new SentenceAnalysisService(provider)
            .AnalyzeAsync(source, null, null, "configured", "high"));
        Assert.Equal(SentenceQuoteMode.Verbatim, provider.Request!.SentenceQuotes);
        Assert.Equal(("configured", "high"), (provider.Request.ModelId, provider.Request.ReasoningEffort));
        Assert.Equal(2, provider.Streams);
        Assert.Empty(result.Result.Issues);
        Assert.Equal("les notes du soir au bureau", result.Result.Analysis.Nodes[1].Text);

        var stillAmbiguous = new PausedProvider(compact) { FullQuoteResponse = compact };
        stillAmbiguous.Release.SetResult("");
        await Assert.ThrowsAsync<InvalidDataException>(() => new SentenceAnalysisService(stillAmbiguous)
            .AnalyzeAsync(source, null, null, "configured", "high"));
        Assert.Equal(2, stillAmbiguous.Streams);
    }

    [Theory]
    [InlineData("…,")]
    [InlineData("… ; …, et …")]
    [InlineData("… ; … .")]
    public void PunctuationAfterAnElidedFrenchParentDoesNotAbsorbOrOrphanItsChildren(string suffix)
    {
        const string source = "Je revois cette chambre, parfois au contraire celle, petite et sombre, où la pendule sonnait.";
        var raw = $"@fr\n0 S|主干|Je revois cette chambre\n1 A|另一间|parfois au contraire celle, {suffix}\n2 D|外观|petite et sombre\n2 R|关系从句|où la pendule sonnait\n@end";
        var result = LegacyAnalysisAdapter.Convert(source, raw);
        Assert.Empty(result.Issues);
        Assert.Equal(["3", "4"], result.Analysis.Nodes[1].ChildIds);
        Assert.Equal("parfois au contraire celle,", result.Analysis.Nodes[1].Head);
    }

    private sealed class InlineProgress(Action<SentenceSpinePreview> report) : IProgress<SentenceSpinePreview>
    {
        public void Report(SentenceSpinePreview value) => report(value);
    }

    [Fact]
    public void CompactQuotationsAreLimitedToTheMeasuredPassageSizeAndLiteralTildesRoundTrip()
    {
        Assert.Equal(SentenceQuoteMode.Standard, SentenceAnalysisService.QuoteModeFor(new string('a', 799)));
        Assert.Equal(SentenceQuoteMode.Endpoints, SentenceAnalysisService.QuoteModeFor(new string('a', 800)));
        Assert.Equal(SentenceQuoteMode.Endpoints, SentenceAnalysisService.QuoteModeFor(new string('a', 1600)));
        Assert.Equal(SentenceQuoteMode.Standard, SentenceAnalysisService.QuoteModeFor(new string('a', 1601)));
        Assert.Equal(SentenceAnalysisService.LongInstructions, SentenceAnalysisService.Prompt(true, SentenceQuoteMode.Standard));

        const string source = "The label reads x ~ y.";
        Assert.Equal(SentenceQuoteMode.Verbatim, SentenceAnalysisService.QuoteModeFor(source));
        var literal = LegacyAnalysisAdapter.Convert(source, "@en\n0 S|main|The label reads\n1 N|label|x ~ y\n@end");
        Assert.Empty(literal.Issues);
        Assert.Equal("x ~ y", literal.Analysis.Nodes[1].Head);
    }

    [Fact]
    public async Task ACompactPassageCannotCommitAPartialTreeWithALostAttachment()
    {
        const string verifiedAttachment = "chaque soir après le dîner";
        var source = "Je lis le livre " + new string('a', 810) + " " + verifiedAttachment + ".";
        const string first = "@fr\n0 S|主干|Je lis\n1 N|宾语|le livre\n1 D|时间|un matin inventé\n@end";
        var provider = new PausedProvider(first) { FullQuoteResponse = first.Replace("un matin inventé", verifiedAttachment) };
        provider.Release.TrySetResult("");
        var result = await new SentenceAnalysisService(provider).AnalyzeAsync(source, "zh-Hans", null, null, null);
        Assert.Equal(2, provider.Streams);
        Assert.NotNull(result);
        Assert.Empty(result.Result.Issues);
        Assert.Equal(verifiedAttachment, result.Result.Analysis.Nodes[2].Head);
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
        public System.Collections.Concurrent.ConcurrentBag<string> Seen { get; } = [];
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
            Seen.Add(source);
            yield return new AiStreamEvent("{\"nodes\":[");
            yield return new AiStreamEvent($"[1,null,\"Sentence\",0,{source.Length}]]}}");
        }
    }

    private sealed class PausedProvider(params string[] initial) : IAiProvider
    {
        public int Streams { get; private set; }
        public string? FullQuoteResponse { get; init; }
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
            Streams++;
            if (request.SentenceQuotes == SentenceQuoteMode.Verbatim && FullQuoteResponse is { } full)
            {
                yield return new AiStreamEvent(full);
                yield break;
            }
            foreach (var piece in initial)
                yield return new AiStreamEvent(piece) { ModelId = "resolved-model" };
            Waiting.TrySetResult();
            yield return new AiStreamEvent(await Release.Task);
        }
    }
}
