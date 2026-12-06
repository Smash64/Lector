using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.IO;

namespace Lector.Infrastructure.ChatGpt;

internal sealed class ChatGptLoopback : IDisposable
{
    private const string CallbackPath = "/auth/callback";
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly string host;

    public ChatGptLoopback()
    {
        listener.Start(8);
        host = $"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        RedirectUri = $"http://{host}{CallbackPath}";
    }

    public string RedirectUri { get; }

    public async Task<(string Code, string ClientId)> ReceiveAsync(string state, string? clientId, CancellationToken ct)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var stream = client.GetStream();
                var header = await ReadHeadersAsync(stream, timeout.Token).ConfigureAwait(false);
                var values = ParseRequest(header);
                if (values is null || !values.TryGetValue("state", out var received) ||
                    !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(received), Encoding.UTF8.GetBytes(state)))
                {
                    await ReplyAsync(stream, accepted: false, timeout.Token).ConfigureAwait(false);
                    continue;
                }

                await ReplyAsync(stream, accepted: true, timeout.Token).ConfigureAwait(false);
                if (values.ContainsKey("error"))
                    throw new ChatGptServiceException("authorization_denied", "ChatGPT authorization was declined or unavailable.");
                values.TryGetValue("client_id", out var issued);
                var finalClient = issued ?? clientId;
                if (!values.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code) ||
                    !OpenAiChatGptProtocol.ValidIssuedClientId(finalClient) || (clientId is not null && finalClient != clientId))
                    throw new ChatGptServiceException("registration_incomplete", "ChatGPT did not complete the LECTOR registration.");
                return (code, finalClient!);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (IOException) { }
        }
    }

    private Dictionary<string, string>? ParseRequest(string header)
    {
        var lines = header.Split("\r\n", StringSplitOptions.None);
        var request = lines[0].Split(' ');
        if (request.Length != 3 || request[0] != "GET" || !request[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            return null;
        var hosts = lines.Skip(1).Where(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (hosts.Length != 1 || hosts[0][5..].Trim() != host ||
            !request[1].StartsWith(CallbackPath + "?", StringComparison.Ordinal))
            return null;

        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var value in request[1][(CallbackPath.Length + 1)..].Split('&'))
        {
            var pair = value.Split('=', 2);
            if (pair.Length != 2 || !query.TryAdd(WebUtility.UrlDecode(pair[0]), WebUtility.UrlDecode(pair[1])))
                return null;
        }
        return query;
    }

    private static async Task<string> ReadHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (read == 0) break;
            length += read;
            var end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (end >= 0) return Encoding.ASCII.GetString(buffer, 0, end);
        }
        return "";
    }

    private static async Task ReplyAsync(NetworkStream stream, bool accepted, CancellationToken ct)
    {
        var body = accepted ? "Return to LECTOR to finish connecting to ChatGPT. You may close this tab." : "This is not the pending LECTOR sign-in request.";
        var status = accepted ? "200 OK" : "400 Bad Request";
        var message = $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\n" +
            "Content-Security-Policy: default-src 'none'; frame-ancestors 'none'\r\nReferrer-Policy: no-referrer\r\n" +
            $"Cache-Control: no-store\r\nConnection: close\r\n\r\n{body}";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(message), ct).ConfigureAwait(false);
    }

    public void Dispose() => listener.Stop();
}
