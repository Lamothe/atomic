#if ATOMIC_WINDOW_CHROME
using System.Reflection;
using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.WindowChromeModule;
#else
namespace Atomic.Desktop.Compositor;
#endif

internal sealed class WindowTitleBar : IWindowChromeModule
{
    // Match the shared Electron header’s button size, gap and right inset.
    private const int ButtonDiameter = 24;
    private const int ButtonGap = 13;
    private const int ButtonInset = 11;
    private const int TitleInset = 12;
    private const int TitleEm = 15;
    private static readonly Lazy<TextRenderer?> TitleFont = new(() => TextRenderer.Load(
        ["AdwaitaSans-Bold.ttf", "Cantarell-Bold.otf", "Cantarell-Bold.ttf", "Inter-Bold.ttf", "Inter-Bold.otf",
         "OpenSans-Bold.ttf", "LiberationSans-Bold.ttf", "DejaVuSans-Bold.ttf"]));
    // Match Browser's tab row and the shared controls' 12% and 29% white overlays.
    internal const uint Background = 0xFF121212;
    internal const uint ButtonBackground = 0xFF2E2E2E;
    internal const uint HoverButtonBackground = 0xFF575757;
    internal const uint HoverCloseBackground = 0xFFC01C28;
    internal const uint ActiveTileColor = 0xFF8CBDFF;

#if ATOMIC_WINDOW_CHROME
    // The running compositor owns placement. Read its value rather than
    // inlining the build host’s constant into the reloadable module.
    private static readonly int ReservedHeight = (int)typeof(WindowChrome)
        .GetField(nameof(WindowChrome.TitleBarHeight), BindingFlags.Static | BindingFlags.NonPublic)!
        .GetRawConstantValue()!;
#else
    private const int ReservedHeight = WindowChrome.TitleBarHeight;
#endif

    public Rect Bounds(in WindowChromeFrame window) => window.HasTitleBar
        ? new Rect(window.Content.X, window.Content.Y - ReservedHeight, window.Content.W, ReservedHeight)
        : default;

    internal static Rect Button(Rect bar, TitleBarAction action) => new(
        bar.X + bar.W - ButtonInset - ButtonDiameter - ButtonSlot(action) * (ButtonDiameter + ButtonGap),
        bar.Y + (bar.H - ButtonDiameter) / 2, ButtonDiameter, ButtonDiameter);

