using System.Runtime.InteropServices;

namespace Lector.Infrastructure.Windows;

public sealed class WindowsSelectionGesture : IDisposable
{
    private const int LowLevelMouseHook = 14;
    private const int LeftButtonDown = 0x0201;
    private const int LeftButtonUp = 0x0202;
    private const uint Injected = 0x00000001;
    private const uint RootWindow = 2;
    private const int Shift = 0x10;
    private const int Control = 0x11;
    private const int Alt = 0x12;
    private const int LeftWindowsKey = 0x5B;
    private const int RightWindowsKey = 0x5C;
    private const int DragWidth = 68;
    private const int DragHeight = 69;
    private const int DoubleClickWidth = 36;
    private const int DoubleClickHeight = 37;
    private const int GestureLifetimeMs = 2_000;

    private readonly MouseHook callback;
    private nint hook;
    private (nint Window, NativePoint Point, bool Extend) pressed;
    private (nint Window, NativePoint Point, long Time) previousClick;
    private (nint Window, long Time) completed;

    // Created on the UI thread while the floating chat is visible and pinned.
    public WindowsSelectionGesture()
    {
        callback = Observe;
        hook = SetWindowsHookEx(LowLevelMouseHook, callback, GetModuleHandle(null), 0);
    }

    public int Revision { get; private set; }

    public bool TryConsume(nint window)
    {
        if (completed.Window != window || window == 0 ||
            Environment.TickCount64 - completed.Time > GestureLifetimeMs ||
            IsDown(Shift) || IsDown(Control) || IsDown(Alt) || IsDown(LeftWindowsKey) || IsDown(RightWindowsKey))
        {
            return false;
        }

        completed = default;
        return true;
    }

    public void Dispose()
    {
        if (hook != 0)
        {
            UnhookWindowsHookEx(hook);
            hook = 0;
        }
    }

    private nint Observe(int code, nint message, nint data)
    {
        if (code >= 0 && (message == LeftButtonDown || message == LeftButtonUp))
        {
            var input = Marshal.PtrToStructure<MouseInput>(data);
            if ((input.Flags & Injected) == 0)
            {
                var window = GetAncestor(WindowFromPoint(input.Point), RootWindow);
                Revision++;
                if (message == LeftButtonDown)
                {
                    completed = default;
                    pressed = IsExternalWindow(window) ? (window, input.Point, IsDown(Shift)) : default;
                }
                else
                    Complete(window, input.Point);
            }
        }

        return CallNextHookEx(0, code, message, data);
    }

    private void Complete(nint window, NativePoint point)
    {
        var start = pressed;
        pressed = default;
        if (start.Window == 0 || start.Window != window || GetForegroundWindow() != window)
        {
            previousClick = default;
            return;
        }

        var now = Environment.TickCount64;
        var dragged = Outside(point, start.Point, DragWidth, DragHeight);
        var repeatedClick = previousClick.Window == window && now - previousClick.Time <= GetDoubleClickTime() &&
            !Outside(point, previousClick.Point, DoubleClickWidth, DoubleClickHeight);
        if (dragged || start.Extend || repeatedClick)
            completed = (window, now);
        previousClick = dragged ? default : (window, point, now);
    }

    private static bool Outside(NativePoint point, NativePoint origin, int widthMetric, int heightMetric) =>
        Math.Abs((long)point.X - origin.X) > Math.Max(1, GetSystemMetrics(widthMetric) / 2) ||
        Math.Abs((long)point.Y - origin.Y) > Math.Max(1, GetSystemMetrics(heightMetric) / 2);

    private static bool IsExternalWindow(nint window) => GetWindowThreadProcessId(window, out var owner) != 0 &&
        owner != Environment.ProcessId;

    private static bool IsDown(int key) => GetAsyncKeyState(key) < 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public NativePoint Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    private delegate nint MouseHook(int code, nint message, nint data);

    [DllImport("user32.dll")]
    private static extern nint SetWindowsHookEx(int id, MouseHook callback, nint module, uint thread);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? module);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
