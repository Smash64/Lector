using System.Runtime.InteropServices;

namespace Lector.App;

internal static class ObjC
{
    private const string Library = "/usr/lib/libobjc.A.dylib";
    internal static nint Class(string name) => objc_getClass(name);
    internal static nint Send(nint receiver, string selector) => Message(receiver, sel_registerName(selector));
    internal static nint Send(nint receiver, string selector, nint arg) => Message1(receiver, sel_registerName(selector), arg);
    internal static nint Send(nint receiver, string selector, nint arg, nint arg2) =>
        Message2(receiver, sel_registerName(selector), arg, arg2);
    internal static nint String(string value) => FromUtf8(Class("NSString"), sel_registerName("stringWithUTF8String:"), value);
    internal static string? StringValue(nint value) => Marshal.PtrToStringUTF8(Send(value, "UTF8String"));

    internal sealed class Pool : IDisposable
    {
        private readonly nint value = Send(Send(Class("NSAutoreleasePool"), "alloc"), "init");
        public void Dispose() => Send(value, "drain");
    }

    [DllImport(Library)] private static extern nint objc_getClass(string name);
    [DllImport(Library)] private static extern nint sel_registerName(string name);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern nint Message(nint receiver, nint selector);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern nint Message1(nint receiver, nint selector, nint arg);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern nint Message2(nint receiver, nint selector, nint arg, nint arg2);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern nint FromUtf8(nint receiver, nint selector,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
}
