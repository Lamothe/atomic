namespace Atomic.Desktop.Compositor;

/// <summary>Display settings belong to the dashboard, independently of the audio controls.</summary>
internal sealed class DashboardDisplay
{
    private const int Inset = 12;
    private const int HeadingHeight = 20;
    private const int Gap = 6;
    internal const int HomeHeight = 2 * Inset + HeadingHeight + 2 * SettingsSelector.Height + Gap;

    internal DesktopScalePicker? Scale { get; set; }
    internal ResolutionPicker? Resolution { get; set; }
    private DisplayPicker? OpenPicker => Scale is { IsOpen: true } ? Scale : Resolution is { IsOpen: true } ? Resolution : null;
    internal int Height => HeightFor(tight: false);
    internal int HeightFor(bool tight) => OpenPicker?.Height ?? (Scale is null && Resolution is null ? 64 :
        tight ? SettingsSelector.Height + 16 :
        Scale is null || Resolution is null ? HomeHeight - SettingsSelector.Height - Gap : HomeHeight);

    internal bool Back()
    {
        if (OpenPicker is not { } picker) return false;
        picker.IsOpen = false;
        return true;
    }

    internal Rect ChoiceRow(Rect panel, bool scale, bool tight = false)
    {
        if (tight)
        {
            var width = panel.W - 2 * Inset;
            var split = Scale is not null && Resolution is not null;
            var first = (width - Gap) / 2;
            var x = !scale && split ? panel.X + Inset + first + Gap : panel.X + Inset;
            var available = split ? scale ? first : width - first - Gap : width;
            return new(x, panel.Y + 8, Math.Max(0, available), SettingsSelector.Height);
        }
        return new(panel.X + Inset,
            panel.Y + Inset + HeadingHeight + (!scale && Scale is not null ? SettingsSelector.Height + Gap : 0),
            Math.Max(0, panel.W - 2 * Inset), SettingsSelector.Height);
    }

    internal void Press(Rect panel, int x, int y, bool tight)
    {
        if (OpenPicker is { } picker)
        {
            picker.Press(panel, x, y);
        }
        else if (Scale is { } scale && ChoiceRow(panel, scale: true, tight).Contains(x, y))
        {
            scale.IsOpen = true;
        }
        else if (Resolution is { } resolution && ChoiceRow(panel, scale: false, tight).Contains(x, y))
        {
            resolution.IsOpen = true;
        }
    }

    internal void DrawControls(Span<byte> pixels, int stride, int scale, Rect panel, (int X, int Y)? pointer, bool tight)
    {
        var width = stride / 4;
        var height = pixels.Length / stride;
        var palette = SettingsPalette.Glass;
        if (OpenPicker is { } picker)
        {
            picker.Draw(pixels, width, height, stride, scale, panel, pointer, palette);
            return;
        }
        if (!tight)
        {
            ShellText.DrawText(pixels, width, height, stride, "Display", (panel.X + Inset) * scale,
                (panel.Y + Inset - 2) * scale, palette.Text, 16, scale);
        }
        if (Scale is { } zoom)
        {
            SettingsSelector.Draw(pixels, width, height, stride, scale, ChoiceRow(panel, scale: true, tight), pointer,
                "Desktop scale", zoom.Summary, palette);
        }
        if (Resolution is { } modes)
        {
            SettingsSelector.Draw(pixels, width, height, stride, scale, ChoiceRow(panel, scale: false, tight), pointer,
                "Resolution", modes.Summary, palette);
        }
        if (Scale is null && Resolution is null)
        {
            var text = ShellText.Fit("No display controls available", 13, Math.Max(0, panel.W - 2 * Inset));
            ShellText.DrawText(pixels, width, height, stride, text, (panel.X + Inset) * scale,
                (panel.Y + Inset + HeadingHeight) * scale, palette.Secondary, 13, scale);
        }
    }
}
