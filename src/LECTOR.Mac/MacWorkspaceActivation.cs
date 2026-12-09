using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Threading;

namespace Lector.App;

internal sealed class WorkspaceAlreadyOpenException(string directory) : IOException("LECTOR is already running.")
{
    internal string DirectoryPath { get; } = directory;
}

internal sealed class MacWorkspaceActivation : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Task listener;

    internal MacWorkspaceActivation(string directory, Action show) => listener = ListenAsync(directory, show);

    private async Task ListenAsync(string directory, Action show)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(Name(directory), PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                var signal = new byte[1];
                if (await pipe.ReadAsync(signal, stop.Token).ConfigureAwait(false) == 1 && signal[0] == 1)
                    Dispatcher.UIThread.Post(show, DispatcherPriority.Input);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (IOException)
            {
                try { await Task.Delay(100, stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            }
        }
    }

    internal static async Task<bool> RequestAsync(string directory)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await using var pipe = new NamedPipeClientStream(".", Name(directory), PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            await pipe.WriteAsync(new byte[] { 1 }, deadline.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is OperationCanceledException or IOException) { return false; }
    }

    private static string Name(string directory) => "LECTOR-" + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsMacOS() ? Path.GetFullPath(directory).ToUpperInvariant() : Path.GetFullPath(directory))))[..32];

    public void Dispose()
    {
        stop.Cancel();
        _ = listener.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
    }
}
