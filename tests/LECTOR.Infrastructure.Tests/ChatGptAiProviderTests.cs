using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lector.Core;
using Lector.Infrastructure.ChatGpt;

namespace Lector.Infrastructure.Tests;

public sealed class ChatGptAiProviderTests
{
    [Fact]
    public async Task DynamicRegistrationUsesNativeCallbackAndStreamsOnlyConfirmedMessages()
    {
        using var remote = new SimulatedOpenAi();
        var state = new InMemoryState();
        using var provider = new ChatGptAiProvider(state, new HttpClient(remote), remote.OpenBrowser);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        Assert.Equal(AiConnectionStatus.SignedOut, await provider.GetStatusAsync(ct));
        await provider.SignInAsync(ct);
        await remote.BrowserCompletion;
        Assert.Equal(AiConnectionStatus.Connected, await provider.GetStatusAsync(ct));
        var account = Assert.Single(await provider.GetAccountsAsync(ct));
        Assert.Equal(SimulatedOpenAi.IssuedClient, account.ClientId);
        Assert.True(account.IsActive);
        Assert.Equal("synthetic@example.test", account.Label);
        Assert.StartsWith("urn:uuid:", state.State.HostId);

        var denied = await Assert.ThrowsAsync<ChatGptServiceException>(async () =>
            await CollectAsync(provider, new AiRequest("chat", "Unconfirmed", null, false), ct));
        Assert.Equal("unconfirmed", denied.Code);
        Assert.Equal(0, remote.ResponseCalls);

        var request = new AiRequest("explain", "Example sentence.", null, true)
        {
            ResponseLanguage = "French", TranslationLanguage = "Chinese"
        };
        Assert.Equal("Synthetic response.", await CollectAsync(provider, request, ct));
        Assert.Equal(1, remote.ResponseCalls);
        remote.InterruptResponses = true;
        var incomplete = await Assert.ThrowsAsync<ChatGptServiceException>(async () => await CollectAsync(provider, request, ct));
        Assert.Equal("interrupted", incomplete.Code);

        await provider.SignOutAsync(ct);
        Assert.True(remote.Revoked);
        Assert.Equal(AiConnectionStatus.SignedOut, await provider.GetStatusAsync(ct));
        Assert.Equal(SimulatedOpenAi.IssuedClient, Assert.Single(await provider.GetAccountsAsync(ct)).ClientId);
        Assert.Null(state.State.Active!.Tokens);
    }

    [Fact]
    public async Task AnIdentityGrantAloneCannotSendRequests()
    {
        using var remote = new SimulatedOpenAi { AllowPlan = false };
        using var provider = new ChatGptAiProvider(new InMemoryState(), new HttpClient(remote), remote.OpenBrowser);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var denied = await Assert.ThrowsAsync<ChatGptServiceException>(() => provider.SignInAsync(timeout.Token));
        await remote.BrowserCompletion;
        Assert.Equal("plan_not_enabled", denied.Code);
        Assert.Equal(AiConnectionStatus.SignedOut, await provider.GetStatusAsync(timeout.Token));
        Assert.Empty(await provider.GetModelsAsync(timeout.Token));
        Assert.Equal(0, remote.ResponseCalls);
    }

    private static async Task<string> CollectAsync(IAiProvider provider, AiRequest request, CancellationToken ct)
    {
        var result = new StringBuilder();
        await foreach (var delta in provider.StreamResponseAsync(request, ct)) result.Append(delta.Text);
        return result.ToString();
    }

    private sealed class InMemoryState : IChatGptStateStore
    {
        public ChatGptState State { get; private set; } = new();
        public Task<ChatGptState> LoadAsync(CancellationToken ct) => Task.FromResult(State);
        public Task SaveAsync(ChatGptState state, CancellationToken ct) { State = state; return Task.CompletedTask; }
    }

    private sealed class SimulatedOpenAi : HttpMessageHandler
    {
        public const string IssuedClient = "oaiapp_simulated_lector";
        private const string Issuer = "https://auth.openai.com";
        private const string Resource = "https://api.openai.com/v1";
        private readonly RSA key = RSA.Create(2048);
        private Dictionary<string, string> authorization = [];
        public Task BrowserCompletion { get; private set; } = Task.CompletedTask;
        public bool AllowPlan { get; init; } = true;
        public bool InterruptResponses { get; set; }
        public bool Revoked { get; private set; }
        public int ResponseCalls { get; private set; }

        public void OpenBrowser(Uri uri)
        {
            Assert.Equal(Issuer + "/api/accounts/authorize", uri.GetLeftPart(UriPartial.Path));
            authorization = Form(uri.Query.TrimStart('?'));
            Assert.Equal("dynamic_agent_client", authorization["client_id"]);
            Assert.Equal("LECTOR", authorization["agent_name_hint"]);
            Assert.Equal(Resource, authorization["resource"]);
            Assert.Equal("S256", authorization["code_challenge_method"]);
            Assert.Contains("chatgpt.tokens.use.direct", authorization["scope"]);
            Assert.StartsWith("urn:uuid:", authorization["ext_agent_host_id"]);
            BrowserCompletion = SendCallbackAsync();
        }

