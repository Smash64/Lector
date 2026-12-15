using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using Lector.Core;

[assembly: InternalsVisibleTo("LECTOR.Infrastructure.Tests")]

namespace Lector.Infrastructure.ChatGpt;

public sealed record ChatGptAccount(string ClientId, string Label, bool IsActive);

public sealed class ChatGptAiProvider : IAiProvider, IDisposable
{
    public bool SupportsThreeSentenceSections => true;
    private static readonly TimeSpan CatalogLifetime = TimeSpan.FromMinutes(10);
    private readonly IChatGptStateStore store;
    private readonly HttpClient http;
    private readonly OpenAiChatGptProtocol protocol;
    private readonly Action<Uri> openBrowser;
    private readonly SemaphoreSlim stateLock = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource activeRequests = new();
    private ChatGptState? loaded;
    private Connection? activeConnection;

    private sealed class Connection(string access, CancellationToken lifetime)
    {
        public string Access { get; } = access;
        public CancellationToken Lifetime { get; } = lifetime;
        public ModelCatalog? Catalog;
        public SemaphoreSlim CatalogGate { get; } = new(1, 1);
    }

    private sealed record ModelCatalog(long FetchedAt, IReadOnlyList<AiModelInfo> Models);

    public ChatGptAiProvider(string dataDirectory) : this(new SecureChatGptState(dataDirectory),
        new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(120) }, OpenSystemBrowser) { }

    internal ChatGptAiProvider(IChatGptStateStore store, HttpClient http, Action<Uri> openBrowser)
    {
        this.store = store;
        this.http = http;
        this.openBrowser = openBrowser;
        protocol = new OpenAiChatGptProtocol(http);
    }

    public Task<AiConnectionStatus> GetStatusAsync(CancellationToken ct) => WithStateAsync((state, _) =>
        Task.FromResult(state.Active?.Tokens?.SharesPlan == true || state.Active?.PendingRefresh?.SharesPlan == true
            ? AiConnectionStatus.Connected : AiConnectionStatus.SignedOut), ct);

    public Task<IReadOnlyList<ChatGptAccount>> GetAccountsAsync(CancellationToken ct) => WithStateAsync((state, _) =>
        Task.FromResult<IReadOnlyList<ChatGptAccount>>(state.Accounts.Select(account =>
            new ChatGptAccount(account.ClientId, account.Label, state.ActiveClientId == account.ClientId)).ToArray()), ct);

    public Task SelectAccountAsync(string clientId, CancellationToken ct) => WithStateAsync(async (state, token) =>
    {
        if (!state.Accounts.Any(account => account.ClientId == clientId))
            throw new ChatGptServiceException("account_missing", "This ChatGPT account is no longer saved in LECTOR.");
        if (state.ActiveClientId == clientId) return;
        StopRequests();
        state.ActiveClientId = clientId;
        await store.SaveAsync(state, token).ConfigureAwait(false);
    }, ct);

    public Task SignInAsync(CancellationToken ct) => ConnectAsync(addAccount: false, ct);
    public Task SignInAnotherAsync(CancellationToken ct) => ConnectAsync(addAccount: true, ct);

    private Task ConnectAsync(bool addAccount, CancellationToken ct) => WithStateAsync(async (state, token) =>
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var previous = addAccount ? null : state.Active;
        var clientId = previous?.ClientId ?? state.PendingClientId;
        var oauthState = OpenAiChatGptProtocol.RandomValue();
        var nonce = OpenAiChatGptProtocol.RandomValue();
        var verifier = OpenAiChatGptProtocol.RandomValue();
        await store.SaveAsync(state, token).ConfigureAwait(false); // Persist this installation's host ID first.
        var discovery = await protocol.DiscoverAsync(timeout.Token).ConfigureAwait(false);
        using var loopback = new ChatGptLoopback();
        openBrowser(OpenAiChatGptProtocol.AuthorizationUri(discovery, loopback.RedirectUri, state.HostId, oauthState,
            nonce, verifier, clientId, previous?.Email, previous?.NeedsConsent == true));
        var callback = await loopback.ReceiveAsync(oauthState, clientId, timeout.Token).ConfigureAwait(false);
        if (previous is null)
        {
            state.PendingClientId = callback.ClientId;
            await store.SaveAsync(state, timeout.Token).ConfigureAwait(false);
        }
        using var result = await protocol.ExchangeAsync(discovery, callback.Code, callback.ClientId, verifier,
            loopback.RedirectUri, timeout.Token).ConfigureAwait(false);
        var received = DateTimeOffset.UtcNow;
        var fields = result.RootElement;
        var idToken = OpenAiChatGptProtocol.String(fields, "id_token") ?? throw OpenAiChatGptProtocol.InvalidIdentity();
        var identity = await protocol.VerifyIdentityAsync(discovery, idToken, callback.ClientId, nonce, received, timeout.Token)
            .ConfigureAwait(false);
        if (previous is not null && previous.Subject != identity.Subject)
            throw new ChatGptServiceException("account_mismatch", "Sign in with the saved ChatGPT account or add a new account.");
        var scopes = OpenAiChatGptProtocol.GrantedScopes(fields);
        var sharing = scopes.Contains("resource.invoke", StringComparer.Ordinal) &&
            scopes.Contains("chatgpt.tokens.use.direct", StringComparer.Ordinal);
        var registration = new ChatGptRegistration
        {
            ClientId = callback.ClientId, Subject = identity.Subject, Email = identity.Email,
            Label = previous?.Label ?? AccountLabel(state, identity), NeedsConsent = !sharing,
            Tokens = sharing ? OpenAiChatGptProtocol.ReadTokens(fields, scopes, received) : null
        };
        StopRequests();
        state.Accounts.RemoveAll(account => account.ClientId == registration.ClientId);
        state.Accounts.Add(registration);
        state.ActiveClientId = registration.ClientId;
        if (state.PendingClientId == registration.ClientId) state.PendingClientId = null;
        await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
        if (!sharing)
            throw new ChatGptServiceException("plan_not_enabled", "The signed-in account did not grant ChatGPT plan usage to LECTOR.");
    }, ct);

    public Task SignOutAsync(CancellationToken ct) => WithStateAsync(async (state, token) =>
    {
        var account = state.Active;
        if (account is null) return;
        StopRequests();
        var refresh = (account.PendingRefresh ?? account.Tokens)?.RefreshToken;
        if (refresh is null) return;

        var revoked = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var discovery = await protocol.DiscoverAsync(timeout.Token).ConfigureAwait(false);
            revoked = await protocol.RevokeAsync(discovery, account.ClientId, refresh, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or System.Text.Json.JsonException
            or ChatGptServiceException or OperationCanceledException) { }
        finally
        {
            account.Tokens = null;
            account.PendingRefresh = null;
            await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
        }
        if (!revoked)
            throw new ChatGptServiceException("revocation_not_confirmed", "Signed out on this device. To revoke the remote session, disconnect LECTOR in ChatGPT settings.");
    }, ct);

    public async Task<IReadOnlyList<AiModelInfo>> GetModelsAsync(CancellationToken ct)
    {
        var connection = await GetConnectionAsync(ct).ConfigureAwait(false);
        if (connection is null) return [];
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct, connection.Lifetime);
        return await WithAccessRetryAsync(connection, RefreshCatalogAsync, request.Token).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamResponseAsync(AiRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.PreviewConfirmed)
            throw new ChatGptServiceException("unconfirmed", "Confirm the text before sending it to ChatGPT.");
        var connection = await GetConnectionAsync(ct).ConfigureAwait(false) ??
            throw new ChatGptServiceException("signed_out", "Sign in to ChatGPT to send a message.");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, connection.Lifetime);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var (reader, hasText) = await WithResponseDeadlineAsync(WithAccessRetryAsync(connection,
            (active, token) => OpenResponseAsync(active, request, token), timeout.Token), cancellation.Token).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (hasText)
            {
                yield return reader.Current;
                hasText = await WithResponseDeadlineAsync(reader.MoveNextAsync(), cancellation.Token).ConfigureAwait(false);
            }
        }
    }

    private async Task<IReadOnlyList<AiModelInfo>> RefreshCatalogAsync(Connection connection, CancellationToken ct)
    {
        var models = await protocol.GetModelsAsync(connection.Access, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        Volatile.Write(ref connection.Catalog, models.Count == 0 ? null : new ModelCatalog(Stopwatch.GetTimestamp(), models));
        return models;
    }

    private async Task<(IAsyncEnumerator<AiStreamEvent> Reader, bool HasText)> OpenResponseAsync(
        Connection connection, AiRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Volatile.Read(ref connection.Catalog) is { } cached && Stopwatch.GetElapsedTime(cached.FetchedAt) < CatalogLifetime)
        {
            try { return await OpenResponseAsync(connection.Access, cached.Models, request, ct).ConfigureAwait(false); }
            catch (ChatGptServiceException error) when (CatalogMayHaveChanged(error))
            {
                Interlocked.CompareExchange(ref connection.Catalog, null, cached);
            }
        }
        // Cold concurrent branches share one lookup, never a response stream.
        // The explicit model refresh in Settings still bypasses the cache.
        IReadOnlyList<AiModelInfo> models;
        await connection.CatalogGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            models = Volatile.Read(ref connection.Catalog) is { } fresh && Stopwatch.GetElapsedTime(fresh.FetchedAt) < CatalogLifetime
                ? fresh.Models : await RefreshCatalogAsync(connection, ct).ConfigureAwait(false);
        }
        finally { connection.CatalogGate.Release(); }
        return await OpenResponseAsync(connection.Access, models, request, ct).ConfigureAwait(false);
    }

    private static bool CatalogMayHaveChanged(ChatGptServiceException error) =>
        error.Operation == "models" && error.Code is ("model_unavailable" or "reasoning_unavailable") ||
        error.Operation == "responses" && error.HttpStatus is (400 or 403 or 404) &&
        (error.Code is "model_not_found" or "model_unavailable" or "model_not_supported" ||
         error.Code == "subscription_sharing_unsupported_capability" && error.Parameter is ("model" or "reasoning.effort"));

    private async Task<(IAsyncEnumerator<AiStreamEvent> Reader, bool HasText)> OpenResponseAsync(
        string access, IReadOnlyList<AiModelInfo> models, AiRequest request, CancellationToken ct)
    {
        var model = string.IsNullOrWhiteSpace(request.ModelId)
            ? models.FirstOrDefault() : models.FirstOrDefault(model => model.Id == request.ModelId);
        if (model is null)
            throw new ChatGptServiceException("model_unavailable", "The selected ChatGPT model is unavailable for this account.")
            { Operation = "models" };
        if (!string.IsNullOrWhiteSpace(request.ReasoningEffort) && !model.ReasoningEfforts.Contains(request.ReasoningEffort, StringComparer.Ordinal))
            throw new ChatGptServiceException("reasoning_unavailable", "The selected ChatGPT model does not support this reasoning effort.")
            { Operation = "models", Parameter = "reasoning.effort" };

        var reader = protocol.StreamAsync(access, model.Id, request, ct).GetAsyncEnumerator();
        try { return (reader, await reader.MoveNextAsync().ConfigureAwait(false)); }
        catch
        {
            await reader.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask<T> WithAccessRetryAsync<T>(Connection connection, Func<Connection, CancellationToken, Task<T>> action,
        CancellationToken ct)
    {
        try { return await action(connection, ct).ConfigureAwait(false); }
        catch (ChatGptServiceException error) when (error.HttpStatus == 401 && error.Operation is "models" or "responses")
        {
            var renewed = await GetConnectionAsync(ct, connection).ConfigureAwait(false) ??
                throw new ChatGptServiceException("plan_not_enabled", "ChatGPT plan usage is unavailable for the selected account.")
                { Operation = "oauth" };
            return await action(renewed, ct).ConfigureAwait(false);
        }
    }

    private static async ValueTask<T> WithResponseDeadlineAsync<T>(ValueTask<T> action, CancellationToken cancellation)
    {
        try { return await action.ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw OpenAiChatGptProtocol.Failure("timeout", "responses");
        }
    }

    private Task<Connection?> GetConnectionAsync(CancellationToken ct, Connection? rejected = null) =>
        WithStateAsync<Connection?>(async (state, token) =>
        {
            if (rejected is { } prior) prior.Lifetime.ThrowIfCancellationRequested();
            var account = state.Active;
            var credentials = account?.Tokens;
            if (account is null || (credentials is null && account.PendingRefresh is null)) return null;
            try
            {
                if (account.PendingRefresh is not null || credentials!.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1) ||
                    rejected is { } failed && credentials.AccessToken == failed.Access)
                {
                    credentials = await RefreshAsync(state, account, token).ConfigureAwait(false);
                    activeConnection = null;
                }
            }
            catch (ChatGptServiceException error) when (error.Code is "invalid_grant" or "invalid_refresh_token" or "token_expired" or
                "refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused" or "account_mismatch" or "invalid_identity")
            {
                StopRequests();
                account.Tokens = null;
                account.PendingRefresh = null;
                await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            if (credentials?.SharesPlan != true) return null;
            return activeConnection ??= new Connection(credentials.AccessToken, activeRequests.Token);
        }, ct);

    private async Task<ChatGptTokens> RefreshAsync(ChatGptState state, ChatGptRegistration account, CancellationToken ct)
    {
        var discovery = await protocol.DiscoverAsync(ct).ConfigureAwait(false);
        var rotation = account.PendingRefresh;
        if (rotation is null)
        {
            var previous = account.Tokens!;
            using var result = await protocol.RefreshAsync(discovery, account.ClientId, previous.RefreshToken, ct).ConfigureAwait(false);
            var fields = result.RootElement;
            rotation = OpenAiChatGptProtocol.ReadTokens(fields, OpenAiChatGptProtocol.GrantedScopes(fields, previous.Scopes),
                DateTimeOffset.UtcNow);
            if (rotation.IdToken is not null)
            {
                // A successful refresh can rotate the token even if identity verification is temporarily unavailable.
                account.PendingRefresh = rotation;
                await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                rotation.IdToken = previous.IdToken;
                account.Tokens = rotation;
                account.NeedsConsent = !rotation.SharesPlan;
                await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
                return rotation;
            }
        }
        var identity = await protocol.VerifyIdentityAsync(discovery, rotation.IdToken!, account.ClientId, nonce: null,
            rotation.ReceivedAt, ct).ConfigureAwait(false);
        if (identity.Subject != account.Subject)
            throw new ChatGptServiceException("account_mismatch", "The renewed ChatGPT connection returned a different account.");
        account.Tokens = rotation;
        account.PendingRefresh = null;
        account.NeedsConsent = !rotation.SharesPlan;
        await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
        return rotation;
    }

    private Task WithStateAsync(Func<ChatGptState, CancellationToken, Task> operation, CancellationToken ct) =>
        WithStateAsync(async (state, token) => { await operation(state, token).ConfigureAwait(false); return true; }, ct);

    private async Task<T> WithStateAsync<T>(Func<ChatGptState, CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        await stateLock.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            loaded ??= await store.LoadAsync(linked.Token).ConfigureAwait(false);
            return await operation(loaded, linked.Token).ConfigureAwait(false);
        }
        finally { stateLock.Release(); }
    }

    private void StopRequests()
    {
        var prior = activeRequests;
        activeRequests = new CancellationTokenSource();
        activeConnection = null;
        prior.Cancel();
        prior.Dispose();
    }

    private static string AccountLabel(ChatGptState state, OpenAiChatGptProtocol.Identity identity)
    {
        var label = identity.Email ?? identity.Name ?? "ChatGPT";
        var candidate = label;
        for (var suffix = 2; state.Accounts.Any(account => account.Label == candidate); suffix++)
            candidate = $"{label} ({suffix})";
        return candidate;
    }

    private static void OpenSystemBrowser(Uri uri)
    {
        // Open only the discovered OpenAI authorization URI. The user completes consent in the browser.
        using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    public void Dispose()
    {
        lifetime.Cancel();
        activeRequests.Cancel();
        http.Dispose();
    }
}
