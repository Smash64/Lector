using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.IO;

namespace Lector.Infrastructure.ChatGpt;

internal sealed class ChatGptState
{
    public string HostId { get; set; } = "urn:uuid:" + Guid.NewGuid();
    public string? ActiveClientId { get; set; }
    public string? PendingClientId { get; set; }
    public List<ChatGptRegistration> Accounts { get; init; } = [];
    [JsonIgnore]
    public ChatGptRegistration? Active => Accounts.Find(account => account.ClientId == ActiveClientId);
}

internal sealed class ChatGptRegistration
{
    public required string ClientId { get; init; }
    public required string Subject { get; init; }
    public required string Label { get; init; }
    public string? Email { get; init; }
    public bool NeedsConsent { get; set; }
    public ChatGptTokens? Tokens { get; set; }
    public ChatGptTokens? PendingRefresh { get; set; }
}

internal sealed class ChatGptTokens
{
    public required string AccessToken { get; init; }
    public required string RefreshToken { get; init; }
    public string? IdToken { get; set; }
    public required string[] Scopes { get; init; }
    public required DateTimeOffset ReceivedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    [JsonIgnore]
    public bool SharesPlan => Scopes.Contains("resource.invoke", StringComparer.Ordinal) &&
        Scopes.Contains("chatgpt.tokens.use.direct", StringComparer.Ordinal);
}

internal interface IChatGptStateStore
{
    Task<ChatGptState> LoadAsync(CancellationToken ct);
    Task SaveAsync(ChatGptState state, CancellationToken ct);
}

internal sealed class SecureChatGptState(string dataDirectory) : IChatGptStateStore
{
    private readonly string directory = Path.GetFullPath(dataDirectory);
    private const string Filename = "chatgpt-profile.dpapi";

    public async Task<ChatGptState> LoadAsync(CancellationToken ct)
    {
        var file = Path.Combine(directory, Filename);
        if (!File.Exists(file))
            return new ChatGptState();

        var protectedData = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
        var plaintext = ProtectedData.Unprotect(protectedData, null, DataProtectionScope.CurrentUser);
        try
        {
            return JsonSerializer.Deserialize<ChatGptState>(plaintext) ?? throw new IOException("ChatGPT profiles could not be read.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public async Task SaveAsync(ChatGptState state, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.dpapi.tmp");
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(state);
        try
        {
            var protectedData = ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser);
            await File.WriteAllBytesAsync(temporary, protectedData, ct).ConfigureAwait(false);
            File.Move(temporary, Path.Combine(directory, Filename), overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            File.Delete(temporary);
        }
    }
}
