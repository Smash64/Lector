using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Lector.Core;

namespace Lector.Infrastructure.ModelServices;

public sealed class GeminiCliAiProvider(AiKeyStore keys, string? commandPath) : IAiProvider
{
    public const string CredentialFileName = "gemini-key.dpapi";
    private sealed record Command(string Program, string? Script);

    public string Name => "Gemini CLI";
    public bool UsesExtendedAnalysisDeadline => true;
    public bool HasVertexConfiguration =>
        string.Equals(Environment.GetEnvironmentVariable("GOOGLE_GENAI_USE_VERTEXAI"), "true", StringComparison.OrdinalIgnoreCase);

    public Task<AiConnectionStatus> GetStatusAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(FindCommand() is null ? AiConnectionStatus.Unavailable :
            keys.IsConfigured || HasVertexConfiguration ? AiConnectionStatus.Connected : AiConnectionStatus.SignedOut);
    }

    public Task<IReadOnlyList<AiModelInfo>> GetModelsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Model availability depends on the configured Gemini or Vertex AI project. Leave automatic selection to the CLI.
        return Task.FromResult<IReadOnlyList<AiModelInfo>>([]);
    }

    public Task SignInAsync(CancellationToken ct) => TestAsync(null, null, ct);

    public Task SignOutAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        keys.Write(null);
        return Task.CompletedTask;
    }

    public async Task TestAsync(string? pendingKey, string? model, CancellationToken ct, bool useSavedKey = true)
    {
        var request = new AiRequest("chat", "Reply with the single word OK.", null, PreviewConfirmed: true) { ModelId = model };
        await foreach (var _ in RunAsync(request, pendingKey, useSavedKey, ct).ConfigureAwait(false)) { }
    }

    public IAsyncEnumerable<AiStreamEvent> StreamResponseAsync(AiRequest request, CancellationToken ct) => RunAsync(request, null, true, ct);

    private async IAsyncEnumerable<AiStreamEvent> RunAsync(AiRequest request, string? pendingKey, bool useSavedKey,
        [EnumeratorCancellation] CancellationToken ct)
    {
        TextCliProcess.VerifyRequest(request);
        var command = FindCommand() ?? throw new AiProviderException(AiRequestFailure.Setup);
        var model = request.ModelId;
        string? key;
        try { key = pendingKey ?? await keys.ReadAsync(ct, useSavedKey).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new AiProviderException(AiRequestFailure.Credentials);
        }
        if (key is null && !HasVertexConfiguration || key is not null && !AiKeyStore.IsValid(key))
            throw new AiProviderException(AiRequestFailure.Credentials);

        var directory = Directory.CreateTempSubdirectory("LECTOR-gemini-");
        try
        {
            var start = CreateStartInfo(command.Program, command.Script, model, directory.FullName, key);
            await foreach (var delta in TextCliProcess.RunAsync(start, TextCliProcess.MakePrompt(request), new Output(model), ct).ConfigureAwait(false))
                yield return delta;
        }
        finally { TextCliProcess.RemoveWorkspace(directory); }
    }

    internal static ProcessStartInfo CreateStartInfo(string program, string? script, string? model, string directory, string? key)
    {
        var home = Directory.CreateDirectory(Path.Combine(directory, "profile", ".gemini"));
        var working = Directory.CreateDirectory(Path.Combine(directory, "working"));
        var policy = Path.Combine(directory, "reading.toml");
        File.WriteAllText(policy, "[[rule]]\ntoolName = \"*\"\ndecision = \"deny\"\npriority = 999\n", TextCliProcess.Utf8);
        var settings = new
        {
            security = new { auth = new { selectedType = key is null ? "vertex-ai" : "gemini-api-key" } },
            hooksConfig = new { enabled = false },
            skills = new { enabled = false },
            privacy = new { usageStatisticsEnabled = false },
            context = new { fileName = "LECTOR-CLI-CONTEXT.md", includeDirectoryTree = false },
            advanced = new { ignoreLocalEnv = true }
        };
        File.WriteAllText(Path.Combine(home.FullName, "settings.json"), JsonSerializer.Serialize(settings), TextCliProcess.Utf8);

        var info = TextCliProcess.StartInfo(program, working.FullName);
        if (script is not null) info.ArgumentList.Add(script);
        // Only this new, empty workspace is trusted for headless startup.
        foreach (var arg in new[] { "--output-format", "stream-json", "--skip-trust", "--approval-mode", "default", "--extensions", "none",
                     "--allowed-mcp-server-names", "lector-no-mcp", "--admin-policy", policy })
            info.ArgumentList.Add(arg);
        if (!string.IsNullOrWhiteSpace(model))
        {
            info.ArgumentList.Add("--model");
            info.ArgumentList.Add(model);
        }
        info.Environment["GEMINI_CLI_HOME"] = home.Parent!.FullName;
        info.Environment["GEMINI_CLI_TRUSTED_FOLDERS_PATH"] = Path.Combine(home.FullName, "trustedFolders.json");
        info.Environment.Remove("NODE_OPTIONS");
        info.Environment.Remove("GEMINI_SYSTEM_MD");
        if (key is not null)
        {
            info.Environment["GEMINI_API_KEY"] = key;
            info.Environment.Remove("GOOGLE_GENAI_USE_VERTEXAI");
        }
        return info;
    }

    private Command? FindCommand()
    {
        if (!string.IsNullOrWhiteSpace(commandPath))
            return Path.IsPathFullyQualified(commandPath) ? Resolve(commandPath) : null;
        if (OperatingSystem.IsMacOS())
            return TextCliProcess.SearchPath().Select(directory => Resolve(Path.Combine(directory, "gemini")))
                .FirstOrDefault(command => command is not null);
        var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
        foreach (var directory in TextCliProcess.SearchPath().Append(npm).Where(Path.IsPathFullyQualified))
        {
            var command = Resolve(Path.Combine(directory, "gemini.exe")) ?? Resolve(Path.Combine(directory, "gemini.cmd"));
            if (command is not null) return command;
        }
        return null;
    }

    private static Command? Resolve(string file)
    {
        if (!File.Exists(file)) return null;
        var extension = Path.GetExtension(file).ToLowerInvariant();
        if (OperatingSystem.IsMacOS())
        {
            if (extension is not (".js" or ".mjs"))
                return File.GetUnixFileMode(file).HasFlag(UnixFileMode.UserExecute) ? new(file, null) : null;
            var macNode = TextCliProcess.SearchPath().Select(path => Path.Combine(path, "node")).FirstOrDefault(File.Exists);
            return macNode is null ? null : new(macNode, file);
        }
        if (extension == ".exe") return new(file, null);
        var directory = Path.GetDirectoryName(file)!;
        var script = extension == ".cmd"
            ? Path.Combine(directory, "node_modules", "@google", "gemini-cli", "dist", "index.js")
            : file;
        if (extension is not (".cmd" or ".js" or ".mjs") || !File.Exists(script)) return null;
        var programFiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs");
        var node = TextCliProcess.SearchPath().Prepend(directory).Append(programFiles).Where(Path.IsPathFullyQualified)
            .Select(folder => Path.Combine(folder, "node.exe")).FirstOrDefault(File.Exists);
        // A Windows npm shim is resolved to its installed JavaScript entry point. No shell evaluates prompt text.
        return node is null ? null : new(node, script);
    }

    internal sealed class Output(string? model) : TextCliOutput
    {
        internal override async IAsyncEnumerable<AiStreamEvent> ReadAsync(TextReader reader, [EnumeratorCancellation] CancellationToken ct)
        {
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = AiJson.Parse(line);
                var item = doc.RootElement;
                switch (item.Text("type"))
                {
                    case "init": model = item.Text("model") ?? model; break;
                    case "message" when item.Text("role") == "assistant" && item.Text("content") is { Length: > 0 } message:
                        HasText |= !string.IsNullOrWhiteSpace(message);
                        yield return new(message) { ModelId = model };
                        break;
                    case "tool_use":
                        throw new AiProviderException(AiRequestFailure.Interrupted);
                    case "error":
                        Failure = item.Text("message") ?? item.Property("error").Text("message") ?? Failure;
                        break;
                    case "result":
                        Completed = item.Text("status") == "success";
                        Failure = item.Property("error").Text("message") ?? Failure;
                        yield break;
                }
            }
        }
    }
}
