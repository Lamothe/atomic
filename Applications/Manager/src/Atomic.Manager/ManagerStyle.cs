using Gtk;

namespace Atomic.Manager;

internal static class ManagerStyle
{
    private static readonly HashSet<Gdk.Display> StyledDisplays = [];

    public static void Install(Gdk.Display display)
    {
        if (!StyledDisplays.Add(display)) return;
        var style = CssProvider.New();
        style.LoadFromString("""
            .manager-sidebar { background: var(--sidebar-bg-color); color: var(--sidebar-fg-color); }
            .manager-computer-list { background: transparent; padding: 6px; }
            .manager-computer-list row { border-radius: 10px; margin: 2px; }
            .manager-identity { min-height: 50px; padding: 2px 6px; }
            .manager-sidebar-footer, .manager-actions { padding: 10px 12px; }
            .manager-sidebar-footer { border-top: 1px solid alpha(currentColor, .10); }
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
        StyleContext.AddProviderForDisplay(display, style, 600);
    }
}
