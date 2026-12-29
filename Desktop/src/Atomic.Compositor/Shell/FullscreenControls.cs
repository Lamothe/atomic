namespace Atomic.Desktop.Compositor;

internal enum FullscreenAction { ExitFullscreen, Quit }

/// <summary>The two mouse controls that slide in above a fullscreen window.</summary>
internal readonly record struct FullscreenControls(Rect ExitButton, Rect QuitButton)
{
    internal const int RevealEdge = 2;
    internal const int Diameter = 40;
    internal const int Margin = 8;
    // Leave room to move from the edge to either button, even from an output corner.
    internal const int KeepOpenHeight = Margin + Diameter + Margin;
    internal const int SlideMilliseconds = 160;
    private const int Gap = 10;
    private const int Radius = Diameter / 2;

    internal static FullscreenControls Layout(int outputWidth, int y)
    {
        var x = (outputWidth - 2 * Diameter - Gap) / 2;
        return new(new Rect(x, y, Diameter, Diameter), new Rect(x + Diameter + Gap, y, Diameter, Diameter));
    }

    internal DamageRect ToDamage(int scale) => ExitButton.ToDamage(scale).Union(QuitButton.ToDamage(scale));

    internal FullscreenAction? Hit(int x, int y) => HitCircle(ExitButton, x, y) ? FullscreenAction.ExitFullscreen :
        HitCircle(QuitButton, x, y) ? FullscreenAction.Quit : null;

    private static bool HitCircle(Rect bounds, int x, int y)
    {
        if (!bounds.Contains(x, y))
            return false;

        // Match Chrome.BlendRoundedRect's circle, rather than eating clicks in its transparent corners.
        var dy = Radius - Math.Min(y - bounds.Y, bounds.Y + bounds.H - 1 - y);
        var halfWidth = (int)Math.Sqrt(Radius * Radius - dy * dy);
        return x >= bounds.X + Radius - halfWidth && x < bounds.X + Radius + halfWidth;
    }

    internal DockLabel? HoverLabel(FullscreenAction? action, int outputWidth) => action switch
    {
        FullscreenAction.ExitFullscreen => DockLabel.CreateBelow(ExitButton, "Exit Fullscreen", outputWidth),
        FullscreenAction.Quit => DockLabel.CreateBelow(QuitButton, "Quit", outputWidth),
        _ => null,
    };

    internal void Draw(Span<byte> pixels, int stride, int scale, FullscreenAction? hovered, in DamageRect damage)
    {
        DrawButton(pixels, stride, scale, ExitButton, FullscreenAction.ExitFullscreen, hovered, damage);
        DrawButton(pixels, stride, scale, QuitButton, FullscreenAction.Quit, hovered, damage);
    }

    private static void DrawButton(Span<byte> pixels, int stride, int scale, Rect bounds,
        FullscreenAction action, FullscreenAction? hovered, in DamageRect damage)
    {
        if (!damage.Intersects(bounds.ToDamage(scale)))
            return;

        Chrome.BlendRoundedRect(pixels, stride, bounds, Radius, 0xFF89898E, scale, damage);
        var face = new Rect(bounds.X + 1, bounds.Y + 1, bounds.W - 2, bounds.H - 2);
        var background = action != hovered ? Chrome.PanelBackground : action == FullscreenAction.Quit
            ? WindowTitleBar.HoverCloseBackground : WindowTitleBar.HoverButtonBackground;
        Chrome.BlendRoundedRect(pixels, stride, face, Radius - 1, background, scale, damage);

        var x = bounds.X + Radius;
        var y = bounds.Y + Radius;
        if (action == FullscreenAction.ExitFullscreen)
        {
            // Four brackets facing inwards: shrink the view, not close it.
            for (var side = 0; side < 2; side++)
            {
                var left = x - 8 + side * 10;
                var top = y - 8 + side * 10;
                Chrome.BlendRoundedRect(pixels, stride, new Rect(left, y - 4, 6, 2), 0, Chrome.PanelText, scale, damage);
                Chrome.BlendRoundedRect(pixels, stride, new Rect(left, y + 2, 6, 2), 0, Chrome.PanelText, scale, damage);
                Chrome.BlendRoundedRect(pixels, stride, new Rect(x - 4, top, 2, 6), 0, Chrome.PanelText, scale, damage);
                Chrome.BlendRoundedRect(pixels, stride, new Rect(x + 2, top, 2, 6), 0, Chrome.PanelText, scale, damage);
            }
        }
        else
        {
            for (var dy = -5; dy < 5; dy++)
            {
                Chrome.BlendRoundedRect(pixels, stride, new Rect(x + dy - 1, y + dy, 3, 1), 0, Chrome.PanelText, scale, damage);
                Chrome.BlendRoundedRect(pixels, stride, new Rect(x - dy - 2, y + dy, 3, 1), 0, Chrome.PanelText, scale, damage);
            }
        }
    }
}
