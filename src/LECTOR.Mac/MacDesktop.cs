using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace Lector.App;

internal sealed class MacDesktop : IDisposable
{
    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";
    private const string Services = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string Core = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Signature = 0x4C435452;
    private const uint KeyClass = 0x6B657962;
    private const uint HotkeyParameter = 0x2D2D2D2D;
    private const uint HotkeyIdType = 0x686B6964;
    private readonly HotKeyHandler handler;
    private readonly List<nint> registrations = [];
    private nint handlerRef;
    private readonly Action<uint> requested;

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct EventType(uint Class, uint Kind);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct HotkeyId(uint Signature, uint Id);
    private delegate int HotKeyHandler(nint call, nint eventRef, nint context);

    internal MacDesktop(Action<uint> requested)
    {
        this.requested = requested;
        handler = Dispatch;
        if (!OperatingSystem.IsMacOS()) return;
        var target = GetApplicationEventTarget();
        if (InstallEventHandler(target, handler, 1, [new(KeyClass, 6)], 0, out handlerRef) != 0) return;
        Register(49, 1);
        Register(1, 2);
        Register(17, 3);

        void Register(uint key, uint id)
        {
            const uint optionShift = (1u << 11) | (1u << 9);
            if (RegisterEventHotKey(key, optionShift, new(Signature, id), target, 0, out var registration) == 0)
                registrations.Add(registration);
        }
    }

    internal bool AllShortcutsRegistered => registrations.Count == 3;

    private int Dispatch(nint call, nint eventRef, nint context)
    {
        if (GetEventParameter(eventRef, HotkeyParameter, HotkeyIdType, 0, 8, 0, out var id) != 0 ||
            id.Signature != Signature) return -9874;
        Dispatcher.UIThread.Post(() => requested(id.Id));
        return 0;
    }

    internal static (string Text, string? App, string? Title)? ReadSelection()
    {
        if (!OperatingSystem.IsMacOS() || !AXIsProcessTrusted()) return null;
        using var pool = new ObjC.Pool();
        var workspace = ObjC.Send(ObjC.Class("NSWorkspace"), "sharedWorkspace");
        var active = ObjC.Send(workspace, "frontmostApplication");
        var pid = (int)ObjC.Send(active, "processIdentifier");
        if (pid <= 0 || pid == Environment.ProcessId) return null;

        var root = AXUIElementCreateApplication(pid);
        try
        {
            AXUIElementSetMessagingTimeout(root, 0.2f);
            var focused = Attribute(root, "AXFocusedUIElement");
            try
            {
                var value = Attribute(focused, "AXSelectedText");
                try
                {
                    if (value == 0 || CFGetTypeID(value) != CFStringGetTypeID()) return null;
                    var text = ObjC.StringValue(value);
                    if (string.IsNullOrWhiteSpace(text)) return null;
                    return (text, ObjC.StringValue(ObjC.Send(active, "localizedName")), AttributeText(root, "AXFocusedWindow", "AXTitle"));
                }
                finally { Release(value); }
            }
            finally { Release(focused); }
        }
        finally { Release(root); }
    }

    private static string? AttributeText(nint root, string attribute, string nested)
    {
        var container = Attribute(root, attribute);
        try
        {
            var value = Attribute(container, nested);
            try { return value != 0 && CFGetTypeID(value) == CFStringGetTypeID() ? ObjC.StringValue(value) : null; }
            finally { Release(value); }
        }
        finally { Release(container); }
    }

    private static nint Attribute(nint element, string name) =>
        element != 0 && AXUIElementCopyAttributeValue(element, ObjC.String(name), out var value) == 0 ? value : 0;

    internal static bool AccessibilityAllowed => OperatingSystem.IsMacOS() && AXIsProcessTrusted();

    internal static void OpenPermissionSettings(string section)
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var process = Process.Start(new ProcessStartInfo("/usr/bin/open") { ArgumentList =
            { "x-apple.systempreferences:com.apple.preference.security?" + section } });
    }

    internal static async Task<byte[]?> CaptureAsync()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        var temp = Directory.CreateTempSubdirectory("lector-capture-");
        try
        {
            var path = Path.Combine(temp.FullName, "capture.png");
            using var process = Process.Start(new ProcessStartInfo("/usr/sbin/screencapture")
            {
                ArgumentList = { "-i", "-x", "-t", "png", path },
                UseShellExecute = false
            }) ?? throw new IOException("Screen capture could not start.");
            await process.WaitForExitAsync();
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > 25 * 1024 * 1024) throw new IOException("The screenshot is larger than 25 MB.");
            return await File.ReadAllBytesAsync(path);
        }
        finally { temp.Delete(recursive: true); }
    }

    internal static bool ScreenCaptureAllowed => OperatingSystem.IsMacOS() && CGPreflightScreenCaptureAccess();
    internal static void RequestScreenCaptureAccess()
    {
        if (OperatingSystem.IsMacOS() && !ScreenCaptureAllowed) CGRequestScreenCaptureAccess();
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsMacOS()) return;
        foreach (var item in registrations) UnregisterEventHotKey(item);
        if (handlerRef != 0) RemoveEventHandler(handlerRef);
    }

    private static void Release(nint value)
    {
        if (value != 0) CFRelease(value);
    }

    [DllImport(Carbon)] private static extern nint GetApplicationEventTarget();
    [DllImport(Carbon)] private static extern int InstallEventHandler(nint target, HotKeyHandler handler, uint count,
        EventType[] types, nint context, out nint result);
    [DllImport(Carbon)] private static extern int RegisterEventHotKey(uint key, uint modifiers, HotkeyId id,
        nint target, uint options, out nint registration);
    [DllImport(Carbon)] private static extern int UnregisterEventHotKey(nint registration);
    [DllImport(Carbon)] private static extern int RemoveEventHandler(nint handler);
    [DllImport(Carbon)] private static extern int GetEventParameter(nint evt, uint name, uint type, nint actual,
        uint size, nint actualSize, out HotkeyId result);
    [DllImport(Services)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool AXIsProcessTrusted();
    [DllImport(Services)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGPreflightScreenCaptureAccess();
    [DllImport(Services)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGRequestScreenCaptureAccess();
    [DllImport(Services)] private static extern nint AXUIElementCreateApplication(int pid);
    [DllImport(Services)] private static extern int AXUIElementSetMessagingTimeout(nint element, float timeout);
    [DllImport(Services)] private static extern int AXUIElementCopyAttributeValue(nint element, nint name, out nint result);
    [DllImport(Core)] private static extern void CFRelease(nint value);
    [DllImport(Core)] private static extern nuint CFGetTypeID(nint value);
    [DllImport(Core)] private static extern nuint CFStringGetTypeID();
}
