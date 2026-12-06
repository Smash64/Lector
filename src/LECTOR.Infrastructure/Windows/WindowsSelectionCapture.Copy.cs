using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace Lector.Infrastructure.Windows;

public sealed partial class WindowsSelectionCapture
{
    private const uint ClipboardBitmap = 2;
    private const uint ClipboardDib = 8;
    private const uint ClipboardPalette = 9;
    private const uint ClipboardDibV5 = 17;
    private const uint GuiMenuOrMoveFlags = 0x1E;
    private const int MaxClipboardFormats = 48;
    private const ulong MaxClipboardBytes = 32 * 1024 * 1024;
    private static readonly TimeSpan CopyReplyTimeout = TimeSpan.FromMilliseconds(350);
    private static readonly int[] CopyInterferingKeys = [0x01, 0x02, 0x10, 0x11, 0x12, 0x5B, 0x5C, 0x43];

    // Use only for a recently completed selection gesture in an external foreground window.
    public Task<string?> TryCopySelectionAsync(nint sourceWindow, CancellationToken ct) =>
        ReadAsync(clipboardAccess, stop => CopySelection(sourceWindow, stop), ct);

    private static string? CopySelection(nint window, CancellationToken stop)
    {
        var thread = GetWindowThreadProcessId(window, out var sourceProcess);
        var inputWindow = GetCopyFocus(window, thread);
        if (inputWindow == 0 || sourceProcess == Environment.ProcessId || !CanSendCopy(inputWindow, window, sourceProcess))
            return null;

        // Windows needs a real window for restoring the previous clipboard contents.
        var clipboardWindow = CreateWindowEx(0, "Static", null, 0, 0, 0, 0, 0, new nint(-3), 0, 0, 0);
        if (clipboardWindow == 0)
            return null;

        try
        {
            using var snapshot = TakeClipboardSnapshot(clipboardWindow, stop);
            if (snapshot is null || GetCopyFocus(window, thread) != inputWindow ||
                GetClipboardSequenceNumber() != snapshot.Sequence || CopyInterferingKeys.Any(key => GetAsyncKeyState(key) < 0))
                return null;

            stop.ThrowIfCancellationRequested();
            if (!SendCopyKeys())
                return null;

            // A canceled reader still needs a chance to restore the clipboard after its input was sent.
            var deadline = Environment.TickCount64 + (long)CopyReplyTimeout.TotalMilliseconds;
            do
            {
                if (GetClipboardSequenceNumber() != snapshot.Sequence && OpenClipboard(clipboardWindow))
                {
                    try
                    {
                        if (GetClipboardSequenceNumber() == snapshot.Sequence)
                            continue;
                        if (GetWindowThreadProcessId(GetClipboardOwner(), out var owner) == 0 || owner != sourceProcess)
                            return null;

                        try
                        {
                            return GetCopyFocus(window, thread) == inputWindow ? ReadOpenedClipboard(stop) : null;
                        }
                        finally { snapshot.Restore(); }
                    }
                    finally { CloseClipboard(); }
                }
                Thread.Sleep(15);
            } while (Environment.TickCount64 < deadline);
            return null;
        }
        finally { DestroyWindow(clipboardWindow); }
    }

    private static nint GetCopyFocus(nint window, uint thread)
    {
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return thread != 0 && GetForegroundWindow() == window && GetGUIThreadInfo(thread, ref info) &&
            info.Active == window && (info.Flags & GuiMenuOrMoveFlags) == 0 && info.Focus != 0 &&
            GetAncestor(info.Focus, RootWindow) == window ? info.Focus : 0;
    }

    private static bool CanSendCopy(nint focusWindow, nint window, uint processId)
    {
        if (IsUnsafeCopyClass(focusWindow) || IsUnsafeCopyClass(window))
            return false;

        try
        {
            if (AutomationElement.FocusedElement is { } focus)
            {
                var info = focus.Current;
                var handle = (nint)info.NativeWindowHandle;
                if (!IsVisibleExternalElement(info) || (handle != 0 && GetAncestor(handle, RootWindow) != window))
                    return false;
                return info.ControlType == ControlType.Text || (IsDocumentHost(info.ControlType) &&
                    (info.ControlType != ControlType.Window || IsKnownReader(processId)));
            }
        }
        catch (Exception error) when (IsUnavailableAutomation(error)) { }

        return IsKnownReader(processId);
    }

    // These browsers and readers implement Ctrl+C as Copy even if UIA focus is unavailable.
    private static bool IsKnownReader(uint processId)
    {
        using var source = Process.GetProcessById((int)processId);
        return source.ProcessName.ToLowerInvariant() is "chrome" or "msedge" or "firefox" or "acrobat" or
            "acrord32" or "sumatrapdf" or "foxitpdfreader" or "foxitreader" or "pdfxedit" or "ebook-viewer";
    }

