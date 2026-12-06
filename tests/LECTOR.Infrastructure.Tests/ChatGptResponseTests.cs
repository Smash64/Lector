using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Lector.Core;
using Lector.Core.SentenceStudio;
using Lector.Infrastructure.ChatGpt;

namespace Lector.Infrastructure.Tests;

public sealed class ChatGptResponseTests
{
    private const string Catalog = """
        {"models":[
          {"visibility":"list","slug":"gpt-6.2-sol","display_name":"GPT-6.2 Sol"},
          {"visibility":"list","slug":"other","display_name":"Other","supported_reasoning_levels":[{"effort":"low"}]},
          {"visibility":"hide","slug":"hidden","display_name":"Hidden"}
        ]}
        """;
    private const string Complete = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Example\"}\n\ndata: {\"type\":\"response.completed\"}\n\n";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    private const string Gif = "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";
    private static readonly AiRequest Message = new("chat", "Synthetic message", null, true);

    [Fact]
    public async Task SendsTypedImageContentTogetherWithPlainTextHistory()
    {
        using var provider = Provider(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/models") return Reply(HttpStatusCode.OK, Catalog);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var input = payload.RootElement.GetProperty("input");
            Assert.Equal("Earlier question", input[0].GetProperty("content").GetString());
            Assert.Equal("assistant", input[1].GetProperty("role").GetString());
            Assert.Equal("Earlier answer", input[1].GetProperty("content").GetString());
            Assert.Equal("user", input[2].GetProperty("role").GetString());
            var content = input[2].GetProperty("content");
            Assert.Equal(3, content.GetArrayLength());
            Assert.Equal("input_text", content[0].GetProperty("type").GetString());
            Assert.Equal("Compare these images", content[0].GetProperty("text").GetString());
            Assert.Equal("input_image", content[1].GetProperty("type").GetString());
            Assert.Equal("data:image/png;base64," + Png, content[1].GetProperty("image_url").GetString());
            Assert.Equal("input_image", content[2].GetProperty("type").GetString());
            Assert.Equal("data:image/gif;base64," + Gif, content[2].GetProperty("image_url").GetString());
            Assert.False(payload.RootElement.TryGetProperty("tools", out _));
            return Reply(HttpStatusCode.OK, Complete, "text/event-stream");
        });

        var message = Message with
        {
            History =
            [
                new(ChatRole.User, "Earlier question"),
                new(ChatRole.Assistant, "Earlier answer"),
                new(ChatRole.User, "Compare these images")
                {
                    Images = [new("image/png", Convert.FromBase64String(Png)), new("image/gif", Convert.FromBase64String(Gif))]
                }
            ]
        };
        Assert.Equal("Example", await ReadAsync(provider, message));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendsAnImageWithoutAnArtificialTextPart(bool legacy)
    {
        using var provider = Provider(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/models") return Reply(HttpStatusCode.OK, Catalog);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var item = payload.RootElement.GetProperty("input")[0];
            var image = Assert.Single(item.GetProperty("content").EnumerateArray());
            Assert.Equal("user", item.GetProperty("role").GetString());
            Assert.Equal("input_image", image.GetProperty("type").GetString());
            Assert.Equal("data:image/png;base64," + Png, image.GetProperty("image_url").GetString());
            return Reply(HttpStatusCode.OK, Complete, "text/event-stream");
        });

