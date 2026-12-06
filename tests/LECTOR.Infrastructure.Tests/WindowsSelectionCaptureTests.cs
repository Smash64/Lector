using Lector.Infrastructure.Windows;

namespace Lector.Infrastructure.Tests;

public sealed class WindowsSelectionCaptureTests
{
    [Fact]
    public async Task MissingSourceReturnsNoSelection()
    {
        var capture = new WindowsSelectionCapture();

        var result = await capture.TryCaptureWithStatusAsync(0, CancellationToken.None);

        Assert.Null(result.Text);
        Assert.False(result.AllowCopyFallback);
    }

    [Fact]
    public async Task CancellationPreventsClipboardRead()
    {
        var capture = new WindowsSelectionCapture();
        var cancelled = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture.TryReadClipboardAsync(cancelled));
    }

    [Fact]
    public async Task AutomaticCopyRequiresSourceWindow()
    {
        var capture = new WindowsSelectionCapture();

        Assert.Null(await capture.TryCopySelectionAsync(0, CancellationToken.None));
    }
}
