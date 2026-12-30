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
        var (width, height, stride, scale, damage, layout, _, state, _, _, _, _, _, _) = frame;
        var panel = layout.Applications;
        var grid = state.Grid;
        DrawGlass(pixels, stride, scale, panel, damage);
        if (damage.Intersects(layout.SearchBox.ToDamage(scale)))
        {
            DrawSearch(pixels, frame, grid.Query, state.SearchFocused);
        }
        var apps = grid.Catalog.Apps;
        if (!grid.HasRows)
        {
            Label(pixels, stride, scale, apps is null ? "Loading apps…" : grid.Query.Length > 0 ? "No matching apps" : "No apps found",
                panel.X + 18, layout.GridTop + 10, 15);
            return;
        }

        var first = state.FirstRow;
        foreach (var row in grid.VisibleRows(first))
        {
            if (grid.Heading(row, first) is { } heading && damage.Intersects(heading.Bounds.ToDamage(scale)))
            {
                DrawSectionHeading(pixels, frame, heading.Title, heading.Section is not null, heading.Bounds);
            }
            var rowApps = grid.AppsInRow(row);
            for (var column = 0; column < rowApps.Length; column++)
            {
                var tile = grid.Tile(row, column, first);
                if (damage.Intersects(tile.ToDamage(scale)))
                {
                    DrawAppTile(pixels, frame, rowApps[column], tile, grid.AppIndex(row, column) == state.SelectedIndex);
                }
            }
        }

        var track = new Rect(panel.X + panel.W - 9, layout.GridTop, 4, grid.ViewportHeight);
        DrawScrollBar(pixels, stride, scale, damage, track, grid.ViewportHeight,
            grid.ViewportHeight + grid.ScrollOffset(grid.MaximumFirstRow), grid.ScrollOffset(first));

        if (state.Menu is { } menu)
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

    private static void DrawSearch(Span<byte> pixels, in DashboardWidgetFrame frame, string query, bool focused)
    {
        var active = query.Length > 0;
        var box = frame.Layout.SearchField(focused || active);
        // GNOME-style pill: opaque light fill, fully rounded, magnifier at left.
        Chrome.BlendRoundedRect(pixels, frame.Stride, box, box.H / 2, 0xE8FFFFFFu, frame.Scale, frame.Damage);
        DrawMagnifier(pixels, frame, box);
        const int em = 16;
        var text = active ? query : "Search";
        var maximum = Math.Max(0, box.W - (active ? box.H : 0) - 52);
        if (active && ShellText.Measure(text, em).Width > maximum)
        {
            do { text = text[1..]; }
            while (text.Length > 0 && ShellText.Measure("…" + text, em).Width > maximum);
            text = "…" + text;
        }
        text = ShellText.Fit(text, em, maximum);
        ShellText.DrawText(pixels, frame.Width, frame.Height, frame.Stride, text, (box.X + 44) * frame.Scale,
            ShellText.InkCenteredY(text, em, box, frame.Scale), active ? 0xFF1E1E24u : 0xFF6E6E78u, em, frame.Scale);
        if (active)
        {
            CenteredLabel(pixels, frame.Stride, frame.Scale, "×", frame.Layout.ClearSearchButton(box), 22, 0xFF6E6E78u);
        }
    }

    private static void DrawMagnifier(Span<byte> pixels, in DashboardWidgetFrame frame, Rect box)
    {
        const uint ink = 0xB36E6E78;
        var cx = box.X + 22;
        var cy = box.Y + box.H / 2 - 2;
        const int r = 8;
        // Ring from four bands plus corner blocks; handle as a short diagonal.
        var bands = new[]
        {
            new Rect(cx - r, cy - r, 2 * r + 1, 2), new Rect(cx - r, cy + r - 1, 2 * r + 1, 2),
            new Rect(cx - r, cy - r + 2, 2, 2 * r - 3), new Rect(cx + r - 1, cy - r + 2, 2, 2 * r - 3),
            new Rect(cx + r - 3, cy + r - 2, 2, 2), new Rect(cx + r - 2, cy + r - 3, 2, 2),
            new Rect(cx + r - 1, cy + r - 1, 2, 2), new Rect(cx + r - 3, cy + r - 1, 2, 2),
        };
        foreach (var band in bands) Chrome.BlendRoundedRect(pixels, frame.Stride, band, 1, ink, frame.Scale, frame.Damage);
        foreach (var (dx, dy) in new[] { (5, 5), (7, 7), (9, 9) })
            Chrome.BlendRoundedRect(pixels, frame.Stride, new Rect(cx + dx, cy + dy, 3, 3), 1, ink, frame.Scale, frame.Damage);
    }

    private static void DrawSectionHeading(Span<byte> pixels, in DashboardWidgetFrame frame, string title, bool editable, Rect bounds)
    {
        const int em = 14;
        var titleWidth = Math.Max(0, bounds.W - (editable ? 56 : 20));
        var text = ShellText.Fit(title, em, titleWidth);
        var width = ShellText.Measure(text, em).Width;
        var lineStart = bounds.X + 18 + width;
        var lineEnd = bounds.X + bounds.W - (editable ? 34 : 6);
        var line = new Rect(lineStart, bounds.Y + bounds.H / 2, Math.Max(0, lineEnd - lineStart), 1);
        Chrome.BlendRoundedRect(pixels, frame.Stride, line, 0, 0x42FFFFFF, frame.Scale, frame.Damage);
        CenteredLabel(pixels, frame.Stride, frame.Scale, text, bounds with { X = bounds.X + 7, W = width }, em, Secondary);
        if (editable)
        {
            var button = DashboardAppGrid.HeadingMenuButton(bounds);
            Chrome.BlendRoundedRect(pixels, frame.Stride, button, 7, 0x12FFFFFF, frame.Scale, frame.Damage);
            for (var offset = -5; offset <= 5; offset += 5)
            {
                var dot = new Rect(button.X + button.W / 2 + offset - 1, button.Y + button.H / 2 - 1, 3, 3);
                Chrome.BlendRoundedRect(pixels, frame.Stride, dot, 1, 0xD4FFFFFF, frame.Scale, frame.Damage);
            }
        }
    }

    private static void DrawAppTile(Span<byte> pixels, in DashboardWidgetFrame frame, DashboardApp app, Rect tile, bool selected)
    {
        var (width, height, stride, scale, damage, _, pointer, state, _, _, _, _, _, _) = frame;
        var hover = pointer is { } mouse && tile.Contains(mouse.X, mouse.Y);
        if (hover || selected)
        {
            Chrome.BlendRoundedRect(pixels, stride, tile, 13, hover ? 0x12FFFFFFu : 0x25FFFFFFu, scale, damage);
        }

        var iconSize = Math.Min(47, tile.H - 44);
        var contentTop = tile.Y + Math.Max(0, (tile.H - iconSize - 49) / 2);
        var iconTop = contentTop + Math.Min(10, tile.H - iconSize - 39);
        var icon = new Rect(tile.X + (tile.W - iconSize) / 2, iconTop, iconSize, iconSize);
        if (app.IsKeyboard)
        {
            Chrome.BlendRoundedRect(pixels, stride, icon, 11, 0xB3344759, scale, damage);
            PowerIcons.Draw(pixels, width, height, stride, PowerGlyph.Keyboard,
                icon.X + icon.W / 2, icon.Y + icon.H / 2, Chrome.PanelText, scale, iconSize * 2 / 3);
        }
        else if (state.Icon(app.Icon, iconSize * scale) is { } art)
        {
            art.Draw(pixels, width, height, stride, icon.Scaled(scale));
        }
        else
        {
            Chrome.FillRoundedRect(pixels, width, height, stride, icon, 11, 0xFF344759, scale);
            CenteredLabel(pixels, stride, scale, char.ToUpperInvariant(app.Name[0]).ToString(), icon, 20, Accent);
        }
        DrawAppName(pixels, stride, scale, app.Name, new Rect(tile.X + 5, iconTop + iconSize + 4, tile.W - 10, 35));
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
