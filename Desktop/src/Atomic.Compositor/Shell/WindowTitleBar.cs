#if ATOMIC_WINDOW_CHROME
using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.WindowChromeModule;
#else
namespace Atomic.Desktop.Compositor;
#endif

internal sealed class WindowTitleBar : IWindowChromeModule
{
    private const int ButtonWidth = 28;
    private const int ButtonMargin = 3;
    internal const uint ActiveTileColor = 0xFF8CBDFF;

    public Rect Bounds(in WindowChromeFrame window) => window.HasTitleBar
        ? new Rect(window.Content.X, window.Content.Y - WindowChrome.TitleBarHeight,
            window.Content.W, WindowChrome.TitleBarHeight)
        : default;

    internal static Rect Button(Rect bar, TitleBarAction action) => new(
        bar.X + bar.W - (ButtonSlot(action) * ButtonWidth) - ButtonMargin,
        bar.Y + ButtonMargin, ButtonWidth, WindowChrome.TitleBarHeight - (2 * ButtonMargin));

    private static int ButtonSlot(TitleBarAction action) => action switch
    {
        TitleBarAction.Close => 1,
        TitleBarAction.Minimize => 2,
        TitleBarAction.Tile => 3,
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

    public void Draw(Span<byte> pixels, int stride, in WindowChromeFrame window, int scale, in DamageRect damage)
    {
        var bar = Bounds(window);
        var clip = bar.ToDamage(scale).Intersect(damage);
        if (clip.IsEmpty)
        {
            return;
        }

        Chrome.BlendRoundedRect(pixels, stride, bar, 0, Chrome.PanelBackground, scale, clip);
        var controlsWidth = window.CanDock ? (3 * ButtonWidth) + (2 * ButtonMargin) : 2 * ButtonWidth + 2 * ButtonMargin;
        var titleArea = new Rect(bar.X + 12, bar.Y, bar.W - controlsWidth - 24, bar.H);
        var titleClip = titleArea.ToDamage(scale).Intersect(clip);
        if (!titleClip.IsEmpty)
        {
            var title = ShellText.Fit(window.Title.Split('\n', 2)[0], ShellText.BarEm, titleArea.W);
            var titleY = ShellText.InkCenteredY(title, ShellText.BarEm, bar, scale);
            ShellText.DrawText(pixels[(titleClip.Y * stride + titleClip.X * 4)..], titleClip.W, titleClip.H, stride, title,
                titleArea.X * scale - titleClip.X, titleY - titleClip.Y, Chrome.PanelText, ShellText.BarEm, scale);
        }

        for (var action = TitleBarAction.Close; action <= TitleBarAction.Tile; action++)
        {
            if (ShowButton(window, action))
            {
                DrawButton(pixels, stride, Button(bar, action), action, window.Dock, scale, clip);
            }
        }
    }

    private static bool ShowButton(in WindowChromeFrame window, TitleBarAction action) =>
        action is TitleBarAction.Close or TitleBarAction.Minimize ||
        (action == TitleBarAction.Tile && window.CanDock);

    private void DrawButton(Span<byte> pixels, int stride, Rect button, TitleBarAction action, WindowDock dock,
        int scale, in DamageRect damage)
    {
        var x = button.X + button.W / 2;
        var y = button.Y + button.H / 2;
        switch (action)
        {
            case TitleBarAction.Close:
                for (var offset = -4; offset <= 4; offset++)
                {
                    Chrome.BlendRoundedRect(pixels, stride, new Rect(x + offset, y + offset, 1, 1), 0, Chrome.PanelText, scale, damage);
                    Chrome.BlendRoundedRect(pixels, stride, new Rect(x + offset, y - offset, 1, 1), 0, Chrome.PanelText, scale, damage);
                }
                break;

            case TitleBarAction.Minimize:
                Chrome.BlendRoundedRect(pixels, stride, new Rect(x - 5, y + 3, 10, 1), 0, Chrome.PanelText, scale, damage);
                break;

            case TitleBarAction.Tile:
                Chrome.BlendRoundedRect(pixels, stride, button, 4, Chrome.PanelControlBackground, scale, damage);
                DrawTileIcon(pixels, stride, x, y, dock, Chrome.PanelControlBackground, scale, damage);
                break;
        }
    }

    public void DrawTileIcon(Span<byte> pixels, int stride, int x, int y, WindowDock dock, uint background,
        int scale, in DamageRect damage)
    {
        var frame = new Rect(x - 8, y - 7, 17, 14);
        Chrome.BlendRoundedRect(pixels, stride, frame, 1, Chrome.PanelText, scale, damage);
        var left = new Rect(x - 7, y - 6, 7, 12);
        var right = left with { X = x + 1 };
        Chrome.BlendRoundedRect(pixels, stride, left, 0, dock == WindowDock.Left ? ActiveTileColor : background, scale, damage);
        Chrome.BlendRoundedRect(pixels, stride, right, 0, dock == WindowDock.Right ? ActiveTileColor : background, scale, damage);
    }
}
