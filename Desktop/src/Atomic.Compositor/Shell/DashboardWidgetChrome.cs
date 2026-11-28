using System.Runtime.InteropServices;

#if ATOMIC_DASHBOARD_WIDGETS
using Atomic.Desktop.Compositor;
namespace Atomic.Desktop.DashboardWidgets;
#else
namespace Atomic.Desktop.Compositor;
#endif

internal static class DashboardWidgetChrome
{
    internal const uint Text = 0xFFFFFFFF;
    internal const uint Secondary = 0xFFD4CED0;
    internal const uint Accent = 0xFFDDEFFF;

    internal static void DrawGlass(Span<byte> pixels, int stride, int scale, Rect rect, in DamageRect damage, int radius = 18)
    {
        // White at 6.7% across the fill and 11% along the one-pixel edge.
        const uint fill = 0x11111111;
        const uint edge = 0x1C1C1C1C;
        var bounds = rect.ToDamage(scale);
        var area = bounds.Intersect(damage).Intersect(DamageRect.For(stride / 4, pixels.Length / stride));
        var rounding = Math.Min(radius * scale, Math.Min(bounds.W, bounds.H) / 2);
        var innerRounding = Math.Max(0, rounding - scale);
        var destination = MemoryMarshal.Cast<byte, uint>(pixels);
        var pitch = stride / 4;

        for (var y = area.Y; y < area.Y + area.H; y++)
        {
            var distance = Math.Min(y - bounds.Y, bounds.Y + bounds.H - 1 - y);
            var inset = CornerInset(distance, rounding);
            var left = Math.Max(area.X, bounds.X + inset);
            var right = Math.Min(area.X + area.W, bounds.X + bounds.W - inset);
            var innerInset = distance < scale ? bounds.W : scale + CornerInset(distance - scale, innerRounding);
            for (var x = left; x < right; x++)
            {
                var colour = x >= bounds.X + innerInset && x < bounds.X + bounds.W - innerInset ? fill : edge;
                Blitter.Blend(ref destination[y * pitch + x], colour);
            }
        }
    }

    private static int CornerInset(int distance, int radius) => distance >= radius
        ? 0 : radius - (int)Math.Sqrt(radius * radius - (radius - distance) * (radius - distance));

    internal static void DrawScrollBar(Span<byte> pixels, int stride, int scale, in DamageRect damage, Rect track,
        int visible, int total, int offset)
    {
        if (visible <= 0 || total <= visible || track.H <= 0)
        {
            return;
        }
        var thumb = Math.Clamp(track.H * visible / total, Math.Min(18, track.H), track.H);
        var y = track.Y + offset * (track.H - thumb) / (total - visible);
        Chrome.BlendRoundedRect(pixels, stride, track, 2, 0x16000000, scale, damage);
        Chrome.BlendRoundedRect(pixels, stride, track with { Y = y, H = thumb }, 2, 0x82FFFFFF, scale, damage);
    }

    internal static void CenteredLabel(Span<byte> pixels, int stride, int scale, string text, Rect box, int em,
        uint colour = Text)
    {
        text = ShellText.Fit(text, em, box.W);
        var x = (box.X + (box.W - ShellText.Measure(text, em).Width) / 2) * scale;
        ShellText.DrawText(pixels, stride / 4, pixels.Length / stride, stride, text, x,
            ShellText.InkCenteredY(text, em, box, scale), colour, em, scale);
    }

    internal static void Label(Span<byte> pixels, int stride, int scale, string text, int x, int y, int em,
        uint colour = Text, int maximum = int.MaxValue) =>
        ShellText.DrawText(pixels, stride / 4, pixels.Length / stride, stride, ShellText.Fit(text, em, maximum),
            x * scale, y * scale, colour, em, scale);
}