    private static int ButtonSlot(TitleBarAction action) => action switch
    {
        TitleBarAction.Close => 0,
        TitleBarAction.Minimize => 1,
        TitleBarAction.Tile => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    public TitleBarAction? Hit(in WindowChromeFrame window, int x, int y)
    {
        var bar = Bounds(window);
        if (!bar.Contains(x, y))
        {
            return null;
        }

        for (var action = TitleBarAction.Close; action <= TitleBarAction.Tile; action++)
        {
            if (ShowButton(window, action) && Button(bar, action).Contains(x, y))
            {
                return action;
            }
        }

        return null;
    }

    public Rect ButtonBounds(in WindowChromeFrame window, TitleBarAction action) => Button(Bounds(window), action);

    public void Draw(Span<byte> pixels, int stride, in WindowChromeFrame window, int scale, in DamageRect damage) =>
        DrawWithHover(pixels, stride, window, scale, damage, null);

    public void DrawWithHover(Span<byte> pixels, int stride, in WindowChromeFrame window, int scale, in DamageRect damage,
        TitleBarAction? hovered)
    {
        var bar = Bounds(window);
        var clip = bar.ToDamage(scale).Intersect(damage);
        if (clip.IsEmpty)
        {
            return;
        }

        Chrome.BlendRoundedRect(pixels, stride, bar, 0, Background, scale, clip);
        DrawTitle(pixels, stride, bar, window, scale, clip);

        for (var action = TitleBarAction.Close; action <= TitleBarAction.Tile; action++)
        {
            if (ShowButton(window, action))
            {
                DrawButton(pixels, stride, Button(bar, action), action, window.Dock, hovered == action, scale, clip);
            }
        }
    }

    private static void DrawTitle(Span<byte> pixels, int stride, Rect bar, in WindowChromeFrame window,
        int scale, in DamageRect clip)
    {
        if (string.IsNullOrWhiteSpace(window.Title))
            return;

        // Mirror the end controls’ footprint on the left, so the title is centred in the window.
        var firstButtonX = Button(bar, window.CanDock ? TitleBarAction.Tile : TitleBarAction.Minimize).X;
        var inset = bar.X + bar.W - firstButtonX + TitleInset;
        var area = new Rect(bar.X + inset, bar.Y, Math.Max(0, bar.W - 2 * inset), bar.H);
        var titleClip = area.ToDamage(scale).Intersect(clip);
        if (titleClip.IsEmpty)
            return;

        var font = TitleFont.Value;
        var size = TitleEm * scale;
        var bitmapScale = Math.Max(1, size / BitmapFont.GlyphHeight);
        int Measure(string text) => font?.Measure(text, size).Width ?? BitmapFont.Measure(text, bitmapScale).Width;
        var title = TextRenderer.Fit(window.Title.Split('\n', 2)[0], area.W * scale, Measure);
        if (title.Length == 0)
            return;

        var x = area.X * scale + (area.W * scale - Measure(title)) / 2 - titleClip.X;
        var y = bar.Y * scale + bar.H * scale / 2 - titleClip.Y;
        var destination = pixels[(titleClip.Y * stride + titleClip.X * 4)..];
        if (font is not null)
        {
            font.DrawText(destination, titleClip.W, titleClip.H, stride, title, x,
                y - font.InkCenterOffset(title, size), Chrome.PanelText, size);
        }
        else
        {
            BitmapFont.DrawText(destination, titleClip.W, titleClip.H, stride, title, x,
                y - BitmapFont.GlyphHeight * bitmapScale / 2, Chrome.PanelText, bitmapScale);
        }
    }

    private static bool ShowButton(in WindowChromeFrame window, TitleBarAction action) =>
        action is TitleBarAction.Close or TitleBarAction.Minimize ||
        (action == TitleBarAction.Tile && window.CanDock);

    private void DrawButton(Span<byte> pixels, int stride, Rect button, TitleBarAction action, WindowDock dock,
        bool hovered, int scale, in DamageRect damage)
    {
        var x = button.X + button.W / 2;
        var y = button.Y + button.H / 2;
        var background = !hovered ? ButtonBackground : action == TitleBarAction.Close ? HoverCloseBackground : HoverButtonBackground;
        Chrome.BlendRoundedRect(pixels, stride, button, ButtonDiameter / 2, background, scale, damage);

        switch (action)
        {
            case TitleBarAction.Close:
                for (var dy = -3; dy < 3; dy++)
                {
                    Chrome.BlendRoundedRect(pixels, stride, new Rect(x + dy - 1, y + dy, 3, 1), 0, Chrome.PanelText, scale, damage);
                    Chrome.BlendRoundedRect(pixels, stride, new Rect(x - dy - 2, y + dy, 3, 1), 0, Chrome.PanelText, scale, damage);
                }
                break;

            case TitleBarAction.Minimize:
                Chrome.BlendRoundedRect(pixels, stride, new Rect(x - 4, y + 2, 8, 2), 0, Chrome.PanelText, scale, damage);
                break;

            case TitleBarAction.Tile:
                DrawTileIcon(pixels, stride, x, y, dock, background, scale, damage);
                break;
        }
    }

    public void DrawTileIcon(Span<byte> pixels, int stride, int x, int y, WindowDock dock, uint background,
        int scale, in DamageRect damage)
    {
        // Adapted from Google LLC’s Material Symbols “Splitscreen Landscape” (Apache-2.0).
        // Snap the outline and panes to logical pixels so the gaps stay crisp at 1×.
        var frame = new Rect(x - 9, y - 7, 18, 14);
        var interior = new Rect(frame.X + 1, frame.Y + 1, frame.W - 2, frame.H - 2);
        Chrome.BlendRoundedRect(pixels, stride, frame, 2, Chrome.PanelText, scale, damage);
        Chrome.BlendRoundedRect(pixels, stride, interior, 1, background, scale, damage);

        var left = new Rect(x - 6, y - 4, 5, 8);
        var right = left with { X = x + 1 };
        var pane = dock == WindowDock.None ? Chrome.PanelText : Chrome.PanelSecondaryText;
        Chrome.BlendRoundedRect(pixels, stride, left, 0, dock == WindowDock.Left ? ActiveTileColor : pane, scale, damage);
        Chrome.BlendRoundedRect(pixels, stride, right, 0, dock == WindowDock.Right ? ActiveTileColor : pane, scale, damage);
    }
}