        var bytes = Convert.FromBase64String(Png);
        var message = new AiRequest("chat", "", legacy ? bytes : null, true);
        if (!legacy)
            message = message with { History = [new(ChatRole.User, "") { Images = [new("image/png", bytes)] }] };
        Assert.Equal("Example", await ReadAsync(provider, message));
    }

    [Fact]
    public async Task RejectsMislabeledInputAndReportsModelImageRejection()
    {
        var requests = 0;
        using var provider = Provider(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/models") return Task.FromResult(Reply(HttpStatusCode.OK, Catalog));
            requests++;
            return Task.FromResult(Reply(HttpStatusCode.BadRequest,
                """{"error":{"code":"subscription_sharing_unsupported_capability","param":"input[0].content[0].type"}}"""));
        });

        var bytes = Convert.FromBase64String(Png);
        AiRequest WithImage(string mediaType) =>
            Message with { History = [new(ChatRole.User, "") { Images = [new(mediaType, bytes)] }] };
        var invalid = await Assert.ThrowsAsync<ChatGptServiceException>(() => ReadAsync(provider, WithImage("image/jpeg")));
        Assert.Equal("image_invalid", invalid.Code);
        Assert.Equal(0, requests);

        var rejected = await Assert.ThrowsAsync<ChatGptServiceException>(() => ReadAsync(provider, WithImage("image/png")));
        Assert.Equal("image_input_not_supported", rejected.Code);
        Assert.Equal("req_synthetic", rejected.RequestId);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task ReturnsOnlyValidatedCompletedImageBlocks()
    {
        var completed = JsonSerializer.Serialize(new
        {
            type = "response.completed", response = new
            {
                output = new[]
                {
                    new { type = "image_generation_call", status = "completed", output_format = "png", result = Png },
                    new { type = "image_generation_call", status = "completed", output_format = "jpeg", result = Png },
                    new { type = "image_generation_call", status = "completed", output_format = "png", result = "https://example.test/image.png" },
                    new { type = "image_generation_call", status = "failed", output_format = "png", result = Png }
                }
            }
        });
        using var provider = Provider(request => Task.FromResult(request.RequestUri!.AbsolutePath == "/v1/models"
            ? Reply(HttpStatusCode.OK, Catalog)
            : Reply(HttpStatusCode.OK, $"data: {completed}\n\n", "text/event-stream")));

        var result = new List<AiStreamEvent>();
        await foreach (var item in provider.StreamResponseAsync(Message, CancellationToken.None))
            result.Add(item);
        var image = Assert.IsType<AiImage>(Assert.Single(result).Image);
        Assert.Equal("image/png", image.MediaType);
        Assert.Equal(Convert.FromBase64String(Png), image.Data);
    }

    [Fact]
    public async Task AcceptsCompletedChatGptStreamWithoutContentType()
    {
        const string wire = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Déjà \"}\r\n\r\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"中文\"}\r\n\r\n" +
            "data: {\"type\":\"response.completed\"}\r\n\r\n";
        using var provider = Provider(request => Task.FromResult(request.RequestUri!.AbsolutePath == "/v1/models"
            ? Reply(HttpStatusCode.OK, Catalog)
            : ReplyWithoutContentType(wire)));

        Assert.Equal("Déjà 中文", await ReadAsync(provider, Message));
    }

    [Theory]
    [InlineData(null, "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Partial\"}\n\n", "interrupted", null)]
    [InlineData(null, "data: {invalid-event\n\n", "invalid_response", "event_data")]
    [InlineData("text/html", Complete, "invalid_response", "content_type")]
    public async Task RejectsUnfinishedMalformedOrExplicitlyNonSseReplies(string? mediaType, string wire, string code, string? parameter)
    {
        using var provider = Provider(request => Task.FromResult(request.RequestUri!.AbsolutePath == "/v1/models"
            ? Reply(HttpStatusCode.OK, Catalog)
            : mediaType is null ? ReplyWithoutContentType(wire) : Reply(HttpStatusCode.OK, wire, mediaType)));

        var failure = await Assert.ThrowsAsync<ChatGptServiceException>(() => ReadAsync(provider, Message));
        Assert.Equal(code, failure.Code);
        Assert.Equal("responses", failure.Operation);
        Assert.Equal(200, failure.HttpStatus);
        Assert.Equal(parameter, failure.Parameter);
    }

    [Fact]
    public async Task SendsSelectedVisibleModelWithSupportedEffortAndOmitsDefaultEffort()
    {
        var sent = new List<(string? Model, string? Effort)>();
        var catalogRequests = 0;
        using var provider = Provider(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/models")
            {
                catalogRequests++;
                return Reply(HttpStatusCode.OK, Catalog);
            }
            Assert.Equal("/v1/responses", request.RequestUri.AbsolutePath);
            using var content = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var body = content.RootElement;
            sent.Add((body.GetProperty("model").GetString(),
                body.TryGetProperty("reasoning", out var reasoning) ? reasoning.GetProperty("effort").GetString() : null));
            return Reply(HttpStatusCode.OK, Complete, "text/event-stream");
        });

        var models = await provider.GetModelsAsync(CancellationToken.None);
        Assert.Collection(models, model =>
        {
            Assert.Equal("gpt-6.2-sol", model.Id);
            Assert.Contains("xhigh", model.ReasoningEfforts);
            Assert.DoesNotContain("none", model.ReasoningEfforts);
        }, model => Assert.Equal(["low"], model.ReasoningEfforts));
        Assert.Equal("Example", await ReadAsync(provider, Message with { ModelId = "other", ReasoningEffort = "low" }));
        Assert.Equal("Example", await ReadAsync(provider, Message));
        Assert.Equal(1, catalogRequests);
        Assert.Equal([("other", "low"), ("gpt-6.2-sol", null)], sent);

        var unavailable = await Assert.ThrowsAsync<ChatGptServiceException>(() => ReadAsync(provider, Message with { ModelId = "hidden" }));
        Assert.Equal("model_unavailable", unavailable.Code);
        var effort = await Assert.ThrowsAsync<ChatGptServiceException>(() => ReadAsync(provider, Message with { ReasoningEffort = "none" }));
        Assert.Equal("reasoning_unavailable", effort.Code);
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public async Task ARejectedCachedModelRefreshesTheCatalogBeforeSendingWithTheNewDefault()
    {
        const string updatedCatalog = """{"models":[{"slug":"new-default","visibility":"list"}]}""";
        var catalogRequests = 0;
        var models = new List<string?>();
        using var provider = Provider(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/models")
                return Reply(HttpStatusCode.OK, ++catalogRequests == 1 ? Catalog : updatedCatalog);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            models.Add(payload.RootElement.GetProperty("model").GetString());
            return models.Count == 2
                ? Reply(HttpStatusCode.NotFound, """{"error":{"code":"model_not_found"}}""")
                : Reply(HttpStatusCode.OK, Complete, "text/event-stream");
        });

        Assert.Equal("Example", await ReadAsync(provider, Message));
        Assert.Equal("Example", await ReadAsync(provider, Message));
        Assert.Equal("Example", await ReadAsync(provider, Message));
        Assert.Equal(2, catalogRequests);
        Assert.Equal(["gpt-6.2-sol", "gpt-6.2-sol", "new-default", "new-default"], models);
    }

    [Fact]
    public async Task CatalogFailuresCanBeRetriedAndExplicitRefreshAlwaysFetches()
    {
        var catalogRequests = 0;
        using var provider = Provider(request => Task.FromResult(request.RequestUri!.AbsolutePath != "/v1/models"
            ? Reply(HttpStatusCode.OK, Complete, "text/event-stream")
            : ++catalogRequests == 1
                ? Reply(HttpStatusCode.ServiceUnavailable, "{}")
                : Reply(HttpStatusCode.OK, Catalog)));

        var failure = await Assert.ThrowsAsync<ChatGptServiceException>(() => ReadAsync(provider, Message));
        Assert.Equal("service_unavailable", failure.Code);
        Assert.Equal("Example", await ReadAsync(provider, Message));
        Assert.Equal("Example", await ReadAsync(provider, Message));
        Assert.Equal(2, catalogRequests);
        Assert.NotEmpty(await provider.GetModelsAsync(CancellationToken.None));
        Assert.Equal(3, catalogRequests);
        Assert.Equal("Example", await ReadAsync(provider, Message));
        Assert.Equal(3, catalogRequests);
    }

    [Fact]
    public async Task SwitchingAccountsDiscardsThePreviousAccountCatalog()
    {
        var store = new ConnectedState();
        var state = await store.LoadAsync(CancellationToken.None);
        state.Accounts.Add(new ChatGptRegistration
        {
            ClientId = "second_client", Subject = "second_subject", Label = "Second account",
            Tokens = new ChatGptTokens
            {
                AccessToken = "second_access", RefreshToken = "second_refresh", ReceivedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), Scopes = ["resource.invoke", "chatgpt.tokens.use.direct"]
            }
        });
        var catalogs = new List<string?>();
        using var provider = Provider(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/models")
            {
                catalogs.Add(request.Headers.Authorization?.Parameter);
                return Task.FromResult(Reply(HttpStatusCode.OK, Catalog));
            }
            return Task.FromResult(Reply(HttpStatusCode.OK, Complete, "text/event-stream"));
        }, store);

        await ReadAsync(provider, Message);
        await provider.SelectAccountAsync("second_client", CancellationToken.None);
        await ReadAsync(provider, Message);
        await ReadAsync(provider, Message);
        await provider.SelectAccountAsync("test_client", CancellationToken.None);
        await ReadAsync(provider, Message);
        Assert.Equal(["initial_access", "second_access", "initial_access"], catalogs);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "high")]
    [InlineData("alternate", null)]
    [InlineData("alternate", "low")]
    public async Task BothStudioModesUseTheSameModelAndEffortAsChat(string? selectedModel, string? selectedEffort)
    {
        const string catalog = """
            {"models":[{"slug":"default","visibility":"list","supported_reasoning_levels":["medium","high"]},
                       {"slug":"alternate","visibility":"list","supported_reasoning_levels":["none","low"]}]}
            """;
        var sent = new List<(string? Model, string? Effort, string? Instructions)>();
        using var provider = Provider(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/models") return Reply(HttpStatusCode.OK, catalog);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var body = payload.RootElement;
            sent.Add((body.GetProperty("model").GetString(),
                body.TryGetProperty("reasoning", out var reasoning) ? reasoning.GetProperty("effort").GetString() : null,
                body.GetProperty("instructions").GetString()));
            return Reply(HttpStatusCode.OK, Complete, "text/event-stream");
        });

        var request = Message with { ModelId = selectedModel, ReasoningEffort = selectedEffort };
        await ReadAsync(provider, request);
        foreach (var task in new[] { SentenceAnalysisService.TaskName, SentenceAnalysisService.LongTaskName })
        {
            await foreach (var delta in provider.StreamResponseAsync(request with { Task = task }, CancellationToken.None))
                Assert.Equal(selectedModel ?? "default", delta.ModelId);
        }
        Assert.Equal(3, sent.Count);
        Assert.All(sent, item => Assert.Equal((selectedModel ?? "default", selectedEffort), (item.Model, item.Effort)));
        Assert.Equal(SentenceAnalysisService.Instructions, sent[1].Instructions);
        Assert.Equal(SentenceAnalysisService.LongInstructions, sent[2].Instructions);
    }

    [Theory]
    [InlineData(SentenceAnalysisService.TaskName)]
    [InlineData(SentenceAnalysisService.LongTaskName)]
    public async Task StudioReportsAnUnavailableEffortWithoutChangingPreferences(string task)
    {
        using var provider = Provider(request =>
        {
            Assert.Equal("/v1/models", request.RequestUri!.AbsolutePath);
            return Task.FromResult(Reply(HttpStatusCode.OK, Catalog));
        });
        var error = await Assert.ThrowsAsync<ChatGptServiceException>(() =>
            ReadAsync(provider, Message with { Task = task, ModelId = "other", ReasoningEffort = "high" }));
        Assert.Equal("reasoning_unavailable", error.Code);
    }

    [Theory]
    [InlineData(400, "{\"error\":{\"code\":\"subscription_sharing_unsupported_capability\",\"param\":\"reasoning.effort\",\"message\":\"provider-only text\"}}",
        "subscription_sharing_unsupported_capability", "reasoning.effort", false)]
    [InlineData(403, "{\"detail\":\"provider-only text\"}", "plan_forbidden", null, true)]
    [InlineData(200, "data: {\"type\":\"response.failed\",\"response\":{\"error\":{\"code\":\"subscription_sharing_usage_limit_exceeded\",\"message\":\"provider-only text\"}}}\n\n",
        "subscription_sharing_usage_limit_exceeded", null, false)]
    public async Task KeepsStructuredHttpAndStreamingErrorsWithoutExposingServerText(int status, string body,
        string code, string? parameter, bool admissionRejected)
    {
        using var provider = Provider(request => Task.FromResult(request.RequestUri!.AbsolutePath == "/v1/models"
            ? Reply(HttpStatusCode.OK, Catalog)
            : Reply((HttpStatusCode)status, body, status == 200 ? "text/event-stream" : "application/json")));

        var failure = await Assert.ThrowsAsync<ChatGptServiceException>(() => ReadAsync(provider, Message));
        Assert.Equal(code, failure.Code);
        Assert.Equal("responses", failure.Operation);
        Assert.Equal(status, failure.HttpStatus);
        Assert.Equal("req_synthetic", failure.RequestId);
        Assert.Equal(parameter, failure.Parameter);
        Assert.Equal(admissionRejected, failure.AdmissionRejected);
        Assert.DoesNotContain("provider-only text", failure.Message);
        Assert.Equal(AiConnectionStatus.Connected, await provider.GetStatusAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("success", 2)]
    [InlineData("rejected", 2)]
    [InlineData("invalid_refresh_token", 1)]
    public async Task UnauthorizedResponseRefreshesOnceAndOnlyTerminalRefreshClearsCredentials(string result, int expectedResponses)
    {
        var refreshes = 0;
        var responses = 0;
        var catalogAccesses = new List<string?>();
        using var provider = Provider(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            switch (path)
            {
                case "/.well-known/openid-configuration":
                    return Reply(HttpStatusCode.OK, """
                        {"issuer":"https://auth.openai.com","authorization_endpoint":"https://auth.openai.com/authorize",
                         "token_endpoint":"https://auth.openai.com/token","jwks_uri":"https://auth.openai.com/keys"}
                        """);
                case "/token":
                    refreshes++;
                    Assert.Contains("grant_type=refresh_token", await request.Content!.ReadAsStringAsync());
                    return result == "invalid_refresh_token"
                        ? Reply(HttpStatusCode.BadRequest, """{"error":"invalid_refresh_token"}""")
                        : Reply(HttpStatusCode.OK, """
                            {"access_token":"renewed_access","refresh_token":"renewed_refresh","expires_in":3600,"token_type":"Bearer"}
                            """);
                case "/v1/models":
                    Assert.Equal(refreshes == 0 ? "initial_access" : "renewed_access", request.Headers.Authorization?.Parameter);
                    catalogAccesses.Add(request.Headers.Authorization?.Parameter);
                    return Reply(HttpStatusCode.OK, Catalog);
                case "/v1/responses":
                    responses++;
                    Assert.Equal(responses == 1 ? "initial_access" : "renewed_access", request.Headers.Authorization?.Parameter);
                    return responses == 2 && result == "success"
                        ? Reply(HttpStatusCode.OK, Complete, "text/event-stream")
                        : Reply(HttpStatusCode.Unauthorized, """{"error":{"code":"subscription_sharing_invalid_user"}}""");
                default: throw new InvalidOperationException("Unexpected mock destination.");
            }
        });

        if (result == "success") Assert.Equal("Example", await ReadAsync(provider, Message));
        else
        {
            var failure = await Assert.ThrowsAsync<ChatGptServiceException>(() => ReadAsync(provider, Message));
            Assert.Equal(result == "rejected" ? "subscription_sharing_invalid_user" : result, failure.Code);
        }
        Assert.Equal(1, refreshes);
        Assert.Equal(expectedResponses, responses);
        Assert.Equal(expectedResponses, catalogAccesses.Count);
        Assert.Equal(result == "invalid_refresh_token" ? AiConnectionStatus.SignedOut : AiConnectionStatus.Connected,
            await provider.GetStatusAsync(CancellationToken.None));
    }

    private static ChatGptAiProvider Provider(Func<HttpRequestMessage, Task<HttpResponseMessage>> send, ConnectedState? store = null) =>
        new(store ?? new ConnectedState(), new HttpClient(new MockHttp(send)), _ => throw new InvalidOperationException("Unexpected sign-in."));

    private static async Task<string> ReadAsync(ChatGptAiProvider provider, AiRequest message)
    {
        var output = new StringBuilder();
        await foreach (var delta in provider.StreamResponseAsync(message, CancellationToken.None)) output.Append(delta.Text);
        return output.ToString();
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string body, string mediaType = "application/json")
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };
        response.Headers.Add("x-request-id", "req_synthetic");
        return response;
    }

    private static HttpResponseMessage ReplyWithoutContentType(string body) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) };

    private sealed class MockHttp(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }

    private sealed class ConnectedState : IChatGptStateStore
    {
        private ChatGptState state = new()
        {
            ActiveClientId = "test_client",
            Accounts = [new ChatGptRegistration
            {
                ClientId = "test_client", Subject = "test_subject", Label = "Test account",
                Tokens = new ChatGptTokens
                {
                    AccessToken = "initial_access", RefreshToken = "initial_refresh", ReceivedAt = DateTimeOffset.UtcNow,
                    ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), Scopes = ["resource.invoke", "chatgpt.tokens.use.direct"]
                }
            }]
        };

        public Task<ChatGptState> LoadAsync(CancellationToken ct) => Task.FromResult(state);
        public Task SaveAsync(ChatGptState updated, CancellationToken ct) { state = updated; return Task.CompletedTask; }
    }
}
