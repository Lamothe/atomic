#if ATOMIC_DASHBOARD_WIDGETS
using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.DashboardWidgets;
#elif ATOMIC_TASKBAR
using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.Taskbar;
#else
namespace Atomic.Desktop.Compositor;
#endif

/// <summary>The summary row for a Quick Settings picker.</summary>
internal static class SettingsSelector
{
    internal const int Height = 42;

    internal static void Draw(Span<byte> pixels, int width, int height, int stride, int scale,
        Rect row, (int X, int Y)? pointer, string title, string subtitle, SettingsPalette palette)
    {
        var hovered = pointer is { } point && row.Contains(point.X, point.Y);
        SettingsPalette.Fill(pixels, width, height, stride, row, 10,
            hovered ? palette.Hover : palette.Control, scale);
        DrawText(pixels, width, height, stride, scale, row, title, 12, palette.Text);
        DrawText(pixels, width, height, stride, scale, row, subtitle, 29, palette.Secondary);
        PowerIcons.Draw(pixels, width, height, stride, PowerGlyph.ChevronRight,
            row.X + row.W - 16, row.Y + row.H / 2, palette.Secondary, scale, 16);
    }

    private static void DrawText(Span<byte> pixels, int width, int height, int stride, int scale, Rect row,
        string text, int centerOffset, uint colour)
    {
        const int em = 13;
        var fitted = ShellText.Fit(text, em, Math.Max(0, row.W - 42));
        ShellText.DrawText(pixels, width, height, stride, fitted, (row.X + 12) * scale,
            (row.Y + centerOffset - ShellText.LineHeight(em) / 2) * scale, colour, em, scale);
    }
}
