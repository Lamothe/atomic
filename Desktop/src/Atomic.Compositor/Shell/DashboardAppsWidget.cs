#if ATOMIC_DASHBOARD_WIDGETS
using Atomic.Desktop.Compositor;
using static Atomic.Desktop.DashboardWidgets.DashboardWidgetChrome;
namespace Atomic.Desktop.DashboardWidgets;
#else
using static Atomic.Desktop.Compositor.DashboardWidgetChrome;
namespace Atomic.Desktop.Compositor;
#endif

internal sealed partial class AppsWidget : IDashboardWidget, IDashboardInput
{
    private static void DrawAppName(Span<byte> pixels, int stride, int scale, string name, Rect box)
    {
        const int em = 14;
        var first = box with { H = 17 };
        if (ShellText.Measure(name, em).Width > box.W)
        {
            for (var split = name.LastIndexOf(' '); split > 0; split = name.LastIndexOf(' ', split - 1))
            {
                var prefix = name[..split];
                if (ShellText.Measure(prefix, em).Width <= box.W)
                {
                    CenteredLabel(pixels, stride, scale, prefix, first, em);
                    CenteredLabel(pixels, stride, scale, name[(split + 1)..], first with { Y = first.Y + 16 }, em);
                    return;
                }
            }
        }
        CenteredLabel(pixels, stride, scale, name, first, em);
    }

    public void Draw(Span<byte> pixels, in DashboardWidgetFrame frame)
    {
        var (width, height, stride, scale, damage, layout, pointer, _, _, _, _, _, _, _) = frame;
        var grid = layout.Applications;
        DrawGlass(pixels, stride, scale, grid, damage);
        var apps = frame.Apps.Items;
        if (apps is null || apps.Length == 0)
        {
            Label(pixels, stride, scale, apps is null ? "Loading apps…" : "No apps found",
                grid.X + 18, grid.Y + 18, 15);
            return;
        }

        var firstRow = Math.Clamp(frame.Apps.FirstRow, 0, layout.MaximumFirstRow(apps.Length));
        var first = firstRow * layout.Columns;
        var count = Math.Min(layout.PageSize, apps.Length - first);
        for (var index = 0; index < count; index++)
        {
            var tile = layout.Tile(index);
            if (!damage.Intersects(tile.ToDamage(scale)))
            {
                continue;
            }
            var app = apps[first + index];
            var hover = pointer is { } mouse && tile.Contains(mouse.X, mouse.Y);
            if (hover || first + index == frame.Apps.SelectedIndex)
            {
                Chrome.BlendRoundedRect(pixels, stride, tile, 13, hover ? 0x12FFFFFFu : 0x25FFFFFFu, scale, damage);
            }

            const int iconSize = 47;
            var contentTop = tile.Y + (tile.H - 96) / 2;
            var icon = new Rect(tile.X + (tile.W - iconSize) / 2, contentTop + 10, iconSize, iconSize);
            if (frame.Apps.Icon(app.Icon, iconSize * scale) is { } art)
            {
                art.Draw(pixels, width, height, stride, icon.Scaled(scale));
            }
            else
            {
                Chrome.FillRoundedRect(pixels, width, height, stride, icon, 11, 0xFF344759, scale);
                CenteredLabel(pixels, stride, scale, char.ToUpperInvariant(app.Name[0]).ToString(), icon, 20, Accent);
            }
            DrawAppName(pixels, stride, scale, app.Name, new Rect(tile.X + 5, contentTop + 61, tile.W - 10, 35));
        }

        var track = new Rect(grid.X + grid.W - 9, grid.Y + 8, 4, grid.H - 16);
        DrawScrollBar(pixels, stride, scale, damage, track, layout.Rows, layout.MaximumFirstRow(apps.Length) + layout.Rows, firstRow);

        if (frame.Apps.Menu is { } menu)
        {
            var box = menu.Bounds;
            Chrome.FillRoundedRect(pixels, width, height, stride, box, 10, 0xFF67707D, scale);
            Chrome.FillRoundedRect(pixels, width, height, stride, new Rect(box.X + 1, box.Y + 1, box.W - 2, box.H - 2), 9,
                0xFF272B32, scale);
            for (var index = 0; index < menu.Items.Count; index++)
            {
                var item = menu.Items[index];
                DrawMenuRow(pixels, frame, menu.Row(index), item.Label, item.Activate is not null);
            }
        }
    }

    private static void DrawMenuRow(Span<byte> pixels, in DashboardWidgetFrame frame, Rect row, string label, bool enabled)
    {
        var (width, height, stride, scale, damage, _, pointer, _, _, _, _, _, _, _) = frame;
        if (enabled && pointer is { } mouse && row.Contains(mouse.X, mouse.Y))
        {
            Chrome.BlendRoundedRect(pixels, stride, new Rect(row.X + 2, row.Y + 2, row.W - 4, row.H - 4),
                8, 0x25FFFFFFu, scale, damage);
        }
        var text = ShellText.Fit(label, 15, row.W - 28);
        ShellText.DrawText(pixels, width, height, stride, text, (row.X + 14) * scale,
            ShellText.InkCenteredY(text, 15, row, scale), enabled ? Text : Secondary, 15, scale);
    }
}
