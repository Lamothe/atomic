using System.Globalization;
using System.Text;

#if ATOMIC_TASKBAR
using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.Taskbar;
#else
namespace Atomic.Desktop.Compositor;
#endif

/// <summary>
/// Floating taskbar with pinned launchers, unpinned windows and a clock.
/// Layout is shared by drawing and input and uses logical pixels.
/// </summary>
internal static class Bar
{
    /// <summary>Distance from the screen edge to the first drawn content.</summary>
    internal const int EdgePad = 8;

    private const int BottomGap = 10;
    private const int SideGap = 12;
    private const int CornerRadius = 16;
    private const int WeatherIconGap = 6;
    private const int BatteryIconSize = 16;
    private const int BatteryIconGap = 5;
    private const char BatterySeparator = '\t';

    private const int MaxLabelWidth = 196;
    internal const int Pad = 5;

    /// <summary>
    /// Gap between pinned buttons and around their group. The icon sits
    /// inset in its cell as well, so the real spacing between neighbouring
    /// icon bitmaps is this gap plus both paddings.
    /// </summary>
    internal const int PinGap = 8;

    /// <summary>The icon's breathing room inside its cell.</summary>
    internal const int IconPad = 6;
    private const int HoverGrowth = 6;

    private const uint BarBackground = 0xFF16171E;
    private const uint BarHairline = 0xFF2A2C36;
    private const uint ClockHoverColour = 0xFF33363F;
    private const uint TaskBackground = 0xFF22242E;
    private const uint TaskFocusedBackground = 0xFF33363F;
    private const uint TaskPressedBackground = 0xFF3D404B;
    private const uint TextColour = 0xFFE8E8EC;

    private static readonly IconImage MutedIconShade = new([0x70000000u], 1, 1);

    /// <summary>The window label shared with the window switcher.</summary>
    internal static string LabelFor(string title, string appId)
    {
        var label = string.IsNullOrWhiteSpace(title)
            ? (string.IsNullOrWhiteSpace(appId) ? "Window" : appId.Trim())
            : title.Trim();

        if (ShellText.Measure(label, ShellText.BarEm).Width <= MaxLabelWidth)
        {
            return label;
        }

        var builder = new StringBuilder(label.Length);
        foreach (var character in label)
        {
            var candidate = builder.ToString() + character + "…";
            if (ShellText.Measure(candidate, ShellText.BarEm).Width > MaxLabelWidth)
            {
                break;
            }

            builder.Append(character);
        }

        return builder.Length == 0 ? "…" : $"{builder}…";
    }

    /// <summary>The clock, GNOME style: month, day, then the time.</summary>
    internal static string ClockString()
    {
        var clock = FormatClock(DateTime.Now);
        return GetBatteryStatus() is { } battery
            ? $"{clock}{BatterySeparator}{battery.Percentage}{(battery.Charging ? "+" : "")}"
            : clock;
    }

    // The clock string also drives scanout invalidation when the battery changes.
    private static (string Face, BatteryStatus? Battery) SplitClock(string clock)
    {
        var separator = clock.IndexOf(BatterySeparator);
        if (separator < 0)
        {
            return (clock, null);
        }

        var level = clock.AsSpan(separator + 1);
        var charging = level.EndsWith("+", StringComparison.Ordinal);
        if (charging)
        {
            level = level[..^1];
        }
        return int.TryParse(level, NumberStyles.None, CultureInfo.InvariantCulture, out var percentage)
            && percentage is >= 0 and <= 100
                ? (clock[..separator], new BatteryStatus(percentage, charging))
                : (clock, null);
    }

    internal static (Rect Anchor, string Name)? BatteryHover(Rect clock, string status) =>
        SplitClock(status).Battery is { } battery
            ? (clock with { W = Math.Min(clock.W, Pad + BatteryIconSize + BatteryIconGap) }, $"{battery.Percentage}%")
            : null;

    private static readonly object BatteryGate = new();
    private static long _nextBatteryRead;
    private static BatteryStatus? _batteryStatus;

