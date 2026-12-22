namespace Atomic.Desktop.Compositor;

internal enum TitleBarAction { Close, Maximize, Minimize, Tile }

internal readonly record struct WindowChromeFrame(Rect Content, string Title, bool HasTitleBar, bool CanDock, WindowDock Dock);

internal interface IWindowChromeModule
{
    Rect Bounds(in WindowChromeFrame window);
    TitleBarAction? Hit(in WindowChromeFrame window, int x, int y);
    void Draw(Span<byte> pixels, int stride, in WindowChromeFrame window, int scale, in DamageRect damage);
    void DrawTileIcon(Span<byte> pixels, int stride, int x, int y, WindowDock dock, uint background, int scale, in DamageRect damage);

    // Older live modules remain usable without hover support.
    Rect ButtonBounds(in WindowChromeFrame window, TitleBarAction action) => Bounds(window);
    void DrawWithHover(Span<byte> pixels, int stride, in WindowChromeFrame window, int scale, in DamageRect damage,
        TitleBarAction? hovered) => Draw(pixels, stride, window, scale, damage);
}

internal static class WindowChrome
{
    // The compositor reserves this height in the Wayland configure. A module
    // may change the controls and their hitboxes inside a live window layout.
    internal const int TitleBarHeight = 46;
    internal const int MinimumWidth = 118;
    internal static IWindowChromeModule BuiltIn { get; } = new WindowTitleBar();

    internal static Rect Bounds(SurfaceHandler surface) => surface.XdgRole?.Toplevel is { } toplevel
        ? Module(surface).Bounds(Frame(surface, toplevel)) : default;

    internal static TitleBarAction? Hit(SurfaceHandler surface, int x, int y) => surface.XdgRole?.Toplevel is { } toplevel
        ? Module(surface).Hit(Frame(surface, toplevel), x, y) : null;

    internal static Rect ButtonBounds(SurfaceHandler surface, TitleBarAction action) =>
        surface.XdgRole?.Toplevel is { } toplevel ? Module(surface).ButtonBounds(Frame(surface, toplevel), action) : default;

    internal static void Draw(SurfaceHandler surface, Span<byte> pixels, int stride, int scale, in DamageRect damage,
        TitleBarAction? hovered)
    {
        if (surface.XdgRole?.Toplevel is { } toplevel)
        {
            Module(surface).DrawWithHover(pixels, stride, Frame(surface, toplevel), scale, damage, hovered);
        }
    }

    private static IWindowChromeModule Module(SurfaceHandler surface) => surface.Scene.Shell?.WindowChromeModule ?? BuiltIn;

    private static WindowChromeFrame Frame(SurfaceHandler surface, XdgToplevelHandler toplevel)
    {
        var (x, y, width, height) = surface.Visible;
        return new WindowChromeFrame(new Rect(x, y, width, height), toplevel.Title, toplevel.HasTitleBar, toplevel.CanDock, toplevel.Dock);
    }
}
