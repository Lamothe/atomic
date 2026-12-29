namespace Atomic.Images.Tests;

public sealed class ImageViewportTests
{
    [Theory]
    [InlineData(2000, 1500, 12, 12, 0.4)]
    [InlineData(100, 50, 362, 287, 1)]
    public void FitCentresTheImageWithoutUpscaling(int imageWidth, int imageHeight, double x, double y, double scale)
    {
        var fit = ImageViewport.FitScale(imageWidth, imageHeight, 824, 624);
        Assert.Equal(new ImageViewport(x, y, scale), ImageViewport.Centred(imageWidth, imageHeight, 824, 624, fit));
    }

    [Fact]
    public void WheelZoomStartsFromFitAndHasBoundedIncrements()
    {
        const double fit = 0.01;
        var zoomed = ImageViewport.WheelScale(fit, fit, -1);
        Assert.Equal(0.012, zoomed, 10);
        Assert.Equal(fit, ImageViewport.WheelScale(zoomed, fit, 1), 10);
        Assert.Equal(0.005, ImageViewport.WheelScale(fit, fit, 100));
        Assert.Equal(16, ImageViewport.WheelScale(fit, fit, -100));
    }

    [Theory]
    [InlineData(0.405)] // Still fits; do not recenter on this step.
    [InlineData(0.6)]  // Overflows; both axes can follow the pointer.
    public void ZoomKeepsTheImagePointUnderThePointerOnEitherSideOfTheFitThreshold(double scale)
    {
        var before = ImageViewport.Centred(2000, 1500, 824, 624, 0.4);
        var focus = new Point(610, 180);
        var image = before.ToImage(focus);
        var after = before.ZoomAt(scale, focus).Clamp(2000, 1500, 824, 624);
        var anchored = after.ToImage(focus);
        Assert.Equal(image.X, anchored.X, 10);
        Assert.Equal(image.Y, anchored.Y, 10);
    }

    [Fact]
    public void RepeatedPanClampsToTheEdgesAndImmediatelyMovesBackWhenReversed()
    {
        var view = new ImageViewport(-200, -150, 1);
        var atTopRight = view.Translate(-2000, 1000).Clamp(2000, 1500, 824, 624);
        Assert.Equal(new ImageViewport(-1176, 0, 1), atTopRight);
        Assert.Equal(new ImageViewport(-1156, -15, 1), atTopRight.Translate(20, -15).Clamp(2000, 1500, 824, 624));
        var atBottomLeft = view.Translate(2000, -1000).Clamp(2000, 1500, 824, 624);
        Assert.Equal(new ImageViewport(0, -876, 1), atBottomLeft);
    }

    [Fact]
    public void SmallerAxisStaysFullyVisibleWithoutBeingForcedToCentre()
    {
        Assert.Equal(new ImageViewport(-200, 230, 1), new ImageViewport(-200, 230, 1).Clamp(2000, 300, 824, 624));
        Assert.Equal(new ImageViewport(0, 324, 1), new ImageViewport(100, 500, 1).Clamp(2000, 300, 824, 624));
        Assert.Equal(new ImageViewport(-1176, 0, 1), new ImageViewport(-2000, -40, 1).Clamp(2000, 300, 824, 624));
    }
}
