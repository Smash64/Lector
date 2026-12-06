using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Lector.App.SentenceStudio;

internal static class SentenceStudioPng
{
    private const int MaximumDimension = 12_000;
    private const int MaximumPixels = 10_000_000;

    internal static BitmapSource Render(Visual visual, Size size)
    {
        // Keep very deep or wide structures in a single image with bounded bitmap memory.
        var scale = Math.Min(1.5, Math.Min(MaximumDimension / Math.Max(size.Width, size.Height),
            Math.Sqrt(MaximumPixels / size.Width / size.Height)));
        var width = Math.Max(1, (int)Math.Floor(size.Width * scale));
        var height = Math.Max(1, (int)Math.Floor(size.Height * scale));
        var bitmap = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    internal static void Save(BitmapSource bitmap, string destination) =>
        SentenceStudioImageFile.Save(destination, stream => ImageFormats.WritePng(bitmap, stream));
}

internal static class SentenceStudioImageFile
{
    internal static void Save(string destination, Action<Stream> write)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        var temporary = Path.Combine(directory, $".lector-{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
                write(stream);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
