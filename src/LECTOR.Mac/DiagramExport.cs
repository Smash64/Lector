using SkiaSharp;
using Svg.Skia;

namespace Lector.App;

internal static class DiagramExport
{
    internal static void Write(byte[] svg, string format, Stream output)
    {
        using var input = new MemoryStream(svg, writable: false);
        using var document = new SKSvg();
        var picture = document.Load(input) ?? throw new IOException("The sentence diagram could not be drawn.");
        var bounds = picture.CullRect;
        if (bounds.Width <= 0 || bounds.Height <= 0 || !float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height))
            throw new IOException("The sentence diagram has no printable size.");

        if (format == "pdf")
        {
            var scale = Math.Min(0.75f, 14_400f / Math.Max(bounds.Width, bounds.Height));
            using var pdf = SKDocument.CreatePdf(output) ?? throw new IOException("The PDF could not be created.");
            var page = pdf.BeginPage(bounds.Width * scale, bounds.Height * scale);
            page.Scale(scale);
            page.Translate(-bounds.Left, -bounds.Top);
            page.DrawPicture(picture);
            pdf.EndPage();
            pdf.Close();
            return;
        }

        var factor = Math.Min(2, Math.Min(16_000f / Math.Max(bounds.Width, bounds.Height),
            MathF.Sqrt(24_000_000f / (bounds.Width * bounds.Height))));
        var width = Math.Max(1, (int)MathF.Ceiling(bounds.Width * factor));
        var height = Math.Max(1, (int)MathF.Ceiling(bounds.Height * factor));
        using var surface = SKSurface.Create(new SKImageInfo(width, height)) ?? throw new IOException("The PNG could not be created.");
        surface.Canvas.Clear(SKColors.White);
        surface.Canvas.Scale(factor);
        surface.Canvas.Translate(-bounds.Left, -bounds.Top);
        surface.Canvas.DrawPicture(picture);
        using var image = surface.Snapshot();
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        encoded.SaveTo(output);
    }
}
