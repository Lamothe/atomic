namespace Atomic.Desktop.Compositor;

internal static class DashboardPower
{
    internal const int Height = 36;

    private static readonly (string Label, PowerGlyph Glyph, Action<ISystemActions> Invoke)[] Actions =
    [
        ("Log Out", PowerGlyph.LogOut, actions => actions.LogOut()),
        ("Restart", PowerGlyph.Restart, actions => actions.Restart()),
        ("Shut Down", PowerGlyph.ShutDown, actions => actions.ShutDown()),
    ];

    internal static Rect Button(DashboardLayout layout, int height, int index)
    {
        const int gap = 8;
        var right = layout.Audio.X + layout.Audio.W;
        var width = Math.Max(0, Math.Min(350, layout.Audio.W) - gap * (Actions.Length - 1)) / Actions.Length;
        var bottom = layout.Compact ? height - Shell.BarHeight - 12 : layout.Applications.Y + layout.Applications.H;
        return new Rect(right - (width + gap) * (Actions.Length - index) + gap, bottom - Height, width, Height);
    }

    internal static int Hit(DashboardLayout layout, int height, (int X, int Y) point)
    {
        for (var index = 0; index < Actions.Length; index++)
        {
            if (Button(layout, height, index).Contains(point.X, point.Y)) { return index; }
        }
        return -1;
    }

    internal static void Invoke(ISystemActions actions, int index) => Actions[index].Invoke(actions);

    internal static void Draw(Span<byte> pixels, int stride, int scale, DashboardLayout layout, int height,
        in DamageRect damage, (int X, int Y)? pointer, ISystemActions? system = null)
    {
        const int em = 13;
        for (var index = 0; index < Actions.Length; index++)
        {
            var button = Button(layout, height, index);
            if (!damage.Intersects(button.ToDamage(scale))) { continue; }
            DashboardWidgetChrome.DrawGlass(pixels, stride, scale, button, damage, radius: 10);
            if (pointer is { } point && button.Contains(point.X, point.Y))
            {
                Chrome.BlendRoundedRect(pixels, stride, button, 10, 0x20FFFFFF, scale, damage);
            }
            var (label, glyph, _) = Actions[index];
            if (index == 0 && system is not null)
                (label, glyph) = (system.SessionExitLabel, system.SessionExitGlyph);
            var textWidth = ShellText.Measure(label, em).Width;
            if (index == 0 && system?.ReloadsDesktop == true && button.W < textWidth + 32 && button.W >= 82)
            {
                const int compactEm = 11;
                PowerIcons.Draw(pixels, stride / 4, pixels.Length / stride, stride, glyph,
                    button.X + 16, button.Y + button.H / 2, DashboardWidgetChrome.Text, scale, 16);
                ShellText.DrawText(pixels, stride / 4, pixels.Length / stride, stride, "Reload",
                    (button.X + 29) * scale, (button.Y + 4) * scale, DashboardWidgetChrome.Text, compactEm, scale);
                ShellText.DrawText(pixels, stride / 4, pixels.Length / stride, stride, "Desktop",
                    (button.X + 29) * scale, (button.Y + 17) * scale, DashboardWidgetChrome.Text, compactEm, scale);
                continue;
            }
            if (button.W < textWidth + 32)
            {
                PowerIcons.Draw(pixels, stride / 4, pixels.Length / stride, stride, glyph,
                    button.X + button.W / 2, button.Y + button.H / 2, DashboardWidgetChrome.Text, scale, 16);
                continue;
            }
            var x = button.X + (button.W - textWidth - 23) / 2;
            PowerIcons.Draw(pixels, stride / 4, pixels.Length / stride, stride, glyph,
                x + 8, button.Y + button.H / 2, DashboardWidgetChrome.Text, scale, 16);
            ShellText.DrawText(pixels, stride / 4, pixels.Length / stride, stride, label,
                (x + 23) * scale, ShellText.InkCenteredY(label, em, button, scale), DashboardWidgetChrome.Text, em, scale);
        }
    }
}
