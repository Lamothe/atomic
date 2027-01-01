#if ATOMIC_DASHBOARD_WIDGETS
using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.DashboardWidgets;
#elif ATOMIC_TASKBAR
using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.Taskbar;
#else
namespace Atomic.Desktop.Compositor;
#endif

internal sealed class AudioDevicePicker(IVolumeControl volume, AudioEndpoint endpoint, Action levelChanged, Action dirty)
{
    private const int Pad = 16;
    private const int HeaderHeight = 32;
    private const int RowHeight = 34;
    private const int RowsPerPage = 4;
    private const int FooterHeight = 30;

    private readonly object _gate = new();
    private readonly string _kind = endpoint == AudioEndpoint.Output ? "output" : "input";
    private Timer? _refreshTimer;
    private AudioDevice[]? _devices;
    private bool _active;
    private bool _choosing;
    private bool _refreshing;
    private bool _switching;
    private bool _switchFailed;
    private int _selectionGeneration;
    private int _page;

    internal void SetActive(bool active)
    {
        lock (_gate)
        {
            _active = active;
            _choosing = false;
            _page = 0;
            _switchFailed = false;
            if (active)
            {
                _refreshTimer ??= new Timer(_ => RefreshDevices());
                _refreshTimer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(2));
            }
            else
            {
                _refreshTimer?.Dispose();
                _refreshTimer = null;
            }
        }
    }

    private bool Inline => endpoint == AudioEndpoint.Output;
    internal bool IsExpanded => PanelHeight.HasValue;

    internal string CurrentLabel
    {
        get
        {
            lock (_gate)
                return _devices?.FirstOrDefault(device => device.IsDefault)?.Label ??
                    (_devices is null ? "Detecting devices…" : "No active output");
        }
    }

    internal int? PanelHeight
    {
        get
        {
            lock (_gate)
            {
                if (!_choosing)
                {
                    return null;
                }

                var count = _devices?.Length ?? 0;
                var rows = Math.Clamp(count, 1, RowsPerPage);
                var footer = HasFooter(count) ? FooterHeight : 0;
                return (Inline ? 0 : (2 * Pad) + HeaderHeight) + (rows * RowHeight) + footer;
            }
        }
    }

    private void RefreshDevices()
    {
        int generation;
        lock (_gate)
        {
            if (!_active || _refreshing || _switching)
            {
                return;
            }

            _refreshing = true;
            generation = _selectionGeneration;
        }

        var devices = volume.ReadDevices(endpoint);
        bool choicesChanged;
        bool defaultChanged;
        lock (_gate)
        {
            _refreshing = false;
            if (!_active || generation != _selectionGeneration)
            {
                return;
            }

            choicesChanged = _choosing && (_devices is null || !_devices.SequenceEqual(devices));
            defaultChanged = Inline
                ? _devices is null || _devices.FirstOrDefault(device => device.IsDefault) != devices.FirstOrDefault(device => device.IsDefault)
                : _devices is not null && DefaultName(_devices) != DefaultName(devices);
            _devices = devices;
            _page = Math.Min(_page, LastPage(devices.Length));
        }

        if (defaultChanged)
        {
            levelChanged();
        }
        if (choicesChanged || defaultChanged)
        {
            dirty();
        }
    }

    private static string? DefaultName(AudioDevice[] devices) =>
        devices.FirstOrDefault(device => device.IsDefault)?.Name;

    private void SwitchDevice(string name)
    {
        var changed = volume.SetDefaultDevice(endpoint, name);
        var devices = volume.ReadDevices(endpoint);
        // WirePlumber publishes the effective route asynchronously.
        for (var attempt = 0; changed && DefaultName(devices) != name && attempt < 3; attempt++)
        {
            Thread.Sleep(50);
            devices = volume.ReadDevices(endpoint);
        }

        levelChanged();
        lock (_gate)
        {
            _devices = devices;
            _switching = false;
            _switchFailed = DefaultName(devices) != name;
            if (Inline && !_switchFailed) _choosing = false;
            _page = Math.Min(_page, LastPage(devices.Length));
        }
        dirty();
    }

    internal void Show()
    {
        lock (_gate)
        {
            _choosing = true;
            _switchFailed = false;
            _page = 0;
            _refreshTimer?.Change(TimeSpan.Zero, TimeSpan.FromSeconds(2));
        }
    }

    internal bool Back()
    {
        lock (_gate)
        {
            if (!_choosing)
            {
                return false;
            }

            _choosing = false;
            return true;
        }
    }

    internal bool HandlePress(Rect panel, int x, int y)
    {
        lock (_gate)
        {
            if (!_choosing)
            {
                return false;
            }

            if (!Inline && HeaderRect(panel).Contains(x, y))
            {
                _choosing = false;
                return true;
            }
            if (_switching || _devices is not { Length: > 0 } devices)
            {
                return true;
            }

            if (devices.Length > RowsPerPage)
            {
                var previous = PageButton(panel, next: false);
                var next = PageButton(panel, next: true);
                if (previous.Contains(x, y) || next.Contains(x, y))
                {
                    _page = Math.Clamp(_page + (next.Contains(x, y) ? 1 : -1), 0, LastPage(devices.Length));
                    return true;
                }
            }

            var start = _page * RowsPerPage;
            for (var index = start; index < Math.Min(start + RowsPerPage, devices.Length); index++)
            {
                var device = devices[index];
                if (!device.IsDefault && RowRect(panel, index - start).Contains(x, y))
                {
                    _switching = true;
                    _switchFailed = false;
                    _selectionGeneration++;
                    _ = Task.Run(() => SwitchDevice(device.Name));
                    break;
                }
            }

            return true;
        }
    }

    private bool HasFooter(int count) => count > RowsPerPage || _switching || _switchFailed;

    private static int LastPage(int count) => Math.Max(0, (count - 1) / RowsPerPage);

    private static Rect HeaderRect(Rect panel) => new(panel.X + Pad, panel.Y + Pad, Math.Max(0, panel.W - (2 * Pad)), HeaderHeight);

    internal static Rect ChoiceRect(Rect panel, int row) =>
        new(panel.X + Pad, panel.Y + Pad + HeaderHeight + (row * RowHeight), Math.Max(0, panel.W - (2 * Pad)), RowHeight - 3);

    internal static Rect InlineChoiceRect(Rect list, int row) =>
        new(list.X, list.Y + row * RowHeight, list.W, RowHeight - 3);

    private Rect RowRect(Rect panel, int row) => Inline ? InlineChoiceRect(panel, row) : ChoiceRect(panel, row);

    private Rect PageButton(Rect panel, bool next)
    {
        var inset = Inline ? 0 : Pad;
        return new(panel.X + panel.W - inset - (next ? 26 : 58), panel.Y + panel.H - inset - FooterHeight + 2, 26, 26);
    }

    internal void DrawChoices(Span<byte> pixels, int width, int height, int stride, int scale, Rect panel, (int X, int Y)? pointer, SettingsPalette palette)
    {
        AudioDevice[]? devices;
        bool switching;
        bool failed;
        int page;
        lock (_gate)
        {
            devices = _devices;
            switching = _switching;
            failed = _switchFailed;
            page = _page;
        }

        var header = Inline ? panel with { H = 0 } : HeaderRect(panel);
        if (!Inline)
        {
            if (IsHovered(header, pointer))
            {
                SettingsPalette.Fill(pixels, width, height, stride, header, 8, palette.Hover, scale);
            }
            PowerIcons.Draw(pixels, width, height, stride, PowerGlyph.ChevronLeft,
                header.X + 14, header.Y + HeaderHeight / 2, palette.Text, scale, 16);
            DrawText(pixels, width, height, stride, scale, $"Audio {_kind}", header.X + 30,
                header.Y + HeaderHeight / 2, header.W - 36, palette.Text);
        }

        if (devices is not { Length: > 0 })
        {
            DrawText(pixels, width, height, stride, scale, devices is null ? "Detecting devices…" : $"No {_kind} devices",
                header.X + 10, header.Y + header.H + RowHeight / 2, header.W - 20, palette.Secondary);
        }
        else
        {
            var start = page * RowsPerPage;
            for (var index = start; index < Math.Min(start + RowsPerPage, devices.Length); index++)
            {
                var device = devices[index];
                var row = RowRect(panel, index - start);
                var colour = device.IsDefault ? palette.Selected : IsHovered(row, pointer) ? palette.Hover : palette.Control;
                SettingsPalette.Fill(pixels, width, height, stride, row, 8, colour, scale);
                DrawText(pixels, width, height, stride, scale, device.Label, row.X + 12, row.Y + row.H / 2,
                    row.W - 42, palette.Text);
                if (device.IsDefault)
                {
                    PowerIcons.Draw(pixels, width, height, stride, PowerGlyph.Check,
                        row.X + row.W - 16, row.Y + row.H / 2, palette.Accent, scale, 16);
                }
            }
        }

        var showPages = devices is { Length: > RowsPerPage };
        if (switching || failed || showPages)
        {
            var status = switching ? $"Switching {_kind}…" : failed ? $"Couldn’t switch {_kind}" : $"{page + 1} / {LastPage(devices!.Length) + 1}";
            DrawText(pixels, width, height, stride, scale, status, header.X + 10,
                panel.Y + panel.H - (Inline ? 0 : Pad) - FooterHeight / 2, header.W - (showPages ? 74 : 20), palette.Secondary);
        }
        if (showPages)
        {
            DrawPageButton(pixels, width, height, stride, scale, panel, pointer, palette, next: false, enabled: !switching && page > 0);
            DrawPageButton(pixels, width, height, stride, scale, panel, pointer, palette, next: true, enabled: !switching && page < LastPage(devices!.Length));
        }
    }

    private void DrawPageButton(Span<byte> pixels, int width, int height, int stride, int scale,
        Rect panel, (int X, int Y)? pointer, SettingsPalette palette, bool next, bool enabled)
    {
        var button = PageButton(panel, next);
        if (enabled && IsHovered(button, pointer))
        {
            SettingsPalette.Fill(pixels, width, height, stride, button, 6, palette.Hover, scale);
        }
        PowerIcons.Draw(pixels, width, height, stride, next ? PowerGlyph.ChevronRight : PowerGlyph.ChevronLeft,
            button.X + button.W / 2, button.Y + button.H / 2, enabled ? palette.Text : 0xFF777780, scale, 15);
    }

    private static bool IsHovered(Rect rect, (int X, int Y)? pointer) =>
        pointer is { } point && rect.Contains(point.X, point.Y);

    private static void DrawText(Span<byte> pixels, int width, int height, int stride, int scale,
        string text, int x, int centerY, int available, uint colour)
    {
        const int em = 13;
        var clipped = ShellText.Fit(text, em, Math.Max(0, available));
        ShellText.DrawText(pixels, width, height, stride, clipped, x * scale,
            (centerY - ShellText.LineHeight(em) / 2) * scale, colour, em, scale);
    }
}
