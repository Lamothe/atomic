namespace Atomic.Images;

internal readonly record struct ImageViewport(double X, double Y, double Scale)
{
    public static double FitScale(int imageWidth, int imageHeight, int width, int height) =>
        Math.Clamp(Math.Min((width - 24d) / imageWidth, (height - 24d) / imageHeight), 0.001, 1);

    public static double WheelScale(double current, double fit, double steps) =>
        Math.Clamp(current * Math.Pow(1.2, -steps), Math.Min(0.05, fit / 2), 16);

    public static ImageViewport Centred(int imageWidth, int imageHeight, int width, int height, double scale) =>
        new((width - imageWidth * scale) / 2, (height - imageHeight * scale) / 2, scale);

    public Point ToImage(Point point) => new((point.X - X) / Scale, (point.Y - Y) / Scale);

    public ImageViewport ZoomAt(double scale, Point focus)
    {
        var image = ToImage(focus);
        return new(focus.X - image.X * scale, focus.Y - image.Y * scale, scale);
    }

    public ImageViewport Translate(double dx, double dy) => new(X + dx, Y + dy, Scale);

    public ImageViewport Clamp(int imageWidth, int imageHeight, int width, int height) =>
        new(ClampAxis(X, width - imageWidth * Scale), ClampAxis(Y, height - imageHeight * Scale), Scale);

    // Larger images cover the canvas; smaller images stay entirely visible but need not snap to centre.
    private static double ClampAxis(double origin, double slack) =>
        Math.Clamp(origin, Math.Min(0, slack), Math.Max(0, slack));
}
