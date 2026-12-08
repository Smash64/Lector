using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Lector.Core;
using Lector.Core.SentenceStudio;
using Lector.Infrastructure.ModelServices;
using Xunit;

namespace Lector.Infrastructure.Tests;

public sealed class ModelServiceTests
{
    [Fact]
    public async Task DeepSeekUsesTheOfficialCatalogAndStreamsOnlyAnswerContent()
    {
        using var fixture = new TestProfile();
        fixture.Keys.Write("test-fixture-key");
        using var provider = new DeepSeekAiProvider(fixture.Keys, new HttpClient(new Remote(async (request, ct) =>
        {
            Assert.Equal("api.deepseek.com", request.RequestUri!.Host);
            Assert.Equal("test-fixture-key", request.Headers.Authorization?.Parameter);
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/models", request.RequestUri.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"deepseek-flash","name":"Flash","effort":{"supported_levels":["low","max"]}}]}""")
                };
            }

            Assert.Equal("/chat/completions", request.RequestUri.AbsolutePath);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var json = payload.RootElement;
            Assert.Equal("deepseek-flash", json.GetProperty("model").GetString());
            Assert.Equal("enabled", json.GetProperty("thinking").GetProperty("type").GetString());
            Assert.Equal("low", json.GetProperty("reasoning_effort").GetString());
            Assert.True(json.GetProperty("stream").GetBoolean());
            var messages = json.GetProperty("messages");
            Assert.Equal(new[] { "system", "user", "assistant", "user" },
                messages.EnumerateArray().Select(message => message.GetProperty("role").GetString()));
            Assert.Contains("Respond in zh-Hans.", messages[0].GetProperty("content").GetString());
            Assert.Equal("data:image/png;base64,AQID", messages[3].GetProperty("content")[1]
                .GetProperty("image_url").GetProperty("url").GetString());
            return StreamReply("""
                : keep-alive

                data: {"model":"deepseek-flash","choices":[{"delta":{"reasoning_content":"private reasoning"},"finish_reason":null}]}

                data: {"model":"deepseek-flash","choices":[{"delta":{"content":"你好"},"finish_reason":null}]}

                data: {"choices":[{"delta":{"content":"。"},"finish_reason":"stop"}]}

                data: [DONE]

                """ + "\n");
        })));
        var model = Assert.Single(await provider.GetModelsAsync(default));
        Assert.Equal(new[] { "none", "low", "max" }, model.ReasoningEfforts);
        var parts = await Collect(provider.StreamResponseAsync(new("explain", "图中是什么？", null, true)
        {
            History =
            [
                new(ChatRole.User, "此前的问题"),
                new(ChatRole.Assistant, "此前的回复"),
                new(ChatRole.User, "图中是什么？") { Images = [new("image/png", [1, 2, 3])] }
            ],
            ResponseLanguage = "zh-Hans",
            ReasoningEffort = "low"
        }, default));
        Assert.Equal("你好。", string.Concat(parts.Select(piece => piece.Text)));
        Assert.All(parts, part => Assert.Equal("deepseek-flash", part.ModelId));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, AiRequestFailure.Credentials)]
    [InlineData(HttpStatusCode.PaymentRequired, AiRequestFailure.Balance)]
    [InlineData(HttpStatusCode.TooManyRequests, AiRequestFailure.RateLimit)]
    public async Task DeepSeekReportsActionableErrors(HttpStatusCode status, AiRequestFailure failure)
    {
        using var fixture = new TestProfile();
        using var provider = new DeepSeekAiProvider(fixture.Keys, new HttpClient(new Remote((_, _) =>
            Task.FromResult(new HttpResponseMessage(status)))));
        var error = await Assert.ThrowsAsync<AiProviderException>(() => provider.DiscoverModelsAsync("dummy-key", default));
        Assert.Equal(failure, error.Failure);
    }

    [Theory]
    [InlineData("length", true)]
    [InlineData("stop", false)]
    [InlineData(null, true)]
    public async Task DeepSeekDoesNotCompleteATruncatedStream(string? reason, bool terminal)
    {
        using var source = new StringReader($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"partial\"}},\"finish_reason\":{JsonSerializer.Serialize(reason)}}}]}}\n\n" +
            (terminal ? "data: [DONE]\n\n" : ""));
        var error = await Assert.ThrowsAsync<AiProviderException>(() => Collect(DeepSeekAiProvider.ReadStreamAsync(source, "fixture", default)));
        Assert.Equal(AiRequestFailure.Interrupted, error.Failure);
    }

    [Fact]
    public async Task GeminiOnlyEmitsAssistantDeltasAndRequiresASuccessEvent()
    {
        var output = new GeminiCliAiProvider.Output(null);
        using var input = new StringReader("""
            {"type":"init","model":"gemini-fixture"}
            {"type":"message","role":"user","content":"question"}
            {"type":"message","role":"assistant","content":"主干","delta":true}
            {"type":"message","role":"assistant","content":"与从句","delta":true}
            {"type":"result","status":"success"}
            """);
        var parts = await Collect(output.ReadAsync(input, default));
        Assert.True(output.Completed);
        Assert.Equal("主干与从句", string.Concat(parts.Select(piece => piece.Text)));
        Assert.All(parts, part => Assert.Equal("gemini-fixture", part.ModelId));
    }

    [Fact]
    public async Task AntigravityRequiresTheRestrictedAgentAndNeverDuplicatesTheFinalText()
    {
        var output = new AntigravityCliAiProvider.Output("lector-fixture", "auto");
        using var input = new StringReader("""
            {"event":"init","init":{"agent":"lector-fixture","model":"selected","permission_mode":"strict","tools":[]}}
            {"event":"step_update","step_update":{"step_type":"user_input","text_delta":"don't use this"}}
            {"event":"step_update","step_update":{"step_type":"agent_response","state":"ACTIVE","text_delta":"主体"}}
            {"event":"step_update","step_update":{"step_type":"agent_response","state":"DONE","text_delta":"部分"}}
            {"event":"result","result":{"status":"SUCCESS","response":"主体部分"}}
            """);
        var parts = await Collect(output.ReadAsync(input, default));
        Assert.True(output.Completed);
        Assert.Equal("主体部分", string.Concat(parts.Select(piece => piece.Text)));
        Assert.All(parts, part => Assert.Equal("selected", part.ModelId));

        var incompatible = new AntigravityCliAiProvider.Output("lector-fixture", null);
        using var unrestricted = new StringReader("""{"event":"init","init":{"agent":"lector-fixture","permission_mode":"always-proceed"}}""");
        Assert.Equal(AiRequestFailure.Setup,
            (await Assert.ThrowsAsync<AiProviderException>(() => Collect(incompatible.ReadAsync(unrestricted, default)))).Failure);
    }

    [Fact]
    public void CliStartupUsesExplicitPermissionSettingsAndPassesOnlyDataToStdin()
    {
        using var fixture = new TestProfile();
        var geminiFolder = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "gemini")).FullName;
        var gemini = GeminiCliAiProvider.CreateStartInfo("node.exe", "gemini.js", "gemini-fixture", geminiFolder, "fixture-key");
        Assert.False(gemini.UseShellExecute);
        Assert.True(gemini.RedirectStandardInput);
        Assert.Contains("--admin-policy", gemini.ArgumentList);
        Assert.Contains("decision = \"deny\"", File.ReadAllText(Path.Combine(geminiFolder, "reading.toml")));
        Assert.Equal("fixture-key", gemini.Environment["GEMINI_API_KEY"]);
        Assert.DoesNotContain("fixture-key", gemini.ArgumentList);

        var antigravity = AntigravityCliAiProvider.CreateStartInfo("agy.exe", fixture.DirectoryPath, "lector-fixture", "slug", "high");
        Assert.Contains("--settings", antigravity.ArgumentList);
        Assert.False(antigravity.UseShellExecute);
        Assert.DoesNotContain("--dangerously-skip-permissions", antigravity.ArgumentList);
        using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.DirectoryPath, "reading-settings.json")));
        Assert.Equal("strict", settings.RootElement.GetProperty("toolPermission").GetString());
        Assert.Contains("command(*)", settings.RootElement.GetProperty("permissions").GetProperty("deny")
            .EnumerateArray().Select(rule => rule.GetString()));

        const string passage = "@document: l’été à l’aube. & | %";
        var prompt = TextCliProcess.MakePrompt(new(SentenceAnalysisService.TaskName, passage, null, true));
        Assert.DoesNotContain('@', prompt);
        using var input = JsonDocument.Parse(prompt[(prompt.IndexOf('\n') + 1)..]);
        Assert.Equal(passage, input.RootElement.GetProperty("input").GetString());
        Assert.Contains("@end", input.RootElement.GetProperty("instructions").GetString());
    }

    [Fact]
    public async Task KeysAreProtectedAndCanBeChangedOrRemoved()
    {
        using var fixture = new TestProfile();
        Assert.False(fixture.Keys.HasSavedKey);
        fixture.Keys.Write("first-example-only");
        var file = Path.Combine(fixture.DirectoryPath, "test-key.dpapi");
        Assert.DoesNotContain("first-example-only", Encoding.UTF8.GetString(File.ReadAllBytes(file)));
        Assert.Equal("first-example-only", await fixture.Keys.ReadAsync(default));
        fixture.Keys.Write("replacement-example-only");
        Assert.Equal("replacement-example-only", await fixture.Keys.ReadAsync(default));
        fixture.Keys.Write(null);
        Assert.False(fixture.Keys.HasSavedKey);
    }

    private static async Task<List<AiStreamEvent>> Collect(IAsyncEnumerable<AiStreamEvent> stream)
    {
        var parts = new List<AiStreamEvent>();
        await foreach (var part in stream) parts.Add(part);
        return parts;
    }

    private static HttpResponseMessage StreamReply(string events) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(events, Encoding.UTF8, "text/event-stream")
    };

    private sealed class Remote(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    private sealed class TestProfile : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("LECTOR-model-test-");
        internal string DirectoryPath => directory.FullName;
        internal AiKeyStore Keys => new(directory.FullName, "test-key.dpapi", "LECTOR_TEST_KEY_" + directory.Name);
        public void Dispose() => directory.Delete(recursive: true);
    }
}
