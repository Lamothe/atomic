namespace Atomic.Images.Tests;

public sealed class ImageViewportTests
{
    [Fact]
    public void FitCentresTheImageWithoutUpscaling()
    {
        Assert.Equal(new ImageViewport(824, 624, 12, 12, 0.4), ImageViewport.Create(2000, 1500, 824, 624, null));
        Assert.Equal(new ImageViewport(824, 624, 362, 287, 1), ImageViewport.Create(100, 50, 824, 624, null));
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

    [Fact]
    public void ZoomKeepsTheSameImagePointUnderThePointerWhenThereIsRoomToScroll()
    {
        var before = ImageViewport.Create(2000, 1500, 824, 624, null);
        var after = ImageViewport.Create(2000, 1500, 824, 624, 0.63);
        var focus = new Point(610, 180);
        var image = before.ToImage(focus);
        var offset = after.ScrollOffset(image, focus, 824, 624);
        Assert.Equal((1260, 945), (after.Width, after.Height));
        var anchored = after.ToImage(new(focus.X + offset.X, focus.Y + offset.Y));
        Assert.Equal(image.X, anchored.X, 10);
        Assert.Equal(image.Y, anchored.Y, 10);
    }

    [Fact]
    public void ZoomClampsToTheImageEdgesAndKeepsSmallerAxesCentred()
    {
        var view = ImageViewport.Create(2000, 300, 824, 624, 1);
        Assert.Equal(new Point(1176, 0), view.ScrollOffset(new(1999, 299), new(30, 30), 824, 624));
        Assert.Equal(new Point(0, 0), view.ScrollOffset(new(1, 1), new(700, 400), 824, 624));
        Assert.Equal(162, view.Y);
    }
}
