using System.Collections.Concurrent;

#if ATOMIC_TASKBAR
using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.Taskbar;
#else
namespace Atomic.Desktop.Compositor;
#endif

/// <summary>Small, font-independent weather artwork on a 24px grid.</summary>
internal static class WeatherIcons
{
    internal const int Size = 24;
    private const uint Gold = 0xFFFFCE61;
    private const uint Moonlight = 0xFFD9CCFF;
    private const uint CloudLight = 0xFFDCEBFF;
    private const uint CloudShadow = 0xFFA5BDD9;
    private const uint Blue = 0xFF73CAFF;
    private static readonly ConcurrentDictionary<(WeatherGlyph Glyph, int Pixels), IconImage> Icons = new();

    internal static void Draw(Span<byte> pixels, int width, int height, int stride, int scale, int x, int y, WeatherGlyph glyph)
    {
        var size = Size * scale;
        Icons.GetOrAdd((glyph, size), key => Rasterise(key.Glyph, key.Pixels))
            .Draw(pixels, width, height, stride, new Rect(x * scale, y * scale, size, size));
    }

    private static IconImage Rasterise(WeatherGlyph glyph, int size)
    {
        // Supersample once per glyph and scale to keep curves crisp on any output.
        const int samples = 4;
        const int sampleCount = samples * samples;
        var pixels = new uint[size * size];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            uint hits = 0, r = 0, g = 0, b = 0;
            for (var sy = 0; sy < samples; sy++)
            for (var sx = 0; sx < samples; sx++)
            {
                var colour = Sample(glyph, (x + (sx + .5) / samples) * Size / size,
                    (y + (sy + .5) / samples) * Size / size);
                if (colour == 0) continue;
                hits++;
                r += (colour >> 16) & 255;
                g += (colour >> 8) & 255;
                b += colour & 255;
            }
            // The blitter expects premultiplied colour, so transparent samples count as zero.
            pixels[y * size + x] = (hits * 255 / sampleCount << 24) | (r / sampleCount << 16) |
                (g / sampleCount << 8) | b / sampleCount;
        }
        return new IconImage(pixels, size, size);
    }

    private static uint Sample(WeatherGlyph glyph, double x, double y)
    {
        bool Circle(double cx, double cy, double r) => (x - cx) * (x - cx) + (y - cy) * (y - cy) <= r * r;
        bool Line(double x1, double y1, double x2, double y2, double r)
        {
            var dx = x2 - x1;
            var dy = y2 - y1;
            var t = Math.Clamp(((x - x1) * dx + (y - y1) * dy) / (dx * dx + dy * dy), 0, 1);
            return Circle(x1 + dx * t, y1 + dy * t, r);
        }
        bool Sun(double cx, double cy, double r)
        {
            if (Circle(cx, cy, r)) return true;
            for (var i = 0; i < 8; i++)
            {
                var dx = Math.Cos(i * Math.PI / 4);
                var dy = Math.Sin(i * Math.PI / 4);
                if (Line(cx + dx * (r + 1.8), cy + dy * (r + 1.8), cx + dx * (r + 3.4), cy + dy * (r + 3.4), .85))
                    return true;
            }
            return false;
        }
        bool Moon(double cx, double cy, double r) => Circle(cx, cy, r) && !Circle(cx + r * .55, cy - r * .5, r * .82);
        bool Cloud(double dx, double dy) => Circle(5 + dx, 12 + dy, 3.8) || Circle(10 + dx, 9 + dy, 5.1) ||
            Circle(16 + dx, 11.5 + dy, 4.3) || (x >= 5 + dx && x <= 16 + dx && y >= 12 + dy && y <= 15.8 + dy);

        switch (glyph)
        {
            case WeatherGlyph.Sun: return Sun(12, 12, 5.5) ? Gold : 0;
            case WeatherGlyph.Moon: return Moon(11, 12, 8) ? Moonlight : Circle(18, 5, 1.2) || Circle(20, 10, .75) ? Gold : 0;
            case WeatherGlyph.PartlyCloudy:
            case WeatherGlyph.PartlyCloudyNight:
                if (Cloud(2, 4)) return y > 17 ? CloudShadow : CloudLight;
                return glyph == WeatherGlyph.PartlyCloudy ? (Sun(8, 8, 3.6) ? Gold : 0) : (Moon(8, 8, 6.1) ? Moonlight : 0);
            case WeatherGlyph.Cloud:
                if (Cloud(2.5, 1)) return y > 14 ? CloudShadow : CloudLight;
                return Cloud(-.5, -2) ? CloudShadow : 0;
            case WeatherGlyph.Fog:
                if (Cloud(1.5, -3)) return CloudShadow;
                return Line(3, 15, 19, 15, .8) || Line(6, 19, 21, 19, .8) ? CloudLight : 0;
            case WeatherGlyph.Rain:
            case WeatherGlyph.Snow:
            case WeatherGlyph.Storm:
                if (Cloud(1.5, -1.8)) return y > 11 ? CloudShadow : CloudLight;
                return glyph switch
                {
                    WeatherGlyph.Rain when Line(7, 16, 5, 19, .9) || Line(13, 16, 10, 21, .9) || Line(18, 16, 16, 19, .9) => Blue,
                    WeatherGlyph.Snow when Circle(6, 17, 1.2) || Circle(12, 20, 1.25) || Circle(18, 17, 1.2) => CloudLight,
                    WeatherGlyph.Storm when Line(13, 14, 10, 18, 1.15) || Line(10, 18, 14, 18, 1.15) || Line(14, 18, 11, 22, 1.15) => Gold,
                    _ => 0,
                };
            default:
                return Circle(12, 12, 7.5) && (!Circle(12, 12, 6) || Line(12, 8, 12, 12, .85) || Circle(12, 15, .9)) ? CloudShadow : 0;
        }
    }
}
