namespace Lector.Core;

public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public PixelRect Intersect(PixelRect other)
    {
        var x = Math.Max(X, other.X);
        var y = Math.Max(Y, other.Y);
        return new(x, y, Math.Max(0, Math.Min(Right, other.Right) - x),
            Math.Max(0, Math.Min(Bottom, other.Bottom) - y));
    }
}

public static class DisplayCoordinateMapper
{
    public static PixelRect Select(int startX, int startY, int endX, int endY, PixelRect desktop) =>
        new PixelRect(Math.Min(startX, endX), Math.Min(startY, endY),
            Math.Abs(endX - startX), Math.Abs(endY - startY)).Intersect(desktop);

    public static (double X, double Y, double Width, double Height) ToMonitorDips(
        PixelRect selection, PixelRect monitor, double scaleX, double scaleY)
    {
        var visible = selection.Intersect(monitor);
        return ((visible.X - monitor.X) / scaleX, (visible.Y - monitor.Y) / scaleY,
            visible.Width / scaleX, visible.Height / scaleY);
    }
}

public sealed record ScreenFrame(PixelRect Bounds, byte[] Pixels, int Stride)
{
    public ScreenFrame Crop(PixelRect region)
    {
        var clipped = region.Intersect(Bounds);
        if (clipped.IsEmpty)
            throw new ArgumentOutOfRangeException(nameof(region), "Select a visible screen region.");

        var bytesPerRow = checked(clipped.Width * 4);
        var image = GC.AllocateUninitializedArray<byte>(checked(bytesPerRow * clipped.Height));
        var offset = checked((clipped.Y - Bounds.Y) * Stride + (clipped.X - Bounds.X) * 4);
        if (Stride == bytesPerRow)
        {
            Buffer.BlockCopy(Pixels, offset, image, 0, image.Length);
        }
        else
        {
            for (var row = 0; row < clipped.Height; row++)
                Buffer.BlockCopy(Pixels, offset + row * Stride, image, row * bytesPerRow, bytesPerRow);
        }

        return new(clipped, image, bytesPerRow);
    }
}

public sealed record DisplayMonitor(PixelRect Bounds);
public sealed record DesktopSnapshot(ScreenFrame Frame, IReadOnlyList<DisplayMonitor> Monitors);
public sealed record CaptureSource(string App, string WindowTitle, nint WindowHandle = 0);
public sealed record OcrLanguage(string Tag, string Name);
public sealed record OcrLine(string Text, PixelRect Bounds);
public sealed record OcrDocument(string FullText, string? Language, IReadOnlyList<OcrLine> Lines,
    string Engine, TimeSpan Duration);
public sealed class OcrUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);

public interface IScreenCaptureService
{
    ScreenFrame Capture();
    IReadOnlyList<DisplayMonitor> GetMonitors();
    DesktopSnapshot CaptureDesktop() => new(Capture(), GetMonitors());
}

public interface IApplicationContextProvider
{
    CaptureSource GetCurrent();
}

public interface ITextCaptureProvider
{
    Task<OcrDocument?> TryCaptureAsync(CaptureSource source, PixelRect region, CancellationToken cancellationToken);
}

public interface IOcrProvider
{
    string Name { get; }
    IReadOnlyList<OcrLanguage> GetLanguages();
    Task<OcrDocument> RecognizeAsync(ScreenFrame frame, string? language, CancellationToken cancellationToken);
}

public interface IRegionSelectionService
{
    Task<PixelRect?> SelectAsync(ScreenFrame frame, IReadOnlyList<DisplayMonitor> monitors);
}

public interface IGlobalHotkeyService : IDisposable
{
    event EventHandler<bool> CaptureRequested;
    IReadOnlyList<string> UnavailableShortcuts { get; }
}
