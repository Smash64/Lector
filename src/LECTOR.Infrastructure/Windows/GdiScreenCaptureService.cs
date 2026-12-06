using System.ComponentModel;
using System.Runtime.InteropServices;
using Lector.Core;

namespace Lector.Infrastructure.Windows;

public sealed class GdiScreenCaptureService : IScreenCaptureService
{
    private const uint CopyScreen = 0x00CC0020;
    private const uint IncludeLayeredWindows = 0x40000000;

    public IReadOnlyList<DisplayMonitor> GetMonitors()
    {
        var monitors = new List<DisplayMonitor>();
        MonitorCallback callback = (_, _, bounds, _) =>
        {
            var rect = Marshal.PtrToStructure<NativeRect>(bounds);
            monitors.Add(new DisplayMonitor(new PixelRect(
                rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top)));
            return true;
        };

        if (!EnumDisplayMonitors(0, 0, callback, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not enumerate the displays.");

        if (monitors.Count == 0)
            throw new InvalidOperationException("Windows did not report an available display.");

        return monitors;
    }

    public ScreenFrame Capture() => CaptureDesktop().Frame;

    public DesktopSnapshot CaptureDesktop()
    {
        // With Per-Monitor V2 enabled, the monitor rectangles are physical virtual-screen coordinates.
        var monitors = GetMonitors();
        var left = monitors.Min(monitor => monitor.Bounds.X);
        var top = monitors.Min(monitor => monitor.Bounds.Y);
        var right = monitors.Max(monitor => monitor.Bounds.Right);
        var bottom = monitors.Max(monitor => monitor.Bounds.Bottom);
        var bounds = new PixelRect(left, top, right - left, bottom - top);

        var screen = GetDC(0);
        if (screen == 0)
            throw new InvalidOperationException("Windows could not open the interactive desktop for capture.");

        nint bufferDc = 0;
        nint bitmap = 0;
        nint original = 0;
        try
        {
            bufferDc = CreateCompatibleDC(screen);
            if (bufferDc == 0)
                throw CaptureError("Windows could not allocate a capture device context.");

            var info = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = bounds.Width,
                Height = -bounds.Height,
                Planes = 1,
                BitCount = 32
            };

            bitmap = CreateDIBSection(screen, in info, 0, out var bits, 0, 0);
            if (bitmap == 0 || bits == 0)
                throw CaptureError("Windows could not allocate the desktop bitmap.");

            original = SelectObject(bufferDc, bitmap);
            if (original == 0 || original == -1)
                throw CaptureError("Windows could not select the desktop bitmap.");

            if (!BitBlt(bufferDc, 0, 0, bounds.Width, bounds.Height, screen,
                    bounds.X, bounds.Y, CopyScreen | IncludeLayeredWindows))
            {
                throw CaptureError("Windows could not copy the desktop. Try again from an unlocked desktop.");
            }

            // Complete the batched GDI write before reading DIB memory from the CPU.
            if (!GdiFlush())
                throw CaptureError("Windows did not complete the desktop copy.");

            var stride = checked(bounds.Width * 4);
            var pixels = GC.AllocateUninitializedArray<byte>(checked(stride * bounds.Height));
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            // GDI supplies BGRX. PNG and the review surface need opaque BGRA pixels.
            for (var alpha = 3; alpha < pixels.Length; alpha += 4)
                pixels[alpha] = byte.MaxValue;

            return new(new ScreenFrame(bounds, pixels, stride), monitors);
        }
        finally
        {
            if (original != 0 && original != -1)
                SelectObject(bufferDc, original);
            if (bitmap != 0)
                DeleteObject(bitmap);
            if (bufferDc != 0)
                DeleteDC(bufferDc);
            ReleaseDC(0, screen);
        }
    }

    private static Win32Exception CaptureError(string message) => new(Marshal.GetLastWin32Error(), message);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ColorsUsed;
        public uint ColorsImportant;
    }

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool MonitorCallback(nint monitor, nint dc, nint bounds, nint data);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint window, nint dc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateCompatibleDC(nint dc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateDIBSection(nint dc, in BitmapInfoHeader info, uint usage, out nint bits,
        nint section, uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint SelectObject(nint dc, nint obj);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(nint destination, int x, int y, int width, int height,
        nint source, int sourceX, int sourceY, uint operation);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GdiFlush();

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint obj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint dc);
}
