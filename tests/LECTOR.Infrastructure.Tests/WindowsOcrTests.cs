using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lector.Core;
using Lector.Infrastructure.Windows;

namespace Lector.Infrastructure.Tests;

public sealed class WindowsOcrTests
{
    private const string SampleText = "LECTOR LECTURE LOCALE";

    [Fact]
    public async Task UnavailableLanguageReportsRecoverableOcrFailure()
    {
        var provider = new WindowsOcrProvider();
        var frame = new ScreenFrame(new PixelRect(-1, 0, 1, 1), [255, 255, 255, 255], 4);

        var failure = await Assert.ThrowsAsync<OcrUnavailableException>(() =>
            provider.RecognizeAsync(frame, "unavailable-test-language", CancellationToken.None));

        Assert.Contains("OCR", failure.Message);
    }

    [Fact]
    public async Task CancellationStopsRecognition()
    {
        var provider = new WindowsOcrProvider();
        var frame = new ScreenFrame(new PixelRect(0, 0, 1, 1), [255, 255, 255, 255], 4);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.RecognizeAsync(frame, null, new CancellationToken(canceled: true)));
    }

    [FrenchOcrFact]
    public async Task RecognizesLocalFrenchTextAndReturnsLineBounds()
    {
        var drawingComplete = new TaskCompletionSource<ScreenFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var renderThread = new Thread(() =>
        {
            try
            {
                drawingComplete.SetResult(RenderSample());
            }
            catch (Exception exception)
            {
                drawingComplete.SetException(exception);
            }
        }) { IsBackground = true };
        renderThread.SetApartmentState(ApartmentState.STA);
        renderThread.Start();

        var frame = await drawingComplete.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var provider = new WindowsOcrProvider();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var document = await provider.RecognizeAsync(frame, "fr-FR", timeout.Token);

        Assert.Equal(SampleText, document.FullText);
        Assert.Equal("fr-FR", document.Language);
        Assert.Equal(provider.Name, document.Engine);
        var line = Assert.Single(document.Lines);
        Assert.Equal(SampleText, line.Text);
        Assert.False(line.Bounds.IsEmpty);
        Assert.Equal(line.Bounds, new PixelRect(0, 0, frame.Bounds.Width, frame.Bounds.Height).Intersect(line.Bounds));
    }

    private static ScreenFrame RenderSample()
    {
        const int width = 900;
        const int height = 180;
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            drawing.DrawText(new FormattedText(SampleText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface("Arial"), 48, Brushes.Black, 1), new Point(20, 45));
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var stride = width * 4;
        var pixels = new byte[stride * height];
        bitmap.CopyPixels(pixels, stride, 0);
        return new ScreenFrame(new PixelRect(-100, 0, width, height), pixels, stride);
    }

    private sealed class FrenchOcrFactAttribute : FactAttribute
    {
        public FrenchOcrFactAttribute()
        {
            if (!new WindowsOcrProvider().GetLanguages().Any(language => language.Tag == "fr-FR"))
                Skip = "Requires the French (France) Windows OCR component.";
        }
    }
}
