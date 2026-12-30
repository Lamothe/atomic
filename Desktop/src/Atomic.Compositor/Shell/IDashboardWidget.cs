namespace Atomic.Desktop.Compositor;

/// <summary>Shared paint inputs. The dashboard owns user state independently of a widget's loaded code.</summary>
internal readonly record struct DashboardWidgetFrame(
    int Width, int Height, int Stride, int Scale, DamageRect Damage, DashboardLayout Layout, (int X, int Y)? Pointer,
    DashboardAppsFrame Apps, WeatherView Weather, DashboardCalendar Calendar,
    ISettingsPanel Settings, Rect AudioPanel, DashboardDisplay Display, Rect DisplayPanel);

internal readonly record struct DashboardAppsFrame(
    DashboardAppGrid Grid, int FirstRow, int SelectedIndex, DashboardAppMenu? Menu, Func<string, int, IconImage?> Icon,
    bool SearchFocused);

internal sealed record DashboardMenuItem(string Label, Action? Activate);

internal sealed record DashboardAppMenu(Rect Bounds, IReadOnlyList<DashboardMenuItem> Items)
{
    internal Rect Row(int index)
    {
        var height = Bounds.H / Items.Count;
        return new Rect(Bounds.X, Bounds.Y + index * height, Bounds.W, height);
    }

    internal int Hit(int x, int y) => Bounds.Contains(x, y) ? (y - Bounds.Y) * Items.Count / Bounds.H : -1;
}

internal enum DashboardPressRoute { Dashboard, Settings, Taskbar }

internal readonly record struct DashboardInputContext(
    Shell Shell, DashboardLayout Layout, Action Close, Action<string> AddPin, Action<DashboardApp> LaunchApp);

internal interface IDashboardInput
{
    DashboardPressRoute Press(DashboardInputContext input, int x, int y, int height, int button, Func<bool> overTaskbar);
    void Key(DashboardInputContext input, ushort key, bool shiftDown, bool textAllowed = true);
}

internal interface IDashboardWidget
{
    void Draw(Span<byte> pixels, in DashboardWidgetFrame frame);
}

internal interface IDashboardAudioWidget : IDashboardWidget
{
    ISettingsPanel CreateSettings(ISystemActions actions, IVolumeControl volume);
}
