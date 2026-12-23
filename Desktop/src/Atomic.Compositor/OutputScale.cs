namespace Atomic.Desktop.Compositor;

/// <summary>The requested physical size of a logical pixel, independent of the integer raster scale.</summary>
internal readonly record struct OutputScale(int Percent)
{
    internal bool IsFractional => Percent % 100 != 0;
    internal int RasterScale => (Percent + 99) / 100;

    internal (int Width, int Height) LogicalSize(int width, int height) =>
        (width * 100 / Percent, height * 100 / Percent);
}
