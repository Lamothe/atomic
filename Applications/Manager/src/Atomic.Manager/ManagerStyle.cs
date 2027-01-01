using Gtk;

namespace Atomic.Manager;

internal static class ManagerStyle
{
    private static readonly HashSet<Gdk.Display> StyledDisplays = [];

    // Match the charcoal surfaces used by ATOMIC Browser and Terminal while
    // keeping libadwaita's native controls, semantic colours and focus states.
    private const string AtomicDark = """
        window, popover {
            --window-bg-color: #151515;
            --window-fg-color: #ededed;
            --view-bg-color: #111111;
            --headerbar-bg-color: #121212;
            --headerbar-backdrop-color: #121212;
            --sidebar-bg-color: #1e1e1e;
            --sidebar-backdrop-color: #1e1e1e;
            --card-bg-color: #252525;
            --dialog-bg-color: #252525;
            --popover-bg-color: #252525;
        }
        .manager-actions { background-color: var(--sidebar-bg-color); }
        """;

    public static void Install(Gdk.Display display)
    {
        if (!StyledDisplays.Add(display)) return;
        var style = CssProvider.New();
        style.LoadFromString("""
            .manager-sidebar { background: var(--sidebar-bg-color); color: var(--sidebar-fg-color); }
            .manager-computer-list { background: transparent; padding: 6px; }
            .manager-computer-list row { border-radius: 10px; margin: 2px; }
            .manager-identity { min-height: 50px; padding: 2px 6px; }
            .manager-sidebar-controls, .manager-actions { padding: 10px 12px; }
            .manager-details { padding: 18px; }
            .manager-banner { padding: 14px 16px; border-radius: 14px; background: var(--card-bg-color); }
            .manager-banner.success { background: linear-gradient(105deg, alpha(var(--success-color), .16), alpha(var(--success-color), .045)), var(--card-bg-color); }
            .manager-banner.warning { background: linear-gradient(105deg, alpha(var(--warning-color), .16), alpha(var(--warning-color), .045)), var(--card-bg-color); }
            .manager-banner.error { background: linear-gradient(105deg, alpha(var(--error-color), .14), alpha(var(--error-color), .04)), var(--card-bg-color); }
            .manager-graph { border-radius: 12px; padding: 9px 10px; background: var(--card-bg-color); box-shadow: 0 0 0 1px alpha(currentColor, .08); }
            .manager-installed-list { background: var(--card-bg-color); border-radius: 12px; }
            .manager-installed-list row { min-height: 42px; padding: 5px 10px; border-bottom: 1px solid alpha(currentColor, .08); }
            .manager-installed-list row:last-child { border-bottom: 0; }
            .manager-graph.cpu drawingarea { color: var(--accent-color); }
            .manager-graph.gpu drawingarea { color: #9141ac; }
            .manager-graph.memory drawingarea { color: var(--success-color); }
            .manager-graph.disk drawingarea { color: #087e9e; }
            .manager-graph.disk.warning drawingarea { color: var(--warning-color); }
            """);
        const uint applicationPriority = 600;
        StyleContext.AddProviderForDisplay(display, style, applicationPriority);

        var darkPalette = CssProvider.New();
        darkPalette.LoadFromString(AtomicDark);
        var theme = Adw.StyleManager.GetForDisplay(display);
        var paletteApplied = false;
        void SyncPalette()
        {
            var useAtomicDark = theme.Dark && !theme.HighContrast;
            if (useAtomicDark == paletteApplied) return;
            if (useAtomicDark) StyleContext.AddProviderForDisplay(display, darkPalette, applicationPriority);
            else StyleContext.RemoveProviderForDisplay(display, darkPalette);
            paletteApplied = useAtomicDark;
        }
        theme.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() is "dark" or "high-contrast") SyncPalette();
        };
        SyncPalette();
    }
}
