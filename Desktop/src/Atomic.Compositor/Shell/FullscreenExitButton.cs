namespace Atomic.Desktop.Compositor;

/// <summary>The mouse-only escape hatch above a fullscreen window.</summary>
internal static class FullscreenExitButton
{
    internal const int RevealEdge = 2;
    internal const int Height = 40;
    internal const int Margin = 8;
    // Leave room to move from the edge to the pill, even from an output corner.
    internal const int KeepOpenHeight = Margin + Height + Margin;
    internal const int SlideMilliseconds = 160;
    private const int Width = 168;
    private const int LabelEm = 16;
    private const string Label = "Exit Fullscreen";

    internal static Rect Bounds(int outputWidth, int y)
    {
        var width = Math.Min(outputWidth, Width);
        return new Rect((outputWidth - width) / 2, y, width, Height);
    }

    internal static bool Hit(Rect bounds, int x, int y)
    {
        if (!bounds.Contains(x, y))
            return false;

        // Use the same round ends as Chrome.BlendRoundedRect.
        var radius = Math.Min(bounds.W, bounds.H) / 2;
        var distance = Math.Min(y - bounds.Y, bounds.Y + bounds.H - 1 - y);
        var dy = Math.Max(0, radius - distance);
        var inset = radius - (int)Math.Sqrt(radius * radius - dy * dy);
        return x >= bounds.X + inset && x < bounds.X + bounds.W - inset;
    }

    internal static void Draw(Span<byte> pixels, int width, int height, int stride, int scale,
        Rect bounds, bool hovered, in DamageRect damage)
    {
        var clip = bounds.ToDamage(scale).Intersect(damage).Intersect(DamageRect.For(width, height));
        if (clip.IsEmpty)
            return;

        var radius = bounds.H / 2;
        Chrome.BlendRoundedRect(pixels, stride, bounds, radius, 0xFF89898E, scale, clip);
        var fill = new Rect(bounds.X + 1, bounds.Y + 1, bounds.W - 2, bounds.H - 2);
        Chrome.BlendRoundedRect(pixels, stride, fill, radius - 1,
            hovered ? 0xFF46464D : Chrome.PanelBackground, scale, clip);

        var text = ShellText.Fit(Label, LabelEm, bounds.W - 20);
        var x = (bounds.X + (bounds.W - ShellText.Measure(text, LabelEm).Width) / 2) * scale;
        var y = ShellText.InkCenteredY(text, LabelEm, bounds, scale);
        var viewport = pixels[(clip.Y * stride + clip.X * 4)..];
        ShellText.DrawText(viewport, clip.W, clip.H, stride, text, x - clip.X, y - clip.Y,
            Chrome.PanelText, LabelEm, scale);
    }
}
