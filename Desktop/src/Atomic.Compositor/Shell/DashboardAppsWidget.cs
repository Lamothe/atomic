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
        var (width, height, stride, scale, damage, _, _, state, _, _, _, _, _) = frame;
        var grid = state.Grid;
        var layout = grid.Layout;
        var panel = layout.Applications;
        DrawGlass(pixels, stride, scale, panel, damage);
        if (layout.AppSearchActive && damage.Intersects(layout.SearchBox.ToDamage(scale)))
        {
            DrawSearch(pixels, frame, grid.Query, layout);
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
                var row = menu.Row(index);
                DrawMenuRow(pixels, frame, row, item.Label, item.Activate is not null);
                if (item.Checked)
                {
                    PowerIcons.Draw(pixels, width, height, stride, PowerGlyph.Check,
                        row.X + row.W - 16, row.Y + row.H / 2, 0xFF7BB7FF, scale, 16);
                }
            }
        }
    }

    private static void DrawSearch(Span<byte> pixels, in DashboardWidgetFrame frame, string text, DashboardLayout layout)
    {
        var box = layout.SearchBox;
        var clear = layout.ClearSearchButton;
        var (width, height, stride, scale, damage, _, pointer, _, _, _, _, _, _) = frame;
        var radius = box.H / 2;
        Chrome.BlendRoundedRect(pixels, stride, box, radius, 0xFF57575E, scale, damage);
        Chrome.BlendRoundedRect(pixels, stride, new Rect(box.X + 1, box.Y + 1, box.W - 2, box.H - 2),
            radius - 1, Chrome.PanelControlBackground, scale, damage);

        const int em = 16;
        const int textInset = 40;
        var maximum = clear.X - box.X - textInset - 4;
        if (maximum > 0)
        {
            DrawMagnifier(pixels, frame, box.X + 20, box.Y + radius);
            if (ShellText.Measure(text, em).Width > maximum)
            {
                // Keep the most recently typed text visible.
                do { text = text[1..]; }
                while (text.Length > 0 && ShellText.Measure("…" + text, em).Width > maximum);
                text = ShellText.Fit("…" + text, em, maximum);
            }
            ShellText.DrawText(pixels, width, height, stride, text, (box.X + textInset) * scale,
                ShellText.InkCenteredY(text, em, box, scale), Text, em, scale);
        }

        if (pointer is { } mouse && clear.Contains(mouse.X, mouse.Y))
        {
            Chrome.BlendRoundedRect(pixels, stride, new Rect(clear.X + 5, clear.Y + 5, clear.W - 10, clear.H - 10),
                radius - 5, 0x19FFFFFF, scale, damage);
        }
        CenteredLabel(pixels, stride, scale, "×", clear, 22, Chrome.PanelSecondaryText);
    }

    private static void DrawMagnifier(Span<byte> pixels, in DashboardWidgetFrame frame, int x, int y)
    {
        var stride = frame.Stride;
        var scale = frame.Scale;
        var damage = frame.Damage;
        for (var offset = 2; offset <= 6; offset++)
        {
            Chrome.BlendRoundedRect(pixels, stride, new Rect(x + offset, y + offset, 2, 2), 0,
                Chrome.PanelSecondaryText, scale, damage);
        }
        Chrome.BlendRoundedRect(pixels, stride, new Rect(x - 8, y - 8, 14, 14), 7,
            Chrome.PanelSecondaryText, scale, damage);
        Chrome.BlendRoundedRect(pixels, stride, new Rect(x - 6, y - 6, 10, 10), 5,
            Chrome.PanelControlBackground, scale, damage);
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
        var (width, height, stride, scale, damage, _, pointer, state, _, _, _, _, _) = frame;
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
        var (width, height, stride, scale, damage, _, pointer, _, _, _, _, _, _) = frame;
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
