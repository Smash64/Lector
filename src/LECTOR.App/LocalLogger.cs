using System.IO;
using Lector.Infrastructure.ChatGpt;

namespace Lector.App;

internal sealed class LocalLogger(string directory)
{
    private readonly object gate = new();

    internal static string? RequestDiagnostic(ChatGptServiceException? error)
    {
        if (error is null)
            return null;

        var parts = new List<string>();
        Add("operation", error.Operation);
        if (error.HttpStatus is int status)
            parts.Add($"HTTP {status}");
        if (error.AdmissionRejected)
            parts.Add("body=detail");
        Add("code", error.Code);
        Add("parameter", error.Parameter);
        Add("request_id", error.RequestId);
        return parts.Count == 0 ? null : string.Join(" · ", parts);

        void Add(string label, string? value)
        {
            if (value is { Length: > 0 and <= 128 } &&
                value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.' or ':' or '[' or ']'))
                parts.Add($"{label}={value}");
        }
    }

    public void Warn(int eventId, Exception exception)
    {
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(directory);
                var file = Path.Combine(directory, "lector.log");
                if (File.Exists(file) && new FileInfo(file).Length > 512 * 1024)
                    File.Move(file, file + ".1", overwrite: true);
                var diagnostic = RequestDiagnostic(exception as ChatGptServiceException);
                var suffix = diagnostic is null ? "" : $" {diagnostic}";
                File.AppendAllText(file,
                    $"{DateTimeOffset.UtcNow:O} Warning {eventId} {exception.GetType().Name}{suffix}{Environment.NewLine}");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
