#if ATOMIC_DASHBOARD_WIDGETS
using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.DashboardWidgets;
#elif ATOMIC_TASKBAR
using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.Taskbar;
#else
namespace Atomic.Desktop.Compositor;
#endif

internal static class ModulePicker
{
    private const int Pad = 16;
    private const int Em = 13;
    private const int RowStep = 35;

    internal static Rect Back(Rect panel) => new(panel.X + Pad, panel.Y + 4, Math.Max(0, panel.W - 2 * Pad), 30);
    internal static int Height(int modules) => 44 + RowStep * modules;

    private static Rect ModuleRow(Rect panel, int index) =>
        new(panel.X + Pad, panel.Y + 37 + RowStep * index, Math.Max(0, panel.W - 2 * Pad), 32);

    internal static Rect ReloadButton(Rect panel, int index = 0)
    {
        var row = ModuleRow(panel, index);
        var width = Math.Min(68, row.W / 2);
        return new Rect(row.X + row.W - width - 4, row.Y + 4, width, 24);
    }

    internal static void Draw(Span<byte> pixels, int width, int height, int stride, int scale, Rect panel,
        (int X, int Y)? pointer, TaskbarModuleControls modules, SettingsPalette palette)
    {
        var back = Back(panel);
        if (pointer is { } point && back.Contains(point.X, point.Y))
        {
            SettingsPalette.Fill(pixels, width, height, stride, back, 8, palette.Hover, scale);
        }
        PowerIcons.Draw(pixels, width, height, stride, PowerGlyph.ChevronLeft, back.X + 12, back.Y + 15,
            palette.Text, scale, 16);
        DrawText(pixels, width, height, stride, scale, "Modules", back.X + 26, back.Y + 15,
            back.W - 26, palette.Text);

        var reloadLabelWidth = ShellText.Measure("Reload", Em).Width;
        for (var index = 0; index < modules.Choices.Count; index++)
        {
            var choice = modules.Choices[index];
            var status = choice.ReadStatus();
            var row = ModuleRow(panel, index);
            var reload = ReloadButton(panel, index);
            var hovered = pointer is { } position && reload.Contains(position.X, position.Y);
            SettingsPalette.Fill(pixels, width, height, stride, row, 8, palette.Control, scale);
            SettingsPalette.Fill(pixels, width, height, stride, reload, 7, hovered ? palette.Hover : palette.Button, scale);

            var textWidth = reload.X - row.X - 14;
            DrawText(pixels, width, height, stride, scale, choice.Label, row.X + 8, row.Y + 9, textWidth, palette.Text);
            var detail = status.Result switch
            {
                "New build loaded" => $"{status.Build} · Loaded",
                "Same build reloaded" => $"{status.Build} · Reloaded",
                "Reload failed · active build kept" => $"Reload failed · {status.Build}",
                _ => status.Result ?? status.Build,
            };
            DrawText(pixels, width, height, stride, scale, detail, row.X + 8, row.Y + 23,
                textWidth, palette.Secondary);
            DrawText(pixels, width, height, stride, scale, "Reload",
                reload.X + Math.Max(0, (reload.W - reloadLabelWidth) / 2), reload.Y + reload.H / 2,
                reload.W, palette.Text);
        }
    }

    private static void DrawText(Span<byte> pixels, int width, int height, int stride, int scale, string text,
        int x, int centerY, int available, uint color)
    {
        var fitted = ShellText.Fit(text, Em, Math.Max(0, available));
        ShellText.DrawText(pixels, width, height, stride, fitted, x * scale,
            (centerY - ShellText.LineHeight(Em) / 2) * scale, color, Em, scale);
    }
}
