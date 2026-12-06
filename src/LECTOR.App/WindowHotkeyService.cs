using System.Runtime.InteropServices;
using System.Windows.Interop;
using Lector.Core;

namespace Lector.App;

internal sealed class WindowHotkeyService : IGlobalHotkeyService
{
    private const int HotkeyMessage = 0x0312;
    private const uint Modifiers = 0x4005; // MOD_NOREPEAT | MOD_SHIFT | MOD_ALT
    private readonly HwndSource source;
    private readonly List<int> registered = [];
    private readonly List<string> unavailable = [];

    public WindowHotkeyService(HwndSource source)
    {
        this.source = source;
        source.AddHook(Receive);
        Register(1, 0x53, "Alt+Shift+S");
        Register(2, 0x54, "Alt+Shift+T");
        Register(3, 0x20, "Alt+Shift+Space");
    }

    public event EventHandler<bool>? CaptureRequested;
    public event EventHandler? FloatingRequested;
    public IReadOnlyList<string> UnavailableShortcuts => unavailable;

    public void Dispose()
    {
        foreach (var id in registered)
            UnregisterHotKey(source.Handle, id);
        registered.Clear();
        if (!source.IsDisposed)
            source.RemoveHook(Receive);
    }

    private void Register(int id, uint key, string label)
    {
        if (RegisterHotKey(source.Handle, id, Modifiers, key))
            registered.Add(id);
        else
            unavailable.Add(label);
    }

    private nint Receive(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == HotkeyMessage && registered.Contains((int)wParam))
        {
            handled = true;
            if (wParam == 3)
                FloatingRequested?.Invoke(this, EventArgs.Empty);
            else
                CaptureRequested?.Invoke(this, wParam == 2);
        }
        return 0;
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint hwnd, int id);
}