        private async Task SendCallbackAsync()
        {
            using var browser = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(6) };
            var redirect = authorization["redirect_uri"];
            Assert.StartsWith("http://127.0.0.1:", redirect);
            using var invalid = await browser.GetAsync(redirect + $"?state=invalid&code=code&client_id={IssuedClient}");
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var result = await browser.GetAsync(redirect + $"?state={authorization["state"]}&code=code&client_id={IssuedClient}");
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (request.RequestUri!.AbsoluteUri)
            {
                case Issuer + "/.well-known/openid-configuration":
                    return Json(new
                    {
                        issuer = Issuer, authorization_endpoint = Issuer + "/api/accounts/authorize",
                        token_endpoint = Issuer + "/api/accounts/oauth/token", jwks_uri = Issuer + "/keys",
                        revocation_endpoint = Issuer + "/revoke"
                    });
                case Issuer + "/api/accounts/oauth/token":
                {
                    var parameters = Form(await request.Content!.ReadAsStringAsync(cancellationToken));
                    Assert.Equal("authorization_code", parameters["grant_type"]);
                    Assert.Equal(IssuedClient, parameters["client_id"]);
                    Assert.Equal(authorization["redirect_uri"], parameters["redirect_uri"]);
                    Assert.Equal(Resource, parameters["resource"]);
                    Assert.Equal(authorization["code_challenge"], Encode(SHA256.HashData(Encoding.ASCII.GetBytes(parameters["code_verifier"]))));
                    return Json(new
                    {
                        id_token = IdToken(), access_token = "synthetic_access", refresh_token = "synthetic_refresh",
                        expires_in = 3600, token_type = "Bearer",
                        scope = AllowPlan ? authorization["scope"] : "openid email profile"
                    });
                }
                case Issuer + "/keys":
                {
                    var parameters = key.ExportParameters(false);
                    return Json(new { keys = new[] { new { kid = "test", kty = "RSA", alg = "RS256",
                        n = Encode(parameters.Modulus!), e = Encode(parameters.Exponent!) } } });
                }
                case Resource + "/models":
                    Assert.Equal("Bearer synthetic_access", request.Headers.Authorization?.ToString());
                    return Json(new { models = new[] { new { visibility = "hidden", slug = "hidden", display_name = "Hidden" },
                        new { visibility = "list", slug = "visible", display_name = "Visible" } } });
                case Resource + "/responses":
                {
                    ResponseCalls++;
                    Assert.Equal("Bearer synthetic_access", request.Headers.Authorization?.ToString());
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                    Assert.Equal("visible", body.RootElement.GetProperty("model").GetString());
                    Assert.False(body.RootElement.GetProperty("store").GetBoolean());
                    Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
                    Assert.Contains("syntax", body.RootElement.GetProperty("instructions").GetString());
                    Assert.Contains("Chinese", body.RootElement.GetProperty("instructions").GetString());
                    Assert.Equal("Example sentence.", body.RootElement.GetProperty("input")[0].GetProperty("content").GetString());
                    var output = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Synthetic response.\"}\n\n";
                    if (!InterruptResponses) output += "data: {\"type\":\"response.completed\"}\n\n";
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(output, Encoding.UTF8, "text/event-stream") };
                }
                case Issuer + "/revoke":
                {
                    var parameters = Form(await request.Content!.ReadAsStringAsync(cancellationToken));
                    Assert.Equal(IssuedClient, parameters["client_id"]);
                    Assert.Equal("synthetic_refresh", parameters["token"]);
                    Revoked = true;
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                default: throw new InvalidOperationException("Unexpected mock destination.");
            }
        }

        private string IdToken()
        {
            var payload = Encode(JsonSerializer.SerializeToUtf8Bytes(new
            {
                iss = Issuer, aud = IssuedClient, sub = "synthetic-user", email = "synthetic@example.test",
                exp = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(), iat = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                nonce = authorization["nonce"]
            }));
            var header = Encode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", kid = "test" }));
            var signature = key.SignData(Encoding.ASCII.GetBytes(header + "." + payload), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return $"{header}.{payload}.{Encode(signature)}";
        }

        private static Dictionary<string, string> Form(string values) => values.Split('&').Select(pair => pair.Split('=', 2))
            .ToDictionary(pair => WebUtility.UrlDecode(pair[0]), pair => WebUtility.UrlDecode(pair[1]));
        private static string Encode(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

        protected override void Dispose(bool disposing) { if (disposing) key.Dispose(); base.Dispose(disposing); }
    }
}
