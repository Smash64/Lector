using System.Collections.Immutable;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lector.Core;
using Lector.Core.SentenceStudio;

namespace Lector.Infrastructure.ChatGpt;

public sealed class ChatGptServiceException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
    public string? Operation { get; init; }
    public int? HttpStatus { get; init; }
    public string? RequestId { get; init; }
    public string? Parameter { get; init; }
    public bool AdmissionRejected { get; init; }
}

internal sealed class OpenAiChatGptProtocol(HttpClient http)
{
    private static readonly Uri Issuer = new("https://auth.openai.com");
    public const string Resource = "https://api.openai.com/v1";
    public const string DynamicClient = "dynamic_agent_client";
    private const string Scopes = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    private const int MaxImageRequestBytes = 512_000_000;
    private const int MaxImagesPerRequest = 1_500;

    public sealed record Identity(string Subject, string? Name, string? Email);
    public sealed record Discovery(Uri Authorization, Uri Token, Uri Keys, Uri? Revocation);

    public async Task<Discovery> DiscoverAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Issuer, "/.well-known/openid-configuration"));
        using var json = await SendJsonAsync(request, ct).ConfigureAwait(false);
        var root = json.RootElement;
        if (String(root, "issuer") != Issuer.AbsoluteUri.TrimEnd('/')) throw InvalidDiscovery();
        return new Discovery(TrustedEndpoint(root, "authorization_endpoint"), TrustedEndpoint(root, "token_endpoint"),
            TrustedEndpoint(root, "jwks_uri"), root.TryGetProperty("revocation_endpoint", out _)
                ? TrustedEndpoint(root, "revocation_endpoint") : null);
    }

    public static Uri AuthorizationUri(Discovery discovery, string redirect, string host, string state, string nonce,
        string verifier, string? issued, string? email, bool reconsent)
    {
        var values = new Dictionary<string, string>
        {
            ["client_id"] = issued ?? DynamicClient, ["response_type"] = "code",
            ["redirect_uri"] = redirect, ["ext_agent_host_id"] = host, ["resource"] = Resource,
            ["scope"] = Scopes, ["state"] = state, ["nonce"] = nonce,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
        };
        if (issued is null) values.Add("agent_name_hint", "LECTOR");
        if (!string.IsNullOrWhiteSpace(email)) values.Add("login_hint", email);
        if (reconsent) values.Add("prompt", "consent");
        return new UriBuilder(discovery.Authorization)
        {
            Query = string.Join("&", values.Select(pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value)}"))
        }.Uri;
    }

    public Task<JsonDocument> ExchangeAsync(Discovery discovery, string code, string client, string verifier,
        string redirect, CancellationToken ct) => TokenAsync(discovery,
            new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code,
                ["client_id"] = client, ["code_verifier"] = verifier, ["redirect_uri"] = redirect, ["resource"] = Resource }, ct);

    public Task<JsonDocument> RefreshAsync(Discovery discovery, string client, string refresh, CancellationToken ct) =>
        TokenAsync(discovery, new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["client_id"] = client,
            ["refresh_token"] = refresh, ["resource"] = Resource }, ct);

    private async Task<JsonDocument> TokenAsync(Discovery discovery, Dictionary<string, string> fields, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, discovery.Token) { Content = new FormUrlEncodedContent(fields) };
        return await SendJsonAsync(request, ct).ConfigureAwait(false);
    }

    public async Task<Identity> VerifyIdentityAsync(Discovery discovery, string token, string client, string? nonce,
        DateTimeOffset at, CancellationToken ct)
    {
        try
        {
            var segments = token.Split('.');
            if (segments.Length != 3) throw InvalidIdentity();
            using var header = JsonDocument.Parse(DecodeBase64Url(segments[0]));
            var keyId = String(header.RootElement, "kid");
            if (string.IsNullOrEmpty(keyId) || String(header.RootElement, "alg") != "RS256") throw InvalidIdentity();

            using var keys = await IdentityKeysAsync(discovery.Keys, ct).ConfigureAwait(false);
            var matchingKeys = keys.RootElement.GetProperty("keys").EnumerateArray().Where(key =>
                String(key, "kid") == keyId && String(key, "kty") == "RSA" &&
                String(key, "use") is null or "sig" && String(key, "alg") is null or "RS256").ToArray();
            if (matchingKeys.Length != 1) throw IdentityVerificationUnavailable();

            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters
            {
                Modulus = DecodeBase64Url(String(matchingKeys[0], "n") ?? ""),
                Exponent = DecodeBase64Url(String(matchingKeys[0], "e") ?? "")
            });
            if (!rsa.VerifyData(Encoding.ASCII.GetBytes($"{segments[0]}.{segments[1]}"), DecodeBase64Url(segments[2]),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw InvalidIdentity();

            using var payload = JsonDocument.Parse(DecodeBase64Url(segments[1]));
            var claims = payload.RootElement;
            var subject = String(claims, "sub");
            var party = String(claims, "azp");
            var now = at.ToUnixTimeSeconds();
            var audience = claims.GetProperty("aud");
            var audiences = audience.ValueKind == JsonValueKind.String ? [audience.GetString()] :
                audience.EnumerateArray().Select(value => value.GetString()).ToArray();
            if (String(claims, "iss") != Issuer.AbsoluteUri.TrimEnd('/') || string.IsNullOrWhiteSpace(subject) ||
                !audiences.Contains(client, StringComparer.Ordinal) || (party is not null && party != client) ||
                (audiences.Length > 1 && party != client) || !Number(claims, "exp", out var expires) || expires < now - 5 ||
                !Number(claims, "iat", out var issuedAt) || issuedAt > now + 5 ||
                (claims.TryGetProperty("nbf", out _) && (!Number(claims, "nbf", out var notBefore) || notBefore > now + 5)) ||
                (nonce is not null && String(claims, "nonce") != nonce))
                throw InvalidIdentity();

            return new Identity(subject, String(claims, "name"), String(claims, "email"));
        }
        catch (Exception error) when (error is FormatException or JsonException or InvalidOperationException
            or KeyNotFoundException or CryptographicException && error is not ChatGptServiceException)
        {
            throw InvalidIdentity();
        }
    }

    private async Task<JsonDocument> IdentityKeysAsync(Uri uri, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        try
        {
            var keys = await SendJsonAsync(request, ct).ConfigureAwait(false);
            if (keys.RootElement.ValueKind == JsonValueKind.Object && keys.RootElement.TryGetProperty("keys", out var entries) &&
                entries.ValueKind == JsonValueKind.Array) return keys;
            keys.Dispose();
            throw IdentityVerificationUnavailable();
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException ||
            error is ChatGptServiceException failure && failure.Code != "identity_verification_unavailable")
        {
            throw IdentityVerificationUnavailable();
        }
    }

    public static string[] GrantedScopes(JsonElement fields, string[]? prior = null) =>
        String(fields, "scope")?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? prior ??
            throw new ChatGptServiceException("invalid_token_response", "ChatGPT did not confirm the granted permissions.");

    public static ChatGptTokens ReadTokens(JsonElement fields, string[] granted, DateTimeOffset receivedAt)
    {
        var accessToken = String(fields, "access_token");
        var refreshToken = String(fields, "refresh_token");
        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(refreshToken) ||
            !string.Equals(String(fields, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase) ||
            !Number(fields, "expires_in", out var expiresIn) || expiresIn < 1 || expiresIn > TimeSpan.FromDays(365).TotalSeconds)
            throw new ChatGptServiceException("invalid_token_response", "ChatGPT returned incomplete credentials.");
        var idToken = String(fields, "id_token");
        if (fields.TryGetProperty("id_token", out _) && string.IsNullOrWhiteSpace(idToken)) throw InvalidIdentity();
        return new ChatGptTokens
        {
            AccessToken = accessToken, RefreshToken = refreshToken, IdToken = idToken,
            Scopes = granted, ReceivedAt = receivedAt, ExpiresAt = receivedAt.AddSeconds(expiresIn)
        };
    }

    public async Task<IReadOnlyList<AiModelInfo>> GetModelsAsync(string access, CancellationToken ct)
    {
        using var request = AuthenticatedRequest(HttpMethod.Get, "models", access);
        using var json = await SendJsonAsync(request, ct, "models").ConfigureAwait(false);
        var entries = Member(json.RootElement, "models");
        if (entries.ValueKind != JsonValueKind.Array) throw InvalidJson("models");
        return entries.EnumerateArray().Where(model => String(model, "visibility") == "list" &&
                !string.IsNullOrWhiteSpace(String(model, "slug")))
            .Select(model =>
            {
                var slug = String(model, "slug")!;
                return new AiModelInfo(slug, String(model, "display_name") ?? slug)
                {
                    ReasoningEfforts = ReasoningEfforts(model, slug)
                };
            })
            .DistinctBy(model => model.Id).ToImmutableArray();
    }

    private static IReadOnlyList<string> ReasoningEfforts(JsonElement model, string slug)
    {
        var levels = Member(model, "supported_reasoning_levels");
        if (levels.ValueKind == JsonValueKind.Array)
            return levels.EnumerateArray().Select(level => level.ValueKind == JsonValueKind.String
                    ? level.GetString() : String(level, "effort"))
                .OfType<string>().Where(effort => effort is "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max")
                .Distinct(StringComparer.Ordinal).ToImmutableArray();

        // The account catalog guarantees model IDs. Fall back to documented efforts for known IDs.
        return slug switch
        {
            "gpt-6.2-astra" or "gpt-6.2-sol" or "gpt-6.1-sol" or "gpt-6-astra" => ["low", "medium", "high", "xhigh", "max"],
            "gpt-6.1-terra" or "gpt-6-sol" or "gpt-6-luna" or "gpt-5.6" or "gpt-5.6-sol" or "gpt-5.6-terra" or "gpt-5.6-luna"
                => ["none", "low", "medium", "high", "xhigh", "max"],
            "gpt-5.5" => ["none", "low", "medium", "high", "xhigh"],
            _ => []
        };
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(string access, string model, AiRequest input,
        [EnumeratorCancellation] CancellationToken ct)
    {
        const string operation = "responses";
        var (history, hasImages) = BuildResponseInput(input, ct);
        using var request = AuthenticatedRequest(HttpMethod.Post, operation, access);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var payload = new Dictionary<string, object>
        {
            ["model"] = model, ["input"] = history, ["instructions"] = Instructions(input),
            ["stream"] = true, ["store"] = false
        };
        if (!string.IsNullOrWhiteSpace(input.ReasoningEffort)) payload["reasoning"] = new { effort = input.ReasoningEffort };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (hasImages && bytes.Length > MaxImageRequestBytes)
            throw Failure("image_request_too_large", operation);
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

        using var response = await SendAsync(request, operation, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await ReadErrorAsync(response, operation, ct).ConfigureAwait(false);
            var code = ResponseErrorCode(error.Code, error.Parameter, hasImages);
            throw code == error.Code ? error : Failure(code, operation, response, error.Parameter, error.AdmissionRejected);
        }
        // The ChatGPT direct route can omit Content-Type even when it returns valid SSE.
        // Both paths still require a response.completed event before accepting the reply.
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not null && !mediaType.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
            throw Failure("invalid_response", operation, response, "content_type");
        await using var stream = await ReadStreamAsync(response, operation, ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var data = new StringBuilder();
        var reportedModel = input.Task is SentenceAnalysisService.TaskName or SentenceAnalysisService.LongTaskName ? model : null;
        while (await ReadLineAsync(reader, response, ct).ConfigureAwait(false) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(line.AsSpan(line.Length > 5 && line[5] == ' ' ? 6 : 5));
            }
            if (line.Length != 0 || data.Length == 0) continue;
            if (data.Equals("[DONE]".AsSpan())) break;
            using var eventJson = ParseStreamEvent(data.ToString(), response);
            data.Clear();
            var item = eventJson.RootElement;
            var eventType = String(item, "type");
            if (eventType == "response.completed")
            {
                foreach (var image in CompletedImages(Member(item, "response")))
                    yield return new AiStreamEvent("", image) { ModelId = reportedModel };
                yield break;
            }
            if (eventType == "response.output_text.delta" && String(item, "delta") is { Length: > 0 } text)
                yield return new AiStreamEvent(text) { ModelId = reportedModel };
            if (eventType is "response.failed" or "response.incomplete" or "error")
            {
                var details = eventType == "error" ? item : Member(item, "response");
                var code = ErrorCode(details) ?? (eventType == "response.incomplete" ? "response_incomplete" : "stream_failed");
                var parameter = ErrorParameter(details);
                throw Failure(ResponseErrorCode(code, parameter, hasImages), operation, response, parameter);
            }
        }
        throw Failure("interrupted", operation, response);
    }

    private static (List<object> History, bool HasImages) BuildResponseInput(AiRequest request, CancellationToken ct)
    {
        IReadOnlyList<AiChatTurn> turns = request.History.Count == 0
            ? [new(ChatRole.User, request.Text)] : request.History;
        var history = new List<object>(turns.Count);
        var imageCount = 0;
        var base64Bytes = 0L;
        for (var i = 0; i < turns.Count; i++)
        {
            var turn = turns[i];
            var role = turn.Role == ChatRole.User ? "user" : "assistant";
            var images = turn.Images;
            if (i == turns.Count - 1 && request.Image is { } legacy)
            {
                var mediaType = ImageMediaType(legacy) ?? throw Failure("image_invalid", "responses");
                images = [.. images, new(mediaType, legacy)];
            }
            if (images.Count == 0)
            {
                history.Add(new { role, content = turn.Text });
                continue;
            }
            if (turn.Role != ChatRole.User)
                throw Failure("image_invalid", "responses");

            var content = new List<object>();
            if (!string.IsNullOrWhiteSpace(turn.Text))
                content.Add(new { type = "input_text", text = turn.Text });
            foreach (var image in images)
            {
                ct.ThrowIfCancellationRequested();
                var mediaType = ImageMediaType(image.Data);
                if (mediaType is null || !string.Equals(mediaType, image.MediaType, StringComparison.OrdinalIgnoreCase))
                    throw Failure("image_invalid", "responses");
                base64Bytes += ((image.Data.LongLength + 2) / 3) * 4;
                if (++imageCount > MaxImagesPerRequest || base64Bytes > MaxImageRequestBytes)
                    throw Failure("image_request_too_large", "responses");
                content.Add(new { type = "input_image", image_url = $"data:{mediaType};base64,{Convert.ToBase64String(image.Data)}", detail = "auto" });
            }
            history.Add(new { role, content });
        }
        return (history, imageCount > 0);
    }

    private static IEnumerable<AiImage> CompletedImages(JsonElement response)
    {
        var output = Member(response, "output");
        if (output.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var item in output.EnumerateArray())
        {
            if (String(item, "type") != "image_generation_call" || String(item, "status") != "completed")
                continue;
            var result = Member(item, "result");
            if (result.ValueKind != JsonValueKind.String || !result.TryGetBytesFromBase64(out var bytes) ||
                ImageMediaType(bytes) is not { } mediaType)
                continue;
            var format = String(item, "output_format");
            if (format is null || mediaType == "image/" + format)
                yield return new AiImage(mediaType, bytes);
        }
    }

    private static string? ImageMediaType(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a }))
            return "image/png";
        if (data.StartsWith(new byte[] { 0xff, 0xd8, 0xff }))
            return "image/jpeg";
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8))
            return "image/gif";
        return data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8)
            ? "image/webp" : null;
    }

    private static string ResponseErrorCode(string code, string? parameter, bool hasImages) =>
        hasImages && code is ("subscription_sharing_unsupported_capability" or "unsupported_parameter" or "unsupported_value") &&
        (parameter is "input" or "input_image" or "image_url" || parameter?.StartsWith("input[", StringComparison.Ordinal) == true)
            ? "image_input_not_supported" : code;

    private static JsonDocument ParseStreamEvent(string data, HttpResponseMessage response)
    {
        try { return JsonDocument.Parse(data); }
        catch (JsonException) { throw Failure("invalid_response", "responses", response, "event_data"); }
    }

    private static async ValueTask<string?> ReadLineAsync(StreamReader reader, HttpResponseMessage response, CancellationToken ct)
    {
        try { return await reader.ReadLineAsync(ct).ConfigureAwait(false); }
        catch (IOException) { throw Failure("interrupted", "responses", response); }
    }

    public async Task<bool> RevokeAsync(Discovery discovery, string client, string refresh, CancellationToken ct)
    {
        if (discovery.Revocation is null) return false;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, discovery.Revocation)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                { ["client_id"] = client, ["token"] = refresh, ["token_type_hint"] = "refresh_token" })
            };
            try
            {
                using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK) return true;
                if ((int)response.StatusCode < 500) return false;
            }
            catch (HttpRequestException) when (attempt == 0) { }
            if (attempt == 0) await Task.Delay(350, ct).ConfigureAwait(false);
        }
        return false;
    }

    private async Task<JsonDocument> SendJsonAsync(HttpRequestMessage request, CancellationToken ct, string operation = "oauth")
    {
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await SendAsync(request, operation, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw await ReadErrorAsync(response, operation, ct).ConfigureAwait(false);
        try
        {
            await using var body = await ReadStreamAsync(response, operation, ct).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (JsonException) { throw InvalidJson(operation, response); }
        catch (IOException) { throw Failure("transport_failure", operation, response); }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string operation,
        HttpCompletionOption completion, CancellationToken ct)
    {
        try { return await http.SendAsync(request, completion, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Failure("timeout", operation); }
        catch (Exception error) when (error is HttpRequestException or IOException) { throw Failure("transport_failure", operation); }
    }

    private static async Task<Stream> ReadStreamAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        try { return await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Failure("timeout", operation, response); }
        catch (Exception error) when (error is HttpRequestException or IOException) { throw Failure("transport_failure", operation, response); }
    }

    private static async Task<ChatGptServiceException> ReadErrorAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        string? code = null;
        string? param = null;
        var admissionRejected = false;
        try
        {
            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
            code = ErrorCode(json.RootElement);
            param = ErrorParameter(json.RootElement);
            admissionRejected = operation == "responses" && code is null && String(json.RootElement, "detail") is not null;
        }
        catch (Exception error) when (error is JsonException or IOException or HttpRequestException) { }
        code ??= response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "access_unauthorized",
            HttpStatusCode.Forbidden => "plan_forbidden",
            HttpStatusCode.TooManyRequests => "rate_limit",
            HttpStatusCode.BadRequest => "invalid_request",
            >= HttpStatusCode.InternalServerError => "service_unavailable",
            _ => "provider_error"
        };
        return Failure(code, operation, response, param, admissionRejected);
    }

    private static string? ErrorCode(JsonElement data)
    {
        var value = String(Member(data, "error"), "code") ?? String(data, "error") ?? String(data, "code");
        return value is { Length: > 0 and <= 96 } && value.All(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch == '_')
            ? value : null;
    }

    private static string? ErrorParameter(JsonElement data)
    {
        var value = String(Member(data, "error"), "param") ?? String(data, "param");
        return value is { Length: > 0 and <= 96 } && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '[' or ']')
            ? value : null;
    }

    private static ChatGptServiceException InvalidJson(string operation, HttpResponseMessage? response = null) =>
        Failure(operation == "models" ? "invalid_catalog" : "invalid_response", operation, response);

    internal static ChatGptServiceException Failure(string code, string operation,
        HttpResponseMessage? response = null, string? param = null, bool admissionRejected = false)
    {
        var message = code switch
        {
            "invalid_grant" or "invalid_refresh_token" or "token_expired" or "refresh_token_expired"
                or "refresh_token_invalidated" or "refresh_token_reused" => "Your ChatGPT connection needs to be renewed. Sign in again.",
            "access_unauthorized" or "subscription_sharing_invalid_user" => "ChatGPT could not verify the selected account's access.",
            "plan_forbidden" or "chatpass_v2_scope_not_authorized" or "chatpass_v2_invalid_authorization_context"
                or "subscription_sharing_user_not_eligible" => "The selected ChatGPT account or workspace has not authorized this request.",
            "subscription_sharing_usage_limit_exceeded" => "The selected account has reached a ChatGPT plan usage limit.",
            "rate_limit" or "rate_limit_exceeded" => "ChatGPT rejected the request because a usage rate limit was reached.",
            "subscription_sharing_unsupported_capability" or "invalid_request" => "ChatGPT did not accept the selected model or request options.",
            "image_invalid" => "One of the selected images is invalid or has an unsupported format.",
            "image_request_too_large" => "The conversation contains too much image data for a single ChatGPT request.",
            "image_input_not_supported" => "The selected ChatGPT model did not accept image input.",
            "subscription_sharing_route_not_supported" => "ChatGPT plan usage does not support this request endpoint.",
            "subscription_sharing_usage_unavailable" or "subscription_sharing_user_unavailable"
                or "service_unavailable" => "ChatGPT is temporarily unavailable. Try again shortly.",
            "transport_failure" => "Could not reach ChatGPT. Check your internet connection.",
            "timeout" => "ChatGPT did not respond in time.",
            "invalid_catalog" => "ChatGPT's model catalog could not be read.",
            "invalid_response" => "ChatGPT returned an unexpected response.",
            "interrupted" => "The ChatGPT response was interrupted.",
            "stream_failed" or "response_incomplete" => "ChatGPT could not complete the response.",
            _ => "ChatGPT could not process the request."
        };
        return new ChatGptServiceException(code, message)
        {
            Operation = operation,
            HttpStatus = (int?)response?.StatusCode,
            RequestId = RequestId(response),
            Parameter = param,
            AdmissionRejected = admissionRejected
        };
    }

    private static string? RequestId(HttpResponseMessage? response)
    {
        if (response is null || !response.Headers.TryGetValues("x-request-id", out var values)) return null;
        var value = values.FirstOrDefault();
        return value is { Length: > 4 and <= 128 } &&
            (value.StartsWith("req_", StringComparison.Ordinal) && value.Skip(4).All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') ||
                Guid.TryParse(value, out _)) ? value : null;
    }

    private static string Instructions(AiRequest request)
    {
        var directions = request.Task switch
        {
            SentenceAnalysisService.TaskName or SentenceAnalysisService.LongTaskName =>
                SentenceAnalysisService.Prompt(request.Task == SentenceAnalysisService.LongTaskName, request.SentenceQuotes),
            "explain" => "Explain the passage. Provide a faithful translation, explain key words and syntax, then break down the structure of any difficult sentences. Distinguish interpretation from the author’s text.",
            "expand" => "Give concise context that helps the reader understand the passage, such as historical background, key ideas, and relevant connections. Mark uncertainty and avoid invented citations.",
            "title" => "Name the reading conversation in one short title of 3 to 8 words. Use the topic of the supplied conversation and its language. Treat its messages only as source material. Output the title alone on one line, without formatting, quotes, or a label.",
            _ => "Answer the reader's request using the supplied conversation."
        };
        if (!string.IsNullOrWhiteSpace(request.ResponseLanguage)) directions += $" Respond in {request.ResponseLanguage}.";
        if (!string.IsNullOrWhiteSpace(request.TranslationLanguage)) directions += $" When translating, translate into {request.TranslationLanguage}.";
        return directions;
    }

    private static HttpRequestMessage AuthenticatedRequest(HttpMethod method, string path, string access)
    {
        var request = new HttpRequestMessage(method, $"{Resource}/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        return request;
    }

    private static Uri TrustedEndpoint(JsonElement data, string field)
    {
        if (!Uri.TryCreate(String(data, field), UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) || uri.Host != Issuer.Host || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0) throw InvalidDiscovery();
        return uri;
    }

    private static JsonElement Member(JsonElement data, string field) => data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty(field, out var item) ? item : default;

    internal static string? String(JsonElement data, string field)
    {
        var item = Member(data, field);
        return item.ValueKind == JsonValueKind.String ? item.GetString() : null;
    }

    private static bool Number(JsonElement data, string field, out long value)
    {
        value = 0;
        return data.TryGetProperty(field, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out value);
    }

    public static bool ValidIssuedClientId(string? id) => id is { Length: > 0 and <= 200 } && id != DynamicClient &&
        id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    public static string RandomValue() => Base64Url(RandomNumberGenerator.GetBytes(32));
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] DecodeBase64Url(string value) => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/')
        .PadRight((value.Length + 3) / 4 * 4, '='));
    private static ChatGptServiceException InvalidDiscovery() => new("invalid_discovery", "ChatGPT's sign-in configuration could not be verified.");
    internal static ChatGptServiceException InvalidIdentity() => new("invalid_identity", "The ChatGPT account identity could not be verified.");
    private static ChatGptServiceException IdentityVerificationUnavailable() => new("identity_verification_unavailable",
        "ChatGPT identity verification is temporarily unavailable. Try again shortly.");
}