    private static BatteryStatus? GetBatteryStatus()
    {
        lock (BatteryGate)
        {
            var now = Environment.TickCount64;
            if (now < _nextBatteryRead)
            {
                return _batteryStatus;
            }

            _nextBatteryRead = now + 15_000;
            _batteryStatus = null;
            try
            {
                foreach (var supply in Directory.EnumerateDirectories("/sys/class/power_supply", "BAT*"))
                {
                    if (!int.TryParse(File.ReadAllText(Path.Combine(supply, "capacity")), out var percentage)
                        || percentage is < 0 or > 100)
                    {
                        continue;
                    }

                    var charging = File.ReadAllText(Path.Combine(supply, "status")).Trim() == "Charging";
                    _batteryStatus = new BatteryStatus(percentage, charging);
                    break;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A battery can disappear while the power-supply directory is being read.
            }

            return _batteryStatus;
        }
    }

    private readonly record struct BatteryStatus(int Percentage, bool Charging);

    /// <summary>The clock's face, split out so tests can pin it.</summary>
    internal static string FormatClock(DateTime moment) =>
        moment.ToString("MMM d H:mm", CultureInfo.InvariantCulture);

    internal static string FormatFullDate(DateTime moment) =>
        moment.ToString("dddd, d MMMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>The square side of an icon box: the inner bar height.</summary>
    internal static int IconBoxSize => Shell.BarHeight - BottomGap - 12;

    /// <summary>The square side of an icon: its cell minus the padding.</summary>
    internal static int IconSize => IconBoxSize - (IconPad * 2);

    /// <summary>Where the icon bitmap sits in its cell: inset by the padding on all sides.</summary>
    internal static Rect IconRect(Rect box) => new(box.X + IconPad, box.Y + IconPad, box.W - 2 * IconPad, box.H - 2 * IconPad);

    private static Rect ZoomedIconRect(Rect resting, int scale, double zoom)
    {
        var growth = (int)Math.Round(HoverGrowth * scale * zoom);
        return new Rect(resting.X - growth / 2, resting.Y - growth / 2, resting.W + growth, resting.H + growth);
    }

    /// <summary>Packs launchers, unpinned windows and the clock into a centred dock.</summary>
    internal static BarLayout ComputeLayout(int width, int height, string clock, IReadOnlyList<BarTask> tasks, IReadOnlyList<PinnedLauncher>? pinned = null, WeatherTile? weather = null, bool showVolume = false)
    {
        var inset = Math.Min(SideGap, width / 8);
        var maxWidth = width - (2 * inset);
        var padding = Math.Min(EdgePad, maxWidth / 4);
        var (face, battery) = SplitClock(clock);
        var batterySpace = battery.HasValue ? BatteryIconSize + BatteryIconGap : 0;
        var clockWidth = Math.Min(maxWidth - (2 * padding),
            ShellText.Measure(face, ShellText.BarEm).Width + batterySpace + (2 * Pad));
        var buttonWidth = IconBoxSize + PinGap;
        var available = maxWidth - (2 * padding) - clockWidth;
        const int volumeButtonWidth = 30;
        var minimumAppSpace = tasks.Count > 0 || pinned?.Count > 0 ? buttonWidth : 0;
        var volumeWidth = showVolume && available >= volumeButtonWidth + minimumAppSpace ? volumeButtonWidth : 0;
        available -= volumeWidth;
        var weatherWidth = 0;
        var temperatureWidth = weather is null ? 0 : Math.Max(ShellText.Measure("−99°", ShellText.BarEm).Width,
            ShellText.Measure(weather.Temperature, ShellText.BarEm).Width);
        var desiredWeatherWidth = 2 * Pad + WeatherIcons.Size + WeatherIconGap + temperatureWidth;
        if (weather is not null && available >= desiredWeatherWidth + minimumAppSpace)
        {
            weatherWidth = desiredWeatherWidth;
            available -= weatherWidth;
        }
        var occupied = 0;
        var pins = new List<PinnedButton>();
        var taskButtons = new List<(Rect Rect, BarTask Task)>();
        var innerY = height - Shell.BarHeight + 6;

        pinned ??= [];
        var pinCount = Math.Min(pinned.Count, available / buttonWidth);
        if (buttonWidth <= available && tasks.Any(task =>
            !pinned.Take(pinCount).Any(pin => PinnedMatch.Matches(task.AppId, pin.MatchKeys))))
        {
            pinCount = Math.Min(pinCount, (available - buttonWidth) / buttonWidth);
        }

        foreach (var pin in pinned.Take(pinCount))
        {
            var running = tasks.Any(task => PinnedMatch.Matches(task.AppId, pin.MatchKeys));
            var cellWidth = pin.IsKeyboard ? IconBoxSize - 6 : IconBoxSize;
            pins.Add(new PinnedButton(new Rect(occupied, innerY, cellWidth, IconBoxSize), pin, running));
            occupied += cellWidth + PinGap;
        }

        foreach (var task in tasks)
        {
            if (pins.Any(pin => PinnedMatch.Matches(task.AppId, pin.Launcher.MatchKeys)))
            {
                continue;
            }

            if (occupied + buttonWidth > available)
            {
                continue;
            }

            taskButtons.Add((new Rect(occupied, innerY, IconBoxSize, IconBoxSize), task));
            occupied += buttonWidth;
        }

        var barWidth = occupied + volumeWidth + weatherWidth + clockWidth + (2 * padding);
        var bounds = new Rect((width - barWidth) / 2, height - Shell.BarHeight, barWidth, Shell.BarHeight - BottomGap);
        var contentX = bounds.X + padding;
        var clockRect = new Rect(contentX + occupied + volumeWidth + weatherWidth, innerY, clockWidth, IconBoxSize);
        return new BarLayout(bounds, clockRect,
            pins.Select(pin => pin with { Rect = pin.Rect with { X = pin.Rect.X + contentX } }).ToArray(),
            taskButtons.Select(button => (button.Rect with { X = button.Rect.X + contentX }, button.Task)).ToArray())
        {
            Volume = volumeWidth > 0 ? new Rect(contentX + occupied, innerY, volumeWidth, IconBoxSize) : default,
            Weather = weather is not null && weatherWidth > 0
                ? (new Rect(clockRect.X - weatherWidth, innerY, weatherWidth, IconBoxSize), weather) : null,
        };
    }

    internal static void Draw(Span<byte> pixels, int width, int height, int stride, int scale, BarLayout layout, string clock,
        SurfaceHandler? focused, (int X, int Y)? pointer = null, int pressedPin = -1, FrostedGlass? glass = null,
        TaskbarIcons? icons = null, TaskbarHoverAnimation? animation = null)
    {
        var clipW = stride / 4;
        var clipH = pixels.Length / stride;
        var bounds = layout.Bounds;
        var light = glass?.LightFinish == true;
        if (glass is not null)
        {
            glass.Draw(pixels, stride, bounds, CornerRadius, scale);
        }
        else
        {
            Chrome.FillRoundedRect(pixels, clipW, clipH, stride, bounds, CornerRadius, BarHairline, scale);
            Chrome.FillRoundedRect(pixels, clipW, clipH, stride,
                new Rect(bounds.X + 1, bounds.Y + 1, bounds.W - 2, bounds.H - 2),
                CornerRadius - 1, BarBackground, scale);
        }

        if (pointer is { } pointerPosition && layout.Clock.Contains(pointerPosition.X, pointerPosition.Y))
        {
            SettingsPalette.Fill(pixels, clipW, clipH, stride, layout.Clock, 10, light ? 0x29FFFFFF : ClockHoverColour, scale);
        }

        // The line box reserves room for descenders. Lower the clock's baseline
        // to centre the month and digits while keeping it steady as the text changes.
        const int clockBaselineOffset = 2;
        var clockY = layout.Clock.Y + ((layout.Clock.H - ShellText.LineHeight(ShellText.BarEm)) / 2) + clockBaselineOffset;
        var clockX = layout.Clock.X + Pad;
        var (face, battery) = SplitClock(clock);
        if (battery is { } status)
        {
            var centreY = layout.Clock.Y + layout.Clock.H / 2;
            var fill = new Rect(clockX + 3, centreY - 2, 9, 4).Scaled(scale);
            if (status.Percentage > 0)
            {
                var fillWidth = Math.Max(1, (fill.W * status.Percentage + 50) / 100);
                var colour = status.Charging ? 0xFF428C65u : TextColour;
                Chrome.FillRoundedRect(pixels, clipW, clipH, stride, fill with { W = fillWidth }, 0, colour, 1);
            }
            var glyph = status.Charging ? PowerGlyph.BatteryCharging : PowerGlyph.Battery;
            PowerIcons.Draw(pixels, clipW, clipH, stride, glyph, clockX + BatteryIconSize / 2,
                centreY, TextColour, scale, BatteryIconSize);
            clockX += BatteryIconSize + BatteryIconGap;
        }
        ShellText.DrawText(pixels, clipW, clipH, stride, face, clockX * scale,
            clockY * scale, TextColour, ShellText.BarEm, scale);

        if (layout.Volume is { W: > 0 } volume)
        {
            if (pointer is { } point && volume.Contains(point.X, point.Y))
            {
                SettingsPalette.Fill(pixels, clipW, clipH, stride, volume, 10, light ? 0x29FFFFFF : ClockHoverColour, scale);
            }
            PowerIcons.Draw(pixels, clipW, clipH, stride, PowerIcons.VolumeGlyph(layout.OutputLevel),
                volume.X + volume.W / 2, volume.Y + volume.H / 2, TextColour, scale);
        }

        if (layout.Weather is { } weather)
        {
            var (box, tile) = weather;
            if (pointer is { } point && box.Contains(point.X, point.Y))
            {
                SettingsPalette.Fill(pixels, clipW, clipH, stride, box, 10, light ? 0x29FFFFFF : ClockHoverColour, scale);
            }
            var label = tile.Temperature;
            var textWidth = ShellText.Measure(label, ShellText.BarEm).Width;
            var x = box.X + (box.W - WeatherIcons.Size - WeatherIconGap - textWidth) / 2;
            WeatherIcons.Draw(pixels, clipW, clipH, stride, scale, x, box.Y + (box.H - WeatherIcons.Size) / 2,
                tile.Forecast?.Condition.Glyph ?? WeatherGlyph.Unknown);
            ShellText.DrawText(pixels, clipW, clipH, stride, label, (x + WeatherIcons.Size + WeatherIconGap) * scale,
                clockY * scale, TextColour, ShellText.BarEm, scale);
        }

        for (var i = 0; i < layout.Pinned.Length; i++)
        {
            var button = layout.Pinned[i];
            var hovered = pointer is { } point && button.Rect.Contains(point.X, point.Y);

            // The cell's tile appears only under the pointer: at rest the
            // icon floats on the bar, and the padding between icons is
            // plainly visible (the Windows 11 / dock look).
            if (pressedPin == i)
            {
                SettingsPalette.Fill(pixels, clipW, clipH, stride, button.Rect, 10, light ? 0x44FFFFFF : TaskPressedBackground, scale);
            }
            else if (hovered)
            {
                SettingsPalette.Fill(pixels, clipW, clipH, stride, button.Rect, 10, light ? 0x29FFFFFF : TaskFocusedBackground, scale);
            }

            var zoom = animation?.Zoom(button.Launcher, button.Rect, pointer) ?? (hovered ? 1d : 0d);
            DrawIcon(pixels, clipW, clipH, stride, scale, button, hovered, zoom, icons);
            if (button.Running)
            {
                DrawRunningIndicator(pixels, clipW, clipH, stride, scale, button.Rect);
            }
        }

        foreach (var (rect, task) in layout.Tasks)
        {
            var isFocused = task.Surface == focused;
            SettingsPalette.Fill(pixels, clipW, clipH, stride, rect, 10,
                light ? (isFocused ? 0x29FFFFFFu : 0x12FFFFFFu) : (isFocused ? TaskFocusedBackground : TaskBackground), scale);
            var hovered = pointer is { } point && rect.Contains(point.X, point.Y);
            var zoom = animation?.Zoom(task.Surface, rect, pointer) ?? (hovered ? 1d : 0d);
            var resting = IconRect(rect).Scaled(scale);
            var box = ZoomedIconRect(resting, scale, zoom);
            var hoverIcon = hovered || zoom > 0
                ? icons?.Get(task.AppId, resting.W + HoverGrowth * scale, task.Surface.Scene)
                : null;
            var icon = (box.W != resting.W ? hoverIcon : null) ?? icons?.Get(task.AppId, resting.W, task.Surface.Scene);
            if (icon is not null)
            {
                DrawArtwork(pixels, clipW, clipH, stride, box, icon, box.W != resting.W);
            }
            else
            {
                DrawDefaultWindowIcon(pixels, clipW, clipH, stride, scale, box);
            }

            if (task.Minimized)
            {
                MutedIconShade.Draw(pixels, clipW, clipH, stride, box);
            }

            DrawRunningIndicator(pixels, clipW, clipH, stride, scale, rect);
        }
    }

    private static void DrawDefaultWindowIcon(Span<byte> pixels, int width, int height, int stride, int scale, Rect box)
    {
        var window = new Rect(box.X + 3 * scale, box.Y + 5 * scale, box.W - 6 * scale, box.H - 10 * scale);
        Chrome.FillRoundedRect(pixels, width, height, stride, window, 5 * scale, 0xFFAFB6C8, 1);
        Chrome.FillRoundedRect(pixels, width, height, stride,
            new Rect(window.X + 2 * scale, window.Y + 6 * scale, window.W - 4 * scale, window.H - 8 * scale),
            2 * scale, 0xFF414854, 1);
    }

    /// <summary>
    /// A pinned button's face: the decoded icon scaled into the cell's
    /// inset icon square via the ARGB blit, else the fallback — the
    /// Name's first letter drawn in the same inset. The padding around
    /// the icon is the point: icons breathe instead of butting together.
    /// </summary>
    private static void DrawIcon(Span<byte> pixels, int clipW, int clipH, int stride, int scale, PinnedButton button,
        bool hovered, double zoom, TaskbarIcons? icons)
    {
        var resting = IconRect(button.Rect).Scaled(scale);
        var box = ZoomedIconRect(resting, scale, zoom);
        if (button.Launcher.IsKeyboard)
        {
            PowerIcons.Draw(pixels, clipW, clipH, stride, PowerGlyph.Keyboard,
                resting.X + resting.W / 2, resting.Y + resting.H / 2, TextColour, 1,
                28 * scale + box.W - resting.W);
            return;
        }
        var zoomed = box.W != resting.W;
        var hoverIcon = (hovered || zoom > 0) && button.Launcher.IconPath is { } path
            ? icons?.GetPinned(path, resting.W + HoverGrowth * scale)
            : null;
        var icon = (zoomed ? hoverIcon : null) ?? button.Launcher.Icon;
        if (icon is not null)
        {
            DrawArtwork(pixels, clipW, clipH, stride, box, icon, zoomed);
            return;
        }

        var letter = button.Launcher.TileLetter.ToString();

        // Like the rest of the bar's text, the fallback letter is drawn at
        // the bar's em: the shell's old doubled scale overflowed the icon
        // inset and struck through the running indicator.
        var (textW, textH) = ShellText.Measure(letter, ShellText.BarEm);
        ShellText.DrawText(pixels, clipW, clipH, stride, letter, resting.X + ((resting.W - (textW * scale)) / 2),
            resting.Y + ((resting.H - (textH * scale)) / 2), TextColour, ShellText.BarEm, scale);
    }

    private static void DrawArtwork(Span<byte> pixels, int width, int height, int stride, Rect box, IconImage icon, bool zoomed)
    {
        // Filter the square artwork at intermediate sizes; the endpoints can be blitted 1:1.
        if (zoomed && icon.Width == icon.Height && icon.Width != box.W)
        {
            icon = new IconImage(WallpaperFit.Scale(icon.Pixels, icon.Width, icon.Height, box.W, box.H), box.W, box.H);
        }

        icon.Draw(pixels, width, height, stride, box);
    }

    /// <summary>
    /// The running indicator: a 3px accent bar with rounded ends at the
    /// bottom edge of the icon box, shown while the app has a window.
    /// </summary>
    private static void DrawRunningIndicator(Span<byte> pixels, int clipW, int clipH, int stride, int scale, Rect box)
    {
        var barWidth = box.W - 12;
        var x = box.X + 6;
        var y = box.Y + box.H - 3;
        Chrome.FillRect(pixels, clipW, clipH, stride, new Rect(x + 1, y, barWidth - 2, 1), Chrome.AccentBlue, scale);
        Chrome.FillRect(pixels, clipW, clipH, stride, new Rect(x, y + 1, barWidth, 1), Chrome.AccentBlue, scale);
        Chrome.FillRect(pixels, clipW, clipH, stride, new Rect(x + 1, y + 2, barWidth - 2, 1), Chrome.AccentBlue, scale);
    }

}