    private static bool IsUnsafeCopyClass(nint hwnd)
    {
        var name = new StringBuilder(128);
        if (GetClassName(hwnd, name, name.Capacity) == 0)
            return true;
        var value = name.ToString();
        return value.Equals("Edit", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("console", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("terminal", StringComparison.OrdinalIgnoreCase) ||
            value is "CASCADIA_HOSTING_WINDOW_CLASS" or "PuTTY" or "mintty";
    }

    private static bool SendCopyKeys()
    {
        const ushort control = 0x11;
        const ushort letterC = 0x43;
        CopyInput[] keys =
        [
            CopyInput.Key(control, false), CopyInput.Key(letterC, false),
            CopyInput.Key(letterC, true), CopyInput.Key(control, true)
        ];
        return SendInput((uint)keys.Length, keys, Marshal.SizeOf<CopyInput>()) == keys.Length;
    }

    private static ClipboardSnapshot? TakeClipboardSnapshot(nint clipboardWindow, CancellationToken stop)
    {
        if (!OpenClipboard(clipboardWindow))
            return null;
        var handles = new List<(uint Format, nint Data)>();
        try
        {
            var dibAvailable = IsClipboardFormatAvailable(ClipboardDib) || IsClipboardFormatAvailable(ClipboardDibV5);
            var total = 0UL;
            var formats = 0;
            var format = 0U;
            while ((format = EnumClipboardFormats(format)) != 0)
            {
                stop.ThrowIfCancellationRequested();
                if (++formats > MaxClipboardFormats)
                    return null;
                // Windows synthesizes device bitmaps and palettes from the copied DIB.
                if (dibAvailable && format is ClipboardBitmap or ClipboardPalette)
                    continue;
                if (!CanRestoreClipboardFormat(format))
                    return null;

                var original = GetClipboardData(format);
                var size = (ulong)GlobalSize(original);
                if (original == 0 || size == 0 || size > MaxClipboardBytes - total)
                    return null;
                total += size;
                var copy = OleDuplicateData(original, (ushort)format, 2);
                if (copy == 0)
                    return null;
                handles.Add((format, copy));
            }

            if (Marshal.GetLastPInvokeError() != 0)
                return null;
            var snapshot = new ClipboardSnapshot(GetClipboardSequenceNumber(), handles);
            handles = [];
            return snapshot;
        }
        finally
        {
            CloseClipboard();
            foreach (var (_, data) in handles)
                GlobalFree(data);
        }
    }

    private static bool CanRestoreClipboardFormat(uint format)
    {
        // These standard formats use independent global-memory buffers.
        if (format is 1 or 4 or 6 or 7 or ClipboardDib or 10 or 11 or UnicodeTextFormat or 15 or 16 or ClipboardDibV5)
            return true;
        if (format < 0xC000 || format > 0xFFFF)
            return false;

        // Linked OLE/Shell objects have lifetime or ownership beyond their raw bytes.
        var name = new StringBuilder(128);
        if (GetClipboardFormatName(format, name, name.Capacity) == 0)
            return false;
        return name.ToString() is "HTML Format" or "Rich Text Format" or "Rich Text Format Without Objects" or
            "PNG" or "image/png" or "JFIF" or "System.String" or "Chromium internal source URL" or
            "Preferred DropEffect" or "CanIncludeInClipboardHistory" or "CanUploadToCloudClipboard";
    }

    private sealed class ClipboardSnapshot(uint sequence, List<(uint Format, nint Data)> handles) : IDisposable
    {
        public uint Sequence { get; } = sequence;

        public void Restore()
        {
            if (!EmptyClipboard())
                return;
            for (var index = 0; index < handles.Count; index++)
            {
                var (format, data) = handles[index];
                if (SetClipboardData(format, data) != 0)
                    handles[index] = (format, 0);
            }
        }

        public void Dispose()
        {
            foreach (var (_, data) in handles)
            {
                if (data != 0)
                    GlobalFree(data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size;
        public uint Flags;
        public nint Active;
        public nint Focus;
        public nint Capture;
        public nint MenuOwner;
        public nint MoveSize;
        public nint Caret;
        public int CaretLeft;
        public int CaretTop;
        public int CaretRight;
        public int CaretBottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CopyInput
    {
        public uint Type;
        public CopyInputData Data;

        public static CopyInput Key(ushort key, bool up) => new()
        {
            Type = 1,
            Data = new CopyInputData { Keyboard = new KeyboardInput { VirtualKey = key, Flags = up ? 2U : 0U } }
        };
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct CopyInputData
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);

    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder name, int size);

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, CopyInput[] inputs, int size);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(uint extra, string className, string? title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameters);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint window);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern nint GetClipboardOwner();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll", EntryPoint = "GetClipboardFormatNameW", CharSet = CharSet.Unicode)]
    private static extern int GetClipboardFormatName(uint format, StringBuilder name, int size);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern nint SetClipboardData(uint format, nint data);

    [DllImport("ole32.dll")]
    private static extern nint OleDuplicateData(nint source, ushort format, uint flags);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint memory);
}
