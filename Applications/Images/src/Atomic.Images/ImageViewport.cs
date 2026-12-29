namespace Atomic.Images;

internal readonly record struct ImageViewport(int Width, int Height, double X, double Y, double Scale)
{
    public static double FitScale(int imageWidth, int imageHeight, int pageWidth, int pageHeight) =>
        Math.Clamp(Math.Min((pageWidth - 24d) / imageWidth, (pageHeight - 24d) / imageHeight), 0.001, 1);

    public static double WheelScale(double current, double fit, double steps) =>
        Math.Clamp(current * Math.Pow(1.2, -steps), Math.Min(0.05, fit / 2), 16);

    public static ImageViewport Create(int imageWidth, int imageHeight, int pageWidth, int pageHeight, double? zoom)
    {
        var scale = zoom ?? FitScale(imageWidth, imageHeight, pageWidth, pageHeight);
        var scaledWidth = imageWidth * scale;
        var scaledHeight = imageHeight * scale;
        var width = zoom is null ? pageWidth : Math.Max(pageWidth, (int)Math.Ceiling(scaledWidth));
        var height = zoom is null ? pageHeight : Math.Max(pageHeight, (int)Math.Ceiling(scaledHeight));
        return new(width, height, (width - scaledWidth) / 2, (height - scaledHeight) / 2, scale);
    }

    public Point ToImage(Point point) => new((point.X - X) / Scale, (point.Y - Y) / Scale);

    public Point ScrollOffset(Point image, Point focus, int pageWidth, int pageHeight) => new(
        Math.Clamp(X + image.X * Scale - focus.X, 0, Width - pageWidth),
        Math.Clamp(Y + image.Y * Scale - focus.Y, 0, Height - pageHeight));
}
