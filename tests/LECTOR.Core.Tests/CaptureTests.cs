using Lector.Core;

public class CaptureTests
{
    [Fact]
    public void ReverseDragAcrossNegativeOriginKeepsPhysicalCoordinates()
    {
        var desktop = new PixelRect(-1440, -900, 4000, 2400);
        var region = DisplayCoordinateMapper.Select(600, 700, -1600, -400, desktop);
        Assert.Equal(new PixelRect(-1440, -400, 2040, 1100), region);
    }

    [Fact]
    public void RegionIsProjectedIndependentlyAtMixedDpi()
    {
        var left = new PixelRect(-1200, 0, 1200, 1000);
        var right = new PixelRect(0, 0, 1600, 1000);
        var selection = new PixelRect(-150, 150, 300, 300);

        Assert.Equal((700d, 100d, 100d, 200d), DisplayCoordinateMapper.ToMonitorDips(selection, left, 1.5, 1.5));
        Assert.Equal((0d, 120d, 120d, 240d), DisplayCoordinateMapper.ToMonitorDips(selection, right, 1.25, 1.25));
    }

    [Fact]
    public void CropUsesNegativeOriginAndSourceStride()
    {
        var frame = new ScreenFrame(new(-3, -2, 3, 2), Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(), 16);
        var result = frame.Crop(new(-2, -2, 2, 2));
        Assert.Equal(new PixelRect(-2, -2, 2, 2), result.Bounds);
        Assert.Equal(8, result.Stride);
        Assert.Equal(new byte[] { 4, 5, 6, 7, 8, 9, 10, 11, 20, 21, 22, 23, 24, 25, 26, 27 }, result.Pixels);
        Assert.Throws<ArgumentOutOfRangeException>(() => frame.Crop(new(0, 0, 1, 1)));
    }

    [Fact]
    public void PackedFullWidthCropCopiesOnlyTheSelectedRows()
    {
        var pixels = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var frame = new ScreenFrame(new(-3, -2, 2, 4), pixels, 8);
        var result = frame.Crop(new(-3, -1, 2, 2));

        Assert.Equal(new PixelRect(-3, -1, 2, 2), result.Bounds);
        Assert.Equal(pixels[8..24], result.Pixels);
        Assert.NotSame(pixels, result.Pixels);
    }
}
