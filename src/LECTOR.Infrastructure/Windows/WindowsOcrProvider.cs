using System.Diagnostics;
using System.Runtime.InteropServices;
using Lector.Core;
using global::Windows.Graphics.Imaging;
using global::Windows.Media.Ocr;
using global::Windows.Storage.Streams;
using OcrLine = Lector.Core.OcrLine;

namespace Lector.Infrastructure.Windows;

public sealed class WindowsOcrProvider : IOcrProvider
{
    private const int NoPackageIdentity = unchecked((int)0x80073D54);

    public string Name => "Windows OCR";

    public IReadOnlyList<OcrLanguage> GetLanguages()
    {
        try
        {
            return OcrEngine.AvailableRecognizerLanguages
                .Select(language => new OcrLanguage(language.LanguageTag, language.DisplayName))
                .OrderBy(language => language.Name, StringComparer.CurrentCulture)
                .ToArray();
        }
        catch (Exception exception) when (IsWindowsOcrError(exception))
        {
            return [];
        }
    }

    public async Task<OcrDocument> RecognizeAsync(ScreenFrame frame, string? language,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var elapsed = Stopwatch.StartNew();
        try
        {
            var engine = CreateEngine(language);
            var limit = checked((int)OcrEngine.MaxImageDimension);
            var scale = Math.Min(1d, (double)limit / Math.Max(frame.Bounds.Width, frame.Bounds.Height));
            var width = Math.Max(1, (int)(frame.Bounds.Width * scale));
            var height = Math.Max(1, (int)(frame.Bounds.Height * scale));
            var pixels = GetPackedPixels(frame, width, height, cancellationToken);

            using var writer = new DataWriter();
            writer.WriteBytes(pixels);
            using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                writer.DetachBuffer(), BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Ignore);

            var result = await engine.RecognizeAsync(bitmap).AsTask(cancellationToken).ConfigureAwait(false);
            var lines = result.Lines.Select(line =>
                new OcrLine(line.Text, GetLineBounds(line, frame.Bounds, width, height))).ToArray();
            return new OcrDocument(string.Join(Environment.NewLine, lines.Select(line => line.Text)),
                engine.RecognizerLanguage.LanguageTag, lines, Name, elapsed.Elapsed);
        }
        catch (Exception exception) when (exception.HResult == NoPackageIdentity)
        {
            throw new OcrUnavailableException(
                "Windows requires package identity for OCR on this system. Launch the installed LECTOR MSIX " +
                "or enter text manually.", exception);
        }
        catch (Exception exception) when (IsWindowsOcrError(exception))
        {
            throw new OcrUnavailableException(
                "Windows OCR could not run. Check the OCR components in Windows language settings. " +
                "You can still enter text manually or save the screenshot.", exception);
        }
    }

    private static OcrEngine CreateEngine(string? languageTag)
    {
        var available = OcrEngine.AvailableRecognizerLanguages;
        if (available.Count == 0)
            throw new OcrUnavailableException("No Windows OCR languages are available. Add an OCR language in Windows Settings.");

        if (string.IsNullOrWhiteSpace(languageTag))
        {
            return OcrEngine.TryCreateFromUserProfileLanguages() ?? OcrEngine.TryCreateFromLanguage(available[0])
                ?? throw new OcrUnavailableException("Windows could not initialize an installed OCR language.");
        }

        var language = available.FirstOrDefault(candidate =>
            candidate.LanguageTag.Equals(languageTag, StringComparison.OrdinalIgnoreCase));
        if (language is null)
        {
            throw new OcrUnavailableException(
                $"The Windows OCR language {languageTag} is unavailable. Install its OCR feature or choose an installed language.");
        }

        return OcrEngine.TryCreateFromLanguage(language)
            ?? throw new OcrUnavailableException($"Windows could not initialize OCR for {language.DisplayName}.");
    }

    private static bool IsWindowsOcrError(Exception exception) =>
        exception.HResult == NoPackageIdentity || exception is COMException or UnauthorizedAccessException or TypeLoadException;

    private static PixelRect GetLineBounds(global::Windows.Media.Ocr.OcrLine line, PixelRect source, int width, int height)
    {
        if (line.Words.Count == 0)
            return new PixelRect(0, 0, 0, 0);

        var bounds = line.Words.Select(word => word.BoundingRect).ToArray();
        var xScale = (double)source.Width / width;
        var yScale = (double)source.Height / height;
        var left = Math.Clamp((int)Math.Floor(bounds.Min(rect => rect.X) * xScale), 0, source.Width);
        var top = Math.Clamp((int)Math.Floor(bounds.Min(rect => rect.Y) * yScale), 0, source.Height);
        var right = Math.Clamp((int)Math.Ceiling(bounds.Max(rect => rect.X + rect.Width) * xScale), left, source.Width);
        var bottom = Math.Clamp((int)Math.Ceiling(bounds.Max(rect => rect.Y + rect.Height) * yScale), top, source.Height);
        return new PixelRect(left, top, right - left, bottom - top);
    }

    private static byte[] GetPackedPixels(ScreenFrame frame, int width, int height, CancellationToken cancellationToken)
    {
        var stride = checked(width * 4);
        if (width == frame.Bounds.Width && height == frame.Bounds.Height && frame.Stride == stride)
            return frame.Pixels;

        var pixels = new byte[checked(stride * height)];
        if (width == frame.Bounds.Width && height == frame.Bounds.Height)
        {
            for (var y = 0; y < height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                System.Buffer.BlockCopy(frame.Pixels, y * frame.Stride, pixels, y * stride, stride);
            }

            return pixels;
        }

        // Oversized regions are reduced to the limit advertised by the installed Windows engine.
        var xScale = (double)frame.Bounds.Width / width;
        var yScale = (double)frame.Bounds.Height / height;
        for (var y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceRow = (int)((y + 0.5d) * yScale) * frame.Stride;
            for (var x = 0; x < width; x++)
            {
                var sourceOffset = sourceRow + (int)((x + 0.5d) * xScale) * 4;
                var targetOffset = y * stride + x * 4;
                frame.Pixels.AsSpan(sourceOffset, 4).CopyTo(pixels.AsSpan(targetOffset, 4));
            }
        }

        return pixels;
    }
}
