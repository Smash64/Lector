using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lector.Core;

namespace Lector.Infrastructure.ModelServices;

public sealed class AntigravityCliAiProvider(string? commandPath) : IAiProvider
{
    public string Name => "Antigravity CLI";
    public bool UsesExtendedAnalysisDeadline => true;

    public Task<AiConnectionStatus> GetStatusAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // The CLI owns its credential profile. A test request checks sign-in and the selected model.
        return Task.FromResult(Executable() is null ? AiConnectionStatus.Unavailable : AiConnectionStatus.Connected);
    }

    public Task<IReadOnlyList<AiModelInfo>> GetModelsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<AiModelInfo>>([]);
    }

    public Task SignInAsync(CancellationToken ct) => TestAsync(null, null, ct);
    public Task SignOutAsync(CancellationToken ct) => Task.CompletedTask;

    public async Task TestAsync(string? model, string? effort, CancellationToken ct)
    {
        var request = new AiRequest("chat", "Reply with the single word OK.", null, PreviewConfirmed: true)
            { ModelId = model, ReasoningEffort = effort };
        await foreach (var _ in StreamResponseAsync(request, ct).ConfigureAwait(false)) { }
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamResponseAsync(AiRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        TextCliProcess.VerifyRequest(request);
        var program = Executable() ?? throw new AiProviderException(AiRequestFailure.Setup);
        var workspace = Directory.CreateTempSubdirectory("LECTOR-agy-");
        try
        {
            var agent = "lector-reading-" + Guid.NewGuid().ToString("N");
            var start = CreateStartInfo(program, workspace.FullName, agent, request.ModelId, request.ReasoningEffort);
            var prompt = JsonSerializer.Serialize(new { @event = "user", message = new { content = TextCliProcess.MakePrompt(request) } });
            await foreach (var delta in TextCliProcess.RunAsync(start, prompt, new Output(agent, request.ModelId), ct).ConfigureAwait(false))
                yield return delta;
        }
        finally { TextCliProcess.RemoveWorkspace(workspace); }
    }

    internal static ProcessStartInfo CreateStartInfo(string program, string directory, string agent, string? model, string? effort)
    {
        var agents = Directory.CreateDirectory(Path.Combine(directory, ".agents", "agents"));
        File.WriteAllText(Path.Combine(agents.FullName, agent + ".md"), $$"""
            ---
            name: {{agent}}
            description: Answer reading and grammar questions using only the supplied text.
            mainAgent: true
            subagent: false
            tools: [send_message]
            commandExecutionPolicy: off
            skills: []
            ---
            Answer the reading task using text only. Do not call tools or load files.
            """, TextCliProcess.Utf8);
        var permissionsFile = Path.Combine(directory, "reading-settings.json");
        File.WriteAllText(permissionsFile, JsonSerializer.Serialize(new
        {
            agentMode = "",
            toolPermission = "strict",
            permissions = new { deny = new[] { "command(*)", "unsandboxed(*)", "read_file(*)", "write_file(*)", "read_url(*)", "execute_url(*)", "mcp(*)" } }
        }), TextCliProcess.Utf8);
        var info = TextCliProcess.StartInfo(program, directory);
        var key = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        if (AiKeyStore.IsValid(key)) info.Environment["GEMINI_API_KEY"] = key;
        foreach (var arg in new[] { "--input-format", "stream-json", "--output-format", "stream-json",
                     "--disable-slash-commands", "--agent", agent, "--settings", permissionsFile,
                     "--log-file", Path.Combine(directory, "cli.log") })
            info.ArgumentList.Add(arg);
        if (!string.IsNullOrWhiteSpace(model))
        {
            info.ArgumentList.Add("--model");
            info.ArgumentList.Add(model);
        }
        if (effort is "low" or "medium" or "high" or "xhigh" or "max")
        {
            info.ArgumentList.Add("--effort");
            info.ArgumentList.Add(effort);
        }
        return info;
    }

    private string? Executable()
    {
        if (OperatingSystem.IsMacOS())
        {
            if (!string.IsNullOrWhiteSpace(commandPath))
                return Path.IsPathFullyQualified(commandPath) && ExecutableFile(commandPath) ? commandPath : null;
            var bin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".antigravity", "bin");
            return TextCliProcess.SearchPath().Append(bin).Select(directory => Path.Combine(directory, "agy"))
                .FirstOrDefault(ExecutableFile);
        }
        if (!string.IsNullOrWhiteSpace(commandPath))
            return Path.IsPathFullyQualified(commandPath) && Path.GetExtension(commandPath).Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(commandPath) ? commandPath : null;
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin");
        return TextCliProcess.SearchPath().Append(installed).Select(path => Path.Combine(path, "agy.exe")).FirstOrDefault(File.Exists);
    }

    private static bool ExecutableFile(string path) => OperatingSystem.IsMacOS() && File.Exists(path) &&
        (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;

    internal sealed class Output(string agent, string? model) : TextCliOutput
    {
        internal override async IAsyncEnumerable<AiStreamEvent> ReadAsync(TextReader reader, [EnumeratorCancellation] CancellationToken ct)
        {
            var initialized = false;
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (!line.StartsWith('{') && TextCliProcess.LooksLikeLoginPrompt(line))
                    throw new AiProviderException(AiRequestFailure.Credentials);
                using var doc = AiJson.Parse(line);
                var item = doc.RootElement;
                switch (item.Text("event"))
                {
                    case "init":
                        var startup = item.Property("init");
                        if (startup.Text("agent") != agent || startup.Text("permission_mode") != "strict")
                            throw new AiProviderException(AiRequestFailure.Setup);
                        initialized = true;
                        model = startup.Text("model") ?? model;
                        break;
                    case "step_update":
                        var step = item.Property("step_update");
                        if (step.Text("step_type") == "tool")
                            throw new AiProviderException(AiRequestFailure.Interrupted);
                        if (initialized && step.Text("step_type") == "agent_response" &&
                            step.Text("text_delta") is { Length: > 0 } delta)
                        {
                            HasText |= !string.IsNullOrWhiteSpace(delta);
                            yield return new(delta) { ModelId = model };
                        }
                        break;
                    case "result":
                        var final = item.Property("result");
                        Failure = final.Text("error");
                        Completed = initialized && final.Text("status") == "SUCCESS";
                        if (Completed && !HasText && final.Text("response") is { Length: > 0 } text && !string.IsNullOrWhiteSpace(text))
                        {
                            HasText = true;
                            yield return new(text) { ModelId = model };
                        }
                        yield break;
                }
            }
        }
    }
}
