using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lector.Core.SentenceStudio;

namespace Lector.Core.Tests;

public sealed class QuickReadingTests
{
    private static readonly string[] Fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
        "SentenceSamples", "French-fronted.txt")).ReplaceLineEndings("\n").Trim().Split("\n\n");
    private static readonly string Text = SentenceSourceCleaner.Prepare(Fixture[0]);

    [Fact]
    public async Task OriginalAppearsBeforeNetworkThenBilingualTreeAndOneValidatedRoot()
    {
        var provider = new Replay();
        var previews = new ConcurrentQueue<SentenceSpinePreview>();
        var session = new SentenceAnalysisSession();
        var service = new SentenceAnalysisService(provider) { Session = session };
        var task = service.AnalyzeAsync(Text, "zh-Hans", "zh-Hans", "fixture", "low", default, new ProgressSink(previews.Enqueue));
        Assert.DoesNotContain("\\", Text);
        Assert.Contains(previews.First().Lines, r => r.Head == "on établit deux faits fondamentaux");
        await provider.Parallel.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.False(task.IsCompleted);
            Assert.Contains(previews.SelectMany(p => p.Lines), r => r.Translation == "我们确立了两个基本事实");
        }
        finally { provider.Resume.TrySetResult(); }
        var result = Assert.IsType<SentenceAnalysisResult>(await task);
        Assert.Empty(result.Result.Issues);
        var analysis = result.Result.Analysis;
        var root = Assert.Single(analysis.Nodes, n => n.ParentId is null);
        Assert.Equal(Text, root.Text);
        Assert.Equal("on établit deux faits fondamentaux", root.Head);
        Assert.Equal(3, root.ChildIds.Count);
        Assert.Single(analysis.Segments);
        Assert.All(analysis.Nodes, n => Assert.Equal(Text.Substring(n.StartOffset, n.Length), n.Text));
        var lines = ReadingLine.From(analysis);
        Assert.StartsWith("En visant", lines.First().Head);
        Assert.Equal(3, lines.Count(line => line.Depth == 0));
        Assert.Contains(lines, line => line.Label == "并列主语" && line.Translation == "文化教养倾向和文化能力");
        Assert.Contains(lines, r => r.Translation == "随着人们远离最具正统性的领域");
        Assert.Empty(LegacyAnalysisAdapter.Convert(Text, result.Raw).Issues);
        Assert.Equal(3, provider.Calls.Values.Sum());
        Assert.Equal(1, provider.Checks);
    }

    [Fact]
    public async Task ThreeSectionsCanStartTogetherWithoutChangingTheFinalCards()
    {
        var provider = new Replay { SupportsThreeSentenceSections = true };
        var feed = new ConcurrentQueue<SentenceSpinePreview>();
        var service = new SentenceAnalysisService(provider) { Session = new() };
        var analysis = service.AnalyzeAsync(Text, "zh", "zh", null, null, default, new ProgressSink(feed.Enqueue));
        try
        {
            await provider.Parallel.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await provider.LastStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(analysis.IsCompleted);
            Assert.Equal(3, provider.Calls.Count);
            var preview = ReadingLine.PreviewNodes(Text, feed.Last().Lines);
            Assert.Contains(preview, n => n is { Summary: "研究发现", Translation: "我们确立了两个基本事实" });
            Assert.Contains(preview, n => n.Translation == "随着人们远离最具正统性的领域");
            var index = preview.ToDictionary(n => n.Id);
            foreach (var card in preview)
            {
                Assert.Equal(Text.Substring(card.StartOffset, card.Length), card.Text);
                if (card.ParentId is not { } parent) continue;
                Assert.True(index[parent].Span.Contains(card.Span));
                Assert.Contains(card.Id, index[parent].ChildIds);
                Assert.Equal(index[parent].Depth + 1, card.Depth);
            }
        }
        finally { provider.Resume.TrySetResult(); }
        var verified = Assert.IsType<SentenceAnalysisResult>(await analysis);
        var baseline = Assert.IsType<SentenceAnalysisResult>(await service.AnalyzeAsync(Text, "zh", "zh", null, null));
        Assert.Empty(verified.Result.Issues);
        Assert.Equal(JsonSerializer.Serialize(baseline.Result.Analysis.Nodes), JsonSerializer.Serialize(verified.Result.Analysis.Nodes));
        Assert.DoesNotContain("preview-", verified.Raw);
    }

    [Theory]
    [InlineData("@fr\r\n0 S|主干|Les voix … me réveillent\r\n=|唤醒我|声音……把我唤醒\r\n1 R|qui -> voix|qui montent de la rue\r\n@end")]
    [InlineData("@fr\n0 S|主干|Les voix … me réveillent\n1 R|从句|qui ~ rue\n@end\n")]
    [InlineData("@fr\n0 S|主干|Les voix\n@end\n1 R|从句|qui montent")]
    [InlineData("@fr\n0 S|主干|Les voix\n1 R|从句|qui montent\n")]
    [InlineData("@fr\n0 S|主干|Les voix\n2 R|跳层|qui montent\n@end\n")]
    [InlineData("@fr\n0 S|主干|Les voix\n1 R|未知|mot absent\n@end")]
    [InlineData("@fr\n0 S|主干|Les voix\n@end\u2028@end")]
    [InlineData("```text\n@fr\n0 S|主干|Les voix\n@end\n```")]
    public void IncrementalParsingMatchesWholePayloadValidation(string payload)
    {
        const string source = "Les voix qui montent de la rue me réveillent.";
        var stream = new SentenceOutlineReader.LiveRows(source, 0, 0, true, _ => { });
        for (var i = 0; i < payload.Length; i++) stream.Append(payload.AsSpan(i, 1));
        var actual = LegacyAnalysisAdapter.Convert(source, payload, null, null, null, true, stream);
        var expected = LegacyAnalysisAdapter.Convert(source, payload);
        Assert.Equal(expected.Issues, actual.Issues);
        Assert.Equal(expected.Analysis.Language, actual.Analysis.Language);
        Assert.Equal(JsonSerializer.Serialize(expected.Analysis.Nodes), JsonSerializer.Serialize(actual.Analysis.Nodes));
    }

    [Fact]
    public void EmptyJunctionAndMissingHeadCannotMakeAnUnrelatedSiblingTheParent()
    {
        const string source = "Je lis, elle écrit quand il pleut, mais il dort.";
        ReadingLine[] lines = [];
        var stream = new SentenceOutlineReader.LiveRows(source, 0, 0, true, items => lines = items);
        stream.Append("@fr\n0 S||\n1 M|A|Je lis\n1 C|B|elle écrit\n2 D|unknown|mot absent\n3 R|time|quand il pleut\n1 C|C|mais il dort\n");
        var nodes = ReadingLine.PreviewNodes(source, lines);
        Assert.Equal(new[] { "A", "B", "C" }, nodes.Where(n => n.ParentId is null).Select(n => n.Label));
        Assert.Equal(nodes.Single(n => n.Label == "B").Id, nodes.Single(n => n.Label == "time").ParentId);
    }

    [Fact]
    public async Task RetryReusesOnlyFullyVerifiedPartsAndNeverReusesAnEntireSuccess()
    {
        var provider = new Replay { FailLast = true };
        provider.Resume.SetResult();
        var service = new SentenceAnalysisService(provider) { Session = new() };
        await Assert.ThrowsAsync<TimeoutException>(() => service.AnalyzeAsync(Text, "zh", null, null, null));
        Assert.Equal(2, provider.Calls[2]);
        provider.FailLast = false;
        Assert.NotNull(await service.AnalyzeAsync(Text, "zh", null, null, null));
        Assert.Equal(1, provider.Calls[0]);
        Assert.Equal(1, provider.Calls[1]);
        Assert.Equal(3, provider.Calls[2]);
        Assert.NotNull(await service.AnalyzeAsync(Text, "zh", null, null, null));
        Assert.Equal(2, provider.Calls[0]);
    }

    [Fact]
    public void DoNotSplitAnEmbeddedListOrComparativeApposition()
    {
        Assert.Null(SentencePlan.Create("Elle disait « " + Text + " »"));
        Assert.Null(SentencePlan.Create(Text.Replace("d’autre part", "un autre jour")));
        Assert.Null(SentencePlan.Create(Text.Replace(" : ", " (") + ")"));
        Assert.True(SentencePlan.Create(Text.Replace(" : ", " ; ")) is { Coordinated: false });
        Assert.True(SentencePlan.Create("Je lis " + new string('a', 440) + " ; mais elle préfère " + new string('b', 440))?.Coordinated);
    }

    private sealed class ProgressSink(Action<SentenceSpinePreview> report) : IProgress<SentenceSpinePreview>
    {
        public void Report(SentenceSpinePreview value) => report(value);
    }

    private sealed class Replay : IAiProvider
    {
        public bool FailLast;
        public bool SupportsThreeSentenceSections { get; init; }
        public TaskCompletionSource LastStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Checks;
        public ConcurrentDictionary<int, int> Calls { get; } = new();
        public TaskCompletionSource Parallel { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<AiConnectionStatus> GetStatusAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Checks);
            return Task.FromResult(AiConnectionStatus.Connected);
        }
        public Task<IReadOnlyList<AiModelInfo>> GetModelsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SignInAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SignOutAsync(CancellationToken ct) => throw new NotSupportedException();

        public async IAsyncEnumerable<AiStreamEvent> StreamResponseAsync(AiRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            using var input = JsonDocument.Parse(request.Text);
            Assert.Equal(Text, input.RootElement.GetProperty("context").GetString());
            Assert.Contains("ONLY", AiInstructions.For(request));
            var part = input.RootElement.GetProperty("source").GetString()!;
            var index = part.StartsWith("En visant") ? 0 : part.StartsWith("d’une part") ? 1 : 2;
            Calls.AddOrUpdate(index, 1, (_, n) => n + 1);
            if (index == 2 && FailLast) throw new TimeoutException();
            var raw = Fixture[index + 1];
            yield return new(raw[..raw.IndexOf("@end", StringComparison.Ordinal)]);
            if (index == 0) MatrixStarted.TrySetResult();
            if (index == 2) LastStarted.TrySetResult();
            if (index == 1)
            {
                await MatrixStarted.Task.WaitAsync(ct);
                Parallel.TrySetResult();
            }
            await Resume.Task.WaitAsync(ct);
            yield return new("@end");
        }
        private TaskCompletionSource MatrixStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
