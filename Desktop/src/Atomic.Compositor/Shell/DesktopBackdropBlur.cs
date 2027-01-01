using System.Runtime.InteropServices;

namespace Atomic.Desktop.Compositor;

/// <summary>The shared blur and dimming used behind the Dashboard and Taskbar.</summary>
internal sealed class DesktopBackdropBlur
{
    private const int SampleSize = 2;
    private const int PassRadius = 18;
    private readonly FrostedGlass _blur = new(tinted: false);
    private uint[] _sampleBuffer = [];

    // Both box passes contribute to damage, as does the downsampling footprint.
    internal const int LogicalReach = (2 * PassRadius + 1) * SampleSize;

    internal static DamageRect SampleRegion(DamageRect dock, int width, int height, int scale)
    {
        var factor = SampleSize * scale;
        var sample = dock.Inflate((LogicalReach + FrostedGlass.BlurRadius) * scale)
            .Intersect(DamageRect.For(width, height));
        var left = sample.X / factor * factor;
        var top = sample.Y / factor * factor;
        // Align the source to the same sampling grid as a full Dashboard backdrop.
        var right = Math.Min(width, (sample.X + sample.W + factor - 1) / factor * factor);
        var bottom = Math.Min(height, (sample.Y + sample.H + factor - 1) / factor * factor);
        return new DamageRect(left, top, right - left, bottom - top);
    }

    // Source and destination may overlap: sampling finishes before the upscale.
    internal void Apply(ReadOnlySpan<byte> pixels, int width, int height, int stride, int scale,
        Span<byte> destination, int destinationStride)
    {
        // Blur below logical resolution to keep the opening frame quick at 4K.
        var factor = SampleSize * scale;
        var smallWidth = (width + factor - 1) / factor;
        var smallHeight = (height + factor - 1) / factor;
        var count = checked(smallWidth * smallHeight);
        if (_sampleBuffer.Length < count) _sampleBuffer = GC.AllocateUninitializedArray<uint>(count);
        var samples = _sampleBuffer.AsSpan(0, count);
        var source = MemoryMarshal.Cast<byte, uint>(pixels);
        var rowStride = stride / 4;
        for (var y = 0; y < smallHeight; y++)
        {
            var top = y * factor * rowStride;
            var bottom = Math.Min(y * factor + factor - 1, height - 1) * rowStride;
            for (var x = 0; x < smallWidth; x++)
            {
                var left = x * factor;
                var right = Math.Min(left + factor - 1, width - 1);
                var topSample = Blitter.MixOpaque(source[top + left], source[top + right], 128);
                var bottomSample = Blitter.MixOpaque(source[bottom + left], source[bottom + right], 128);
                samples[y * smallWidth + x] = Blitter.MixOpaque(topSample, bottomSample, 128);
            }
        }

        var small = MemoryMarshal.AsBytes(samples);
        // Each sample spans two logical pixels, so each blur pass has a 36-pixel logical radius.
        _blur.BlurBackdrop(small, smallWidth, smallHeight, radius: PassRadius, dimming: 102);
        Blitter.Blit(destination, width, height, destinationStride, small, smallWidth, smallHeight, smallWidth * 4,
            ShmFormats.Xrgb8888, 0, 0, width, height);
    }
}
