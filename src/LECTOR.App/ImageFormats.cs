using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lector.Core;

namespace Lector.App;

internal static class ImageFormats
{
    public static BitmapSource ToBitmap(ScreenFrame frame)
    {
        var bitmap = BitmapSource.Create(frame.Bounds.Width, frame.Bounds.Height,
            96, 96, PixelFormats.Bgr32, null, frame.Pixels, frame.Stride);
        bitmap.Freeze();
        return bitmap;
    }

    public static byte[] EncodePng(BitmapSource image)
    {
        using var stream = new MemoryStream();
        WritePng(image, stream);
        return stream.ToArray();
    }

    public static void WritePng(BitmapSource image, Stream stream)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(stream);
    }

    public static BitmapSource Decode(byte[] bytes, int? maxPixels = null)
    {
        using var input = new MemoryStream(bytes);
        var bitmap = maxPixels is int maximum
            ? DecodeThumbnail(input, maximum)
            : BitmapFrame.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        bitmap.Freeze();
        return bitmap;
    }

    private static BitmapSource DecodeThumbnail(Stream input, int maxPixels)
    {
        var frame = BitmapFrame.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        input.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.StreamSource = input;
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        if (Math.Max(width, height) > maxPixels)
        {
            if (width >= height)
                bitmap.DecodePixelWidth = maxPixels;
            else
                bitmap.DecodePixelHeight = maxPixels;
        }
        bitmap.EndInit();
        return bitmap;
    }
}
