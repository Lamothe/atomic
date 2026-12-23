using System.Runtime.InteropServices;

namespace Atomic.Desktop.Compositor;

/// <summary>Downsamples the integer raster into the physical mode without changing that mode.</summary>
internal sealed class FractionalScanout
{
    private readonly record struct Tap(int First, int Second, uint Weight);
    private readonly Tap[] _columns;
    private readonly Tap[] _rows;
    private readonly int _width;
    private readonly int _height;
    internal int RasterWidth { get; }
    internal int RasterHeight { get; }

    internal FractionalScanout(int width, int height, int rasterWidth, int rasterHeight)
    {
        (_width, _height) = (width, height);
        (RasterWidth, RasterHeight) = (rasterWidth, rasterHeight);
        _columns = Taps(width, rasterWidth);
        _rows = Taps(height, rasterHeight);
    }

    private static Tap[] Taps(int destination, int source)
    {
        var taps = new Tap[destination];
        for (var i = 0; i < taps.Length; i++)
        {
            // Filter around the centre of each output pixel. At our raster
            // scales (2x for 125% and 150%) each tap is within the pixel's footprint.
            var numerator = (2L * i + 1) * source - destination;
            var denominator = 2L * destination;
            var first = (int)(numerator / denominator);
            var weight = (uint)(numerator % denominator * 256 / denominator);
            taps[i] = new(first, Math.Min(first + 1, source - 1), weight);
        }
        return taps;
    }

    internal DamageRect PhysicalRegion(DamageRect raster) => Map(raster, RasterWidth, RasterHeight, _width, _height);
    internal DamageRect RasterRegion(DamageRect physical) => Map(physical, _width, _height, RasterWidth, RasterHeight);

    // Round outwards: a changed raster pixel may contribute to two adjacent
    // output pixels. When repainting, regenerate the full source footprint.
    private static DamageRect Map(DamageRect area, int fromWidth, int fromHeight, int toWidth, int toHeight)
    {
        if (area.IsEmpty) return default;
        var left = (int)((long)area.X * toWidth / fromWidth);
        var top = (int)((long)area.Y * toHeight / fromHeight);
        var right = (int)(((long)(area.X + area.W) * toWidth + fromWidth - 1) / fromWidth);
        var bottom = (int)(((long)(area.Y + area.H) * toHeight + fromHeight - 1) / fromHeight);
        return new(left, top, right - left, bottom - top);
    }

    internal void Sample(ReadOnlySpan<byte> source, Span<byte> destination, DamageRect region)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(source);
        var output = MemoryMarshal.Cast<byte, uint>(destination);
        for (var y = region.Y; y < region.Y + region.H; y++)
        {
            var lines = _rows[y];
            var top = pixels.Slice(lines.First * RasterWidth, RasterWidth);
            var bottom = pixels.Slice(lines.Second * RasterWidth, RasterWidth);
            var row = output.Slice(y * _width, _width);
            for (var x = region.X; x < region.X + region.W; x++)
            {
                var tap = _columns[x];
                var a = Blitter.MixOpaque(top[tap.First], top[tap.Second], tap.Weight);
                var b = Blitter.MixOpaque(bottom[tap.First], bottom[tap.Second], tap.Weight);
                row[x] = Blitter.MixOpaque(a, b, lines.Weight);
            }
        }
    }
}
