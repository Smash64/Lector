using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Lector.App;

internal sealed class WorkspaceActivation : IDisposable
{
    private const int ActivateMessage = 0x8001;
    private static readonly nint MessageWindows = new(-3);
    private readonly HwndSource window;

    internal WorkspaceActivation(string path, Action show)
    {
        var parameters = new HwndSourceParameters(Name(path)) { ParentWindow = MessageWindows };
        window = new HwndSource(parameters);
        window.AddHook((nint hwnd, int message, nint wParam, nint lParam, ref bool handled) =>
        {
            if (message == ActivateMessage)
            {
                handled = true;
                window.Dispatcher.InvokeAsync(show, DispatcherPriority.Input);
            }
            return 0;
        });
    }

    internal static async Task RequestAsync(string path)
    {
        var name = Name(path);
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var window = FindWindowEx(MessageWindows, 0, null, name);
            if (window != 0 && GetWindowThreadProcessId(window, out var process) != 0)
            {
                AllowSetForegroundWindow(process);
                if (PostMessage(window, ActivateMessage, 0, 0))
                    return;
            }
            await Task.Delay(100);
        }
    }

    internal static string Key(string path) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));

    private static string Name(string path) => $"LECTOR.Activate.{Key(path)}";

    public void Dispose() => window.Dispose();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint child, string? className, string windowName);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint process);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(nint window, int message, nint wParam, nint lParam);
}
