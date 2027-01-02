using System.Numerics;
using StbImageSharp;

namespace Atomic.Desktop.CursorLab;

/// <summary>The ATOMIC Register mark, sized and shaded for use as a pointer.</summary>
internal static class OrbitArt
{
    internal const int FrameCount = 24;
    internal const int FrameMilliseconds = 50;

    // Art and track use a 54 × 54 design grid. Centre the logo's nucleus,
    // not its bounding box, over the click point. Leave room for the outline.
    private const float DesignSize = 54;
    private static readonly Vector2 Nucleus = new(28, 27);
    private const float ArtWidth = 0.87f;
    private static readonly ImageResult Mask = ReadMask();

    // Centreline of the rising diagonal orbit, continuing beneath the two
    // breaks in the mark. Sample by distance so the electron moves at a
    // steady speed, including around the tight ends of the orbit.
    private static readonly Vector2[] Track =
    [
        new(8, 31), new(6.2f, 35), new(6.8f, 38.1f), new(10.5f, 40.4f),
        new(16.5f, 40.1f), new(23.8f, 37.9f), new(30, 35), new(36.4f, 31),
        new(42.4f, 26), new(46.8f, 21.2f), new(48.6f, 17.1f), new(47.2f, 13.7f),
        new(43.6f, 12.2f), new(37.5f, 12.8f), new(30.5f, 15), new(23.1f, 18.6f),
        new(17, 22.5f), new(12, 26.8f),
    ];

    private static readonly Vector2[] ElectronPositions = SampleTrack();

    private static ImageResult ReadMask()
    {
        using var stream = typeof(OrbitArt).Assembly.GetManifestResourceStream("atomic-mark-mask.png")!;
        return ImageResult.FromStream(stream, ColorComponents.Grey);
    }

    internal static uint[] Render(int size)
    {
        const int Samples = 4;
        var pixels = new uint[size * size];
        var designPerPixel = DesignSize / (size * ArtWidth);
        var outline = Math.Max(0.68f, size * 0.018f) * designPerPixel;
        var diagonal = outline * 0.7071f;
        Vector2[] offsets = [new(outline, 0), new(-outline, 0), new(0, outline), new(0, -outline),
            new(diagonal, diagonal), new(-diagonal, diagonal), new(diagonal, -diagonal), new(-diagonal, -diagonal)];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var fillSum = 0f;
                var edgeSum = 0f;
                for (var sy = 0; sy < Samples; sy++)
                {
                    for (var sx = 0; sx < Samples; sx++)
                    {
                        var at = Nucleus + (new Vector2(
                            x - (size / 2) + ((sx + 0.5f) / Samples) - 0.5f,
                            y - (size / 2) + ((sy + 0.5f) / Samples) - 0.5f) * designPerPixel);
                        var fill = SampleMask(at);
                        var expanded = fill;
                        foreach (var offset in offsets)
                        {
                            expanded = Math.Max(expanded, SampleMask(at + offset));
                        }

                        fillSum += fill;
                        edgeSum += expanded;
                    }
                }

                // A translucent light mark with a darker, soft outline reads
                // on white and black without putting a disc behind the logo.
                var body = Pixel(244, 248, 237, fillSum * (0.58f / (Samples * Samples)));
                var edge = Pixel(23, 30, 26, edgeSum * (0.55f / (Samples * Samples)));
                pixels[(y * size) + x] = Over(body, edge);
            }
        }

        var dotSize = Math.Max(1, (int)Math.Round(size / 24.0));
        var start = (size / 2) - (dotSize / 2);
        for (var y = start; y < start + dotSize; y++)
        {
            for (var x = start; x < start + dotSize; x++)
            {
                pixels[(y * size) + x] = 0xFF808780u;
            }
        }

        return pixels;
    }

    internal static uint[] RenderBusy(uint[] pointer, int size, int frame)
    {
        var pixels = (uint[])pointer.Clone();
        var position = ElectronPositions[frame];
        var centre = new Vector2((size / 2) + 0.5f) + ((position - Nucleus) * (size * ArtWidth / DesignSize));
        var radius = Math.Max(0.95f, size * 0.041f);
        var rim = radius + Math.Max(0.50f, size * 0.018f);
        var opacity = 0.32f + (0.68f * SampleMask(position));
        for (var y = Math.Max(0, (int)(centre.Y - rim)); y < Math.Min(size, (int)(centre.Y + rim + 1)); y++)
        {
            for (var x = Math.Max(0, (int)(centre.X - rim)); x < Math.Min(size, (int)(centre.X + rim + 1)); x++)
            {
                var distance = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), centre);
                var edge = Pixel(20, 36, 23, opacity * Coverage(rim - distance));
                var light = Pixel(196, 249, 149, opacity * Coverage(radius - distance));
                var i = (y * size) + x;
                pixels[i] = Over(light, Over(edge, pixels[i]));
            }
        }

        return pixels;
    }

    private static float SampleMask(Vector2 point)
    {
        var x = (int)(point.X * Mask.Width / DesignSize);
        var y = (int)(point.Y * Mask.Height / DesignSize);
        return (uint)x < Mask.Width && (uint)y < Mask.Height ? Mask.Data[(y * Mask.Width) + x] / 255f : 0;
    }

    private static Vector2[] SampleTrack()
    {
        const int Subdivisions = 16;
        var points = new List<(Vector2 Point, float Distance)> { (Track[0], 0) };
        for (var i = 0; i < Track.Length; i++)
        {
            var before = Track[(i + Track.Length - 1) % Track.Length];
            var from = Track[i];
            var to = Track[(i + 1) % Track.Length];
            var after = Track[(i + 2) % Track.Length];
            for (var j = 1; j <= Subdivisions; j++)
            {
                var t = j / (float)Subdivisions;
                var a = (2 * from) + ((to - before) * t);
                var b = (2 * before) - (5 * from) + (4 * to) - after;
                var c = -before + (3 * from) - (3 * to) + after;
                var next = (a + ((b + (c * t)) * t * t)) * 0.5f;
                points.Add((next, points[^1].Distance + Vector2.Distance(points[^1].Point, next)));
            }
        }

        var frames = new Vector2[FrameCount];
        for (int frame = 0, i = 1; frame < FrameCount; frame++)
        {
            var distance = points[^1].Distance * frame / FrameCount;
            while (points[i].Distance < distance)
            {
                i++;
            }
            var (from, start) = points[i - 1];
            var (to, end) = points[i];
            frames[frame] = Vector2.Lerp(from, to, (distance - start) / (end - start));
        }
        return frames;
    }

    private static float Coverage(float distance) => Math.Clamp(distance + 0.5f, 0, 1);

    private static uint Pixel(uint r, uint g, uint b, float opacity)
    {
        var a = (uint)MathF.Round(opacity * 255);
        return (a << 24) | ((r * a / 255) << 16) | ((g * a / 255) << 8) | (b * a / 255);
    }

    private static uint Over(uint front, uint back)
    {
        var remain = 255 - (front >> 24);
        uint Mix(int shift) => ((front >> shift) & 255) + (((back >> shift) & 255) * remain / 255);
        return (Mix(24) << 24) | (Mix(16) << 16) | (Mix(8) << 8) | Mix(0);
    }
}
