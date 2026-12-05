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

    internal static int HitReload(Rect panel, int x, int y, int count)
    {
        for (var index = 0; index < count; index++)
        {
            if (ReloadButton(panel, index).Contains(x, y))
            {
                return index;
            }
        }
        return -1;
    }

    internal static void Draw(Span<byte> pixels, int width, int height, int stride, int scale, Rect panel,
        (int X, int Y)? pointer, TaskbarModuleControls modules, SettingsPalette palette, int pressedReload, int completedReload)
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

        for (var index = 0; index < modules.Choices.Count; index++)
        {
            var choice = modules.Choices[index];
            var status = choice.ReadStatus();
            var row = ModuleRow(panel, index);
            var reload = ReloadButton(panel, index);
            var hovered = pointer is { } position && reload.Contains(position.X, position.Y);
            SettingsPalette.Fill(pixels, width, height, stride, row, 8, palette.Control, scale);
            var pressed = pressedReload == index && hovered;
            var completed = completedReload == index && status.Result is not null;
            var label = "Reload";
            if (pressed)
            {
                DrawButtonFace(pixels, width, height, stride, scale, reload, 0xFF203C64, 0xFFDBEBFF);
            }
            else if (completed)
            {
                var succeeded = status.Result is "New build loaded" or "Same build reloaded";
                label = succeeded ? "Reloaded" : "Retry";
                DrawButtonFace(pixels, width, height, stride, scale, reload,
                    succeeded ? 0xFF28543F : 0xFF633C33, succeeded ? 0xFF8CD7A9 : 0xFFFFB3A4);
            }
            else if (hovered)
            {
                DrawButtonFace(pixels, width, height, stride, scale, reload, 0xFF365982, 0xFF9AC4F1);
            }
            else
            {
                SettingsPalette.Fill(pixels, width, height, stride, reload, 7, palette.Button, scale);
            }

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
            DrawText(pixels, width, height, stride, scale, label,
                reload.X + Math.Max(0, (reload.W - ShellText.Measure(label, Em).Width) / 2), reload.Y + reload.H / 2,
                reload.W, palette.Text);
        }
    }

    private static void DrawButtonFace(Span<byte> pixels, int width, int height, int stride, int scale,
        Rect button, uint fill, uint outline)
    {
        SettingsPalette.Fill(pixels, width, height, stride, button, 7, outline, scale);
        var inset = new Rect(button.X + 1, button.Y + 1, button.W - 2, button.H - 2);
        SettingsPalette.Fill(pixels, width, height, stride, inset, 6, fill, scale);
    }

    private static void DrawText(Span<byte> pixels, int width, int height, int stride, int scale, string text,
        int x, int centerY, int available, uint color)
    {
        var fitted = ShellText.Fit(text, Em, Math.Max(0, available));
        ShellText.DrawText(pixels, width, height, stride, fitted, x * scale,
            (centerY - ShellText.LineHeight(Em) / 2) * scale, color, Em, scale);
    }
}
