using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Lector.Core;

namespace Lector.Infrastructure.ModelServices;

public sealed class DeepSeekAiProvider : IAiProvider, IDisposable
{
    public const string CredentialFileName = "deepseek-key.dpapi";
    private const string AutomaticModel = "deepseek-flash";
    private const int MaxImageBytes = 32 * 1024 * 1024;
    private const int MaxRequestBytes = 48 * 1024 * 1024;
    private const int MaxImages = 600;
    private readonly HttpClient http;
    private static readonly JsonSerializerOptions RequestFormat = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public DeepSeekAiProvider(string directory) : this(new AiKeyStore(directory, CredentialFileName, "DEEPSEEK_API_KEY"),
        new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        }) { Timeout = TimeSpan.FromSeconds(45) }) { }

    internal DeepSeekAiProvider(AiKeyStore keys, HttpClient http)
    {
        Keys = keys;
        this.http = http;
    }

    public string Name => "DeepSeek";
    public bool UsesExtendedAnalysisDeadline => true;
    public bool SupportsThreeSentenceSections => true;
    public AiKeyStore Keys { get; }

    public Task<AiConnectionStatus> GetStatusAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Keys.IsConfigured ? AiConnectionStatus.Connected : AiConnectionStatus.SignedOut);
    }

    public async Task SignInAsync(CancellationToken ct) => await GetModelsAsync(ct).ConfigureAwait(false);

    public Task SignOutAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Keys.Write(null);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AiModelInfo>> GetModelsAsync(CancellationToken ct) => DiscoverModelsAsync(null, ct);

    public async Task<IReadOnlyList<AiModelInfo>> DiscoverModelsAsync(string? pendingKey, CancellationToken ct, bool useSavedKey = true)
    {
        using var request = Request(HttpMethod.Get, "models", pendingKey ?? await ReadKeyAsync(ct, useSavedKey).ConfigureAwait(false));
        using var response = await SendAsync(request, ct).ConfigureAwait(false);
        await RequireSuccessAsync(response, hasImages: false, ct).ConfigureAwait(false);
        using var catalog = AiJson.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var models = new Dictionary<string, AiModelInfo>(StringComparer.Ordinal);
        foreach (var entry in catalog.RootElement.Items("data"))
        {
            if (entry.Text("id") is not { Length: > 0 } id) continue;
            var levels = entry.Property("effort").Items("supported_levels")
                .Where(level => level.ValueKind == JsonValueKind.String).Select(level => level.GetString()!)
                .Where(level => level is "low" or "high" or "max").Distinct().ToArray();
            models.TryAdd(id, new(id, entry.Text("name") ?? id)
            {
                ReasoningEfforts = levels.Length == 0 ? ["none", "low", "high", "max"] : ["none", .. levels]
            });
        }
        return models.Values.ToArray();
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamResponseAsync(AiRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (!request.PreviewConfirmed) throw new InvalidOperationException("The user turn was not confirmed.");
        var model = string.IsNullOrWhiteSpace(request.ModelId) ? AutomaticModel : request.ModelId;
        var (messages, hasImages) = BuildMessages(request, model, ct);
        var payload = new Dictionary<string, object> { ["model"] = model, ["messages"] = messages, ["stream"] = true };
        var effort = request.Task == "title" ? "none" : request.ReasoningEffort;
        if (effort is "none")
            payload["thinking"] = new { type = "disabled" };
        else if (effort is "low" or "high" or "max")
        {
            payload["thinking"] = new { type = "enabled" };
            payload["reasoning_effort"] = effort;
        }

        using var outgoing = Request(HttpMethod.Post, "chat/completions", await ReadKeyAsync(ct).ConfigureAwait(false));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, RequestFormat);
        if (hasImages && bytes.Length > MaxRequestBytes) throw new AiProviderException(AiRequestFailure.ImageTooLarge);
        outgoing.Content = new ByteArrayContent(bytes);
        outgoing.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        outgoing.Headers.Accept.Add(new("text/event-stream"));
        using var response = await SendAsync(outgoing, ct).ConfigureAwait(false);
        await RequireSuccessAsync(response, hasImages, ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new AiProviderException(AiRequestFailure.Interrupted);
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(body, Encoding.UTF8);
        await foreach (var piece in ReadStreamAsync(reader, model, ct).ConfigureAwait(false))
            yield return piece;
    }

    internal static async IAsyncEnumerable<AiStreamEvent> ReadStreamAsync(TextReader reader, string model,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var data = new StringBuilder();
        var completed = false;
        while (await ReadLineAsync(reader, ct).ConfigureAwait(false) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(line.AsSpan(5).TrimStart());
                if (data.Length > 1024 * 1024) throw new AiProviderException(AiRequestFailure.Interrupted);
            }
            if (line.Length != 0 || data.Length == 0) continue;
            if (data.Equals("[DONE]".AsSpan()))
            {
                if (completed) yield break;
                throw new AiProviderException(AiRequestFailure.Interrupted);
            }
            using var json = AiJson.Parse(data.ToString());
            data.Clear();
            var chunk = json.RootElement;
            if (chunk.Property("error").ValueKind == JsonValueKind.Object)
                throw new AiProviderException(AiRequestFailure.Interrupted);
            model = chunk.Text("model") ?? model;
            foreach (var choice in chunk.Items("choices"))
            {
                var finish = choice.Text("finish_reason");
                if (finish is not null and not "stop") throw new AiProviderException(AiRequestFailure.Interrupted);
                completed |= finish == "stop";
                if (choice.Property("delta").Text("content") is { Length: > 0 } text)
                    yield return new(text) { ModelId = model };
            }
        }
        throw new AiProviderException(AiRequestFailure.Interrupted);
    }

    private static async ValueTask<string?> ReadLineAsync(TextReader reader, CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(TimeSpan.FromMinutes(2));
        try { return await reader.ReadLineAsync(idle.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new AiProviderException(AiRequestFailure.Network); }
        catch (IOException) { throw new AiProviderException(AiRequestFailure.Network); }
    }

    private static (List<object> Messages, bool HasImages) BuildMessages(AiRequest request, string model, CancellationToken ct)
    {
        var messages = new List<object> { new { role = "system", content = AiInstructions.For(request) } };
        IReadOnlyList<AiChatTurn> turns = request.History.Count > 0 ? request.History : [new(ChatRole.User, request.Text)];
        var imageCount = 0;
        var imageBytes = 0L;
        if (request.Image is not null) throw new AiProviderException(AiRequestFailure.InvalidImage);
        foreach (var turn in turns)
        {
            var role = turn.Role == ChatRole.User ? "user" : "assistant";
            if (turn.Images.Count == 0)
            {
                messages.Add(new { role, content = turn.Text });
                continue;
            }
            if (model == "deepseek-v4-pro") throw new AiProviderException(AiRequestFailure.ImageUnsupported);
            if (turn.Role != ChatRole.User) throw new AiProviderException(AiRequestFailure.InvalidImage);
            var content = new List<object>();
            if (!string.IsNullOrWhiteSpace(turn.Text)) content.Add(new { type = "text", text = turn.Text });
            foreach (var image in turn.Images)
            {
                ct.ThrowIfCancellationRequested();
                if (image.Data.Length == 0 || !AiImage.SupportsMediaType(image.MediaType))
                    throw new AiProviderException(AiRequestFailure.InvalidImage);
                imageBytes += (image.Data.LongLength + 2) / 3 * 4;
                if (++imageCount > MaxImages || image.Data.Length > MaxImageBytes || imageBytes > MaxRequestBytes)
                    throw new AiProviderException(AiRequestFailure.ImageTooLarge);
                content.Add(new { type = "image_url", image_url = new { url = $"data:{image.MediaType};base64,{Convert.ToBase64String(image.Data)}" } });
            }
            messages.Add(new { role, content });
        }
        // Chat Completions may interpret a trailing assistant turn as a completion prefix.
        if (request.Task == "title" && turns[^1].Role == ChatRole.Assistant)
            messages.Add(new { role = "user", content = "Write the conversation title now." });
        return (messages, imageCount > 0);
    }

    private async Task<string> ReadKeyAsync(CancellationToken ct, bool useSavedKey = true)
    {
        try { return await Keys.ReadAsync(ct, useSavedKey).ConfigureAwait(false) ?? throw new AiProviderException(AiRequestFailure.Credentials); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new AiProviderException(AiRequestFailure.Credentials);
        }
    }

    private static HttpRequestMessage Request(HttpMethod method, string endpoint, string key)
    {
        if (!AiKeyStore.IsValid(key)) throw new AiProviderException(AiRequestFailure.Credentials);
        var request = new HttpRequestMessage(method, "https://api.deepseek.com/" + endpoint);
        request.Headers.Authorization = new("Bearer", key);
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try { return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new AiProviderException(AiRequestFailure.Network); }
        catch (HttpRequestException) { throw new AiProviderException(AiRequestFailure.Network); }
    }

    private static async Task RequireSuccessAsync(HttpResponseMessage response, bool hasImages, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        string? param = null;
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                using var error = AiJson.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
                param = error.RootElement.Property("error").Text("param");
            }
            catch (Exception error) when (!ct.IsCancellationRequested && error is AiProviderException or IOException or OperationCanceledException or HttpRequestException) { }
        }
        throw new AiProviderException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => AiRequestFailure.Credentials,
            HttpStatusCode.PaymentRequired => AiRequestFailure.Balance,
            HttpStatusCode.TooManyRequests => AiRequestFailure.RateLimit,
            HttpStatusCode.NotFound => AiRequestFailure.Model,
            HttpStatusCode.RequestEntityTooLarge => AiRequestFailure.ImageTooLarge,
            _ when (int)response.StatusCode >= 500 => AiRequestFailure.Service,
            _ when param == "model" => AiRequestFailure.Model,
            _ when hasImages && param?.Contains("image", StringComparison.OrdinalIgnoreCase) == true => AiRequestFailure.InvalidImage,
            _ => AiRequestFailure.Interrupted
        });
    }

    public void Dispose() => http.Dispose();
}
