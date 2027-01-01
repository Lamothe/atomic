using Atomic.Desktop.Input;

#if ATOMIC_DASHBOARD_WIDGETS
using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.DashboardWidgets;
#elif ATOMIC_TASKBAR
using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.Taskbar;
#else
namespace Atomic.Desktop.Compositor;
#endif

/// <summary>
/// Quick settings anchored to the taskbar clock.
/// </summary>
internal sealed class SettingsPanel : ISettingsPanel
{
    private const int PanelWidth = 328;
    private const int PanelPad = 16;
    private const int PanelGap = 8;
    private const int DashboardInset = 10;
    private const int SliderSectionHeight = 44;
    private const int CaptionHeight = 14;
    private const int SliderControlsHeight = SliderSectionHeight - CaptionHeight;
    private const int AudioIconSize = 18;
    private const int AudioButtonSize = 26;
    private const int AudioGap = 12;
    private const int TrackHeight = 6;
    private const int SliderCount = 2;
    private const int ActionGap = 6;
    private const int ActionHeight = 56;
    private const int LabelEm = 12;
    private const int SliderLabelEm = 13;

    private static readonly (string Label, PowerGlyph Glyph)[] Actions =
    [
        ("Log Out", PowerGlyph.LogOut),
        ("Restart", PowerGlyph.Restart),
        ("Shut Down", PowerGlyph.ShutDown),
    ];

    private readonly ISystemActions _systemActions;
    private readonly IVolumeControl _volume;
    private readonly AudioDevicePicker _outputDevices;
    private readonly AudioDevicePicker? _inputDevices;
    private readonly bool _outputOnly;
    private long _nextOutputRead;
    private int _outputReadPending;
    private byte[] _deviceMenuPixels = [];
    private readonly bool _fillWidth;
    private readonly object _volumeGate = new();
    private readonly AudioLevel[] _levels = [new(50, false), new(50, false)];
    private readonly long[] _levelGenerations = new long[SliderCount];
    private AudioEndpoint? _dragging;
    private readonly Queue<(AudioEndpoint Endpoint, VolumeShortcut Shortcut, Action<AudioLevel>? ShowLevel)> _volumeShortcuts = new();
    private bool _processingVolumeShortcuts;

    public Action? Dirty { get; set; }

    TaskbarModuleControls? ISettingsPanel.Modules { get => null; set { } }
    bool ISettingsPanel.ModulesOpen => false;
    void ISettingsPanel.OpenModules()
    {
        // An older host may be replacing a panel whose Modules page was open.
        if (!IsOpen) Toggle();
    }

    internal SettingsPanel(ISystemActions systemActions, IVolumeControl volume, bool fillWidth = false, bool outputOnly = false)
    {
        _systemActions = systemActions;
        _volume = volume;
        _fillWidth = fillWidth;
        _outputOnly = outputOnly;
        _outputDevices = new AudioDevicePicker(volume, AudioEndpoint.Output,
            () => RefreshDeviceLevel(AudioEndpoint.Output), () => Dirty?.Invoke());
        if (!outputOnly)
        {
            _inputDevices = new AudioDevicePicker(volume, AudioEndpoint.Input,
                () => RefreshDeviceLevel(AudioEndpoint.Input), () => Dirty?.Invoke());
        }
    }

    public bool IsOpen { get; private set; }
    public bool InDashboard { get; set; }

    internal int VolumePercent => Level(AudioEndpoint.Output).Percent;

    internal int MicrophonePercent => Level(AudioEndpoint.Input).Percent;

    internal AudioLevel Level(AudioEndpoint endpoint)
    {
        lock (_volumeGate)
        {
            return _levels[SliderIndex(endpoint)];
        }
    }

    public bool IsDraggingSlider
    {
        get
        {
            lock (_volumeGate)
            {
                return _dragging is not null;
            }
        }
    }

    internal void RefreshLevels()
    {
        long outputGeneration;
        long inputGeneration;
        lock (_volumeGate)
        {
            // A reading requested now must not overwrite a slider the user
            // has moved while wpctl was running.
            outputGeneration = _levelGenerations[0];
            inputGeneration = _levelGenerations[1];
        }

        var output = _volume.ReadLevel(AudioEndpoint.Output);
        var input = _outputOnly ? null : _volume.ReadLevel(AudioEndpoint.Input);
        lock (_volumeGate)
        {
            if (outputGeneration == _levelGenerations[0] && output is { } currentOutput)
            {
                _levels[0] = currentOutput;
            }

            if (inputGeneration == _levelGenerations[1] && input is { } currentInput)
            {
                _levels[1] = currentInput;
            }
        }
    }

    internal static readonly TimeSpan OutputPollInterval = TimeSpan.FromSeconds(2);

    internal void PollOutput()
    {
        var now = Environment.TickCount64;
        if (now < Volatile.Read(ref _nextOutputRead) || Interlocked.Exchange(ref _outputReadPending, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref _nextOutputRead, now + (long)OutputPollInterval.TotalMilliseconds);
        _ = Task.Run(() =>
        {
            try
            {
                var previous = Level(AudioEndpoint.Output);
                RefreshLevels();
                if (Level(AudioEndpoint.Output) != previous) Dirty?.Invoke();
            }
            finally
            {
                Volatile.Write(ref _outputReadPending, 0);
            }
        });
    }

    public void HandleVolumeKey(ushort code, int value) => HandleVolumeKey(code, value, null);

    public void HandleVolumeKey(ushort code, int value, Action<AudioLevel>? showLevel)
    {
        if (value == InputConstants.KeyReleased || (code == InputConstants.KeyMute && value != InputConstants.KeyPressed))
        {
            return;
        }

        var shortcut = code switch
        {
            InputConstants.KeyVolumeUp => VolumeShortcut.Raise,
            InputConstants.KeyVolumeDown => VolumeShortcut.Lower,
            _ => VolumeShortcut.ToggleMute,
        };

        QueueVolumeShortcut(AudioEndpoint.Output, shortcut, value == InputConstants.KeyRepeated, showLevel);
    }

    private void QueueVolumeShortcut(AudioEndpoint endpoint, VolumeShortcut shortcut, bool repeat = false,
        Action<AudioLevel>? showLevel = null)
    {
        lock (_volumeGate)
        {
            // Bound the repeats if PipeWire is slow or unavailable.
            if (repeat && _volumeShortcuts.Count >= 16)
            {
                return;
            }

            _volumeShortcuts.Enqueue((endpoint, shortcut, showLevel));
            if (_processingVolumeShortcuts)
            {
                return;
            }

            _processingVolumeShortcuts = true;
        }

        _ = Task.Run(ApplyVolumeShortcuts);
    }

    private void ApplyVolumeShortcuts()
    {
        while (true)
        {
            (AudioEndpoint Endpoint, VolumeShortcut Shortcut, Action<AudioLevel>? ShowLevel) command;
            int index;
            long generation;
            lock (_volumeGate)
            {
                if (!_volumeShortcuts.TryDequeue(out command))
                {
                    _processingVolumeShortcuts = false;
                    return;
                }

                index = SliderIndex(command.Endpoint);
                generation = _levelGenerations[index];
            }

            if (!_volume.ApplyShortcut(command.Endpoint, command.Shortcut) ||
                _volume.ReadLevel(command.Endpoint) is not { } level)
            {
                continue;
            }

            lock (_volumeGate)
            {
                var percent = generation != _levelGenerations[index]
                    ? _levels[index].Percent
                    : level.Percent;
                _levels[index] = level with { Percent = percent };
                _levelGenerations[index]++;
            }

            command.ShowLevel?.Invoke(level);
            if (IsOpen || _outputOnly)
            {
                Dirty?.Invoke();
            }
        }
    }

    public void Toggle()
    {
        if (IsOpen)
        {
            Close();
            return;
        }

        IsOpen = true;
        _outputDevices.SetActive(true);
        _inputDevices?.SetActive(true);
        lock (_volumeGate)
        {
            _dragging = null;
        }

        _ = Task.Run(() =>
        {
            RefreshLevels();
            Dirty?.Invoke();
        });
    }

    public void Close()
    {
        IsOpen = false;
        _outputDevices.SetActive(false);
        _inputDevices?.SetActive(false);
        lock (_volumeGate)
        {
            _dragging = null;
        }
    }

    public bool HandleKey(ushort key)
    {
        if (IsOpen && key == InputConstants.KeyEsc)
        {
            if (!_outputDevices.Back() && _inputDevices?.Back() != true)
            {
                Close();
            }
            Dirty?.Invoke();
            return true;
        }

        return false;
    }

    public Rect PanelRect(Rect clock, int outputWidth, int outputHeight)
    {
        var width = clock == default && (InDashboard || _fillWidth) ? outputWidth : Math.Min(PanelWidth, outputWidth);
        var height = _outputOnly ? 2 * DashboardInset + SliderControlsHeight :
            InDashboard ? DashboardHeight : 2 * PanelPad + AudioSectionHeight + PanelGap + ActionHeight;
        var left = _outputOnly ? clock.X + (clock.W - width) / 2 : clock.X + clock.W - width;
        return new Rect(Math.Clamp(left, 0, Math.Max(0, outputWidth - width)),
            Math.Max(0, outputHeight - Shell.BarHeight - PanelGap - height), width, height);
    }

    /// <summary>One slider section: its label, track and the gap below it.</summary>
    private const int AudioSectionHeight = SliderSectionHeight * SliderCount;

    internal const int DashboardHeight = 2 * DashboardInset + AudioSectionHeight;

    private AudioDevicePicker? DeviceMenu => _outputDevices.IsExpanded ? _outputDevices :
        _inputDevices?.IsExpanded == true ? _inputDevices : null;

    public Rect DeviceMenuBounds(Rect panel, int width, int height)
    {
        var picker = DeviceMenu;
        if (!IsOpen || picker?.PanelHeight is not { } menuHeight) return default;
        var button = DeviceButtonRect(panel, ReferenceEquals(picker, _outputDevices) ? AudioEndpoint.Output : AudioEndpoint.Input);
        if (width <= 0 || height < menuHeight) return default;
        const int gap = 4;
        var menuWidth = Math.Min(width, Math.Max(236, panel.W - 2 * PanelPad));
        var below = button.Y + button.H + gap;
        var above = button.Y - gap - menuHeight;
        var y = below + menuHeight <= height ? below : Math.Max(0, above);
        return new Rect(Math.Clamp(button.X + button.W - menuWidth, 0, width - menuWidth), y, menuWidth, menuHeight);
    }

    public void PressDeviceMenu(Rect bounds, int x, int y)
    {
        DeviceMenu?.HandlePress(bounds, x, y);
        Dirty?.Invoke();
    }

    public bool CloseDeviceMenu()
    {
        if (DeviceMenu?.Back() != true) return false;
        Dirty?.Invoke();
        return true;
    }

    public void DrawDeviceMenu(Span<byte> pixels, int stride, int scale, Rect bounds, (int X, int Y)? pointer, in DamageRect damage)
    {
        if (DeviceMenu is not { } picker) return;
        var clip = bounds.ToDamage(scale).Intersect(damage);
        if (clip.IsEmpty) return;
        // Paint the menu at its own origin, then composite just the damaged slice.
        var physical = bounds.Scaled(scale);
        var pitch = physical.W * 4;
        var length = pitch * physical.H;
        if (_deviceMenuPixels.Length < length) _deviceMenuPixels = new byte[length];
        var image = _deviceMenuPixels.AsSpan(0, length);
        var local = bounds with { X = 0, Y = 0 };
        (int X, int Y)? localPointer = pointer is { } point ? (point.X - bounds.X, point.Y - bounds.Y) : null;
        // Seed the rounded corners from the current scene so they remain transparent.
        for (var y = clip.Y; y < clip.Y + clip.H; y++)
        {
            pixels.Slice(y * stride + clip.X * 4, clip.W * 4).CopyTo(
                image.Slice((y - physical.Y) * pitch + (clip.X - physical.X) * 4, clip.W * 4));
        }
        Chrome.DrawPanel(image, physical.W, physical.H, pitch, local, scale);
        picker.DrawChoices(image, physical.W, physical.H, pitch, scale, local, localPointer, SettingsPalette.Dark);
        Blitter.Copy(pixels, stride / 4, pixels.Length / stride, stride, image,
            physical.W, physical.H, physical.X, physical.Y, clip);
    }

    internal Rect VolumeTrackRect(Rect panel) => SliderTrackRect(AudioPanel(panel), 0);

    internal Rect MicrophoneTrackRect(Rect panel) => SliderTrackRect(AudioPanel(panel), 1);

    private Rect AudioIconRect(Rect panel, AudioEndpoint endpoint)
    {
        var index = SliderIndex(endpoint);
        return new Rect(panel.X + PanelPad + (AudioIconSize - AudioButtonSize) / 2,
            SliderCentreY(panel, index) - AudioButtonSize / 2,
            AudioButtonSize, AudioButtonSize);
    }

    internal Rect DeviceButtonRect(Rect panel, AudioEndpoint endpoint) => DeviceButtonInAudioPanel(AudioPanel(panel), endpoint);

    private Rect DeviceButtonInAudioPanel(Rect panel, AudioEndpoint endpoint) => AudioIconRect(panel, endpoint) with
    {
        X = panel.X + panel.W - PanelPad - AudioButtonSize,
    };

    private const int DeviceButtonSpace = AudioButtonSize + AudioGap;

    private int SliderCentreY(Rect panel, int index) => panel.Y + PanelPad + index * SliderSectionHeight +
        (_outputOnly ? 0 : CaptionHeight) + SliderControlsHeight / 2;

    private Rect SliderTrackRect(Rect panel, int index)
    {
        var left = PanelPad + AudioIconSize + AudioGap;
        var right = PanelPad + ShellText.Measure("150%", SliderLabelEm).Width + AudioGap + DeviceButtonSpace;
        return new Rect(panel.X + left,
            SliderCentreY(panel, index) - TrackHeight / 2,
            Math.Max(0, panel.W - left - right), TrackHeight);
    }

    internal static Rect ActionRect(Rect panel, int index)
    {
        var innerWidth = Math.Max(0, panel.W - (2 * PanelPad) - (2 * ActionGap));
        var left = innerWidth * index / Actions.Length;
        var right = innerWidth * (index + 1) / Actions.Length;
        return new Rect(panel.X + PanelPad + left + (index * ActionGap),
            panel.Y + PanelPad + AudioSectionHeight + PanelGap, right - left, ActionHeight);
    }

    private bool HasPowerActions => !InDashboard && !_outputOnly;

    private Rect AudioPanel(Rect panel) => InDashboard || _outputOnly
        ? panel with { Y = panel.Y + DashboardInset - PanelPad } : panel;

    /// <summary>Handles panel press and slider drag. True if the point was consumed.</summary>
    public bool HandlePointer(int x, int y, Rect clock, int outputWidth, int outputHeight, bool pressed)
        => HandlePointer(x, y, PanelRect(clock, outputWidth, outputHeight), pressed);

    public bool HandlePointer(int x, int y, Rect panel, bool pressed)
    {
        if (!IsOpen)
        {
            return false;
        }

        if (!panel.Contains(x, y))
        {
            if (pressed && !IsDraggingSlider)
            {
                Close();
            }

            return false;
        }

        if (!pressed && IsDraggingSlider)
        {
            return true;
        }

        var audio = AudioPanel(panel);
        if (pressed && (TryShowDevices(audio, AudioEndpoint.Output, _outputDevices, x, y) ||
            (_inputDevices is { } inputs && TryShowDevices(audio, AudioEndpoint.Input, inputs, x, y)) ||
            TryStartDrag(audio, AudioEndpoint.Output, x, y) ||
            (!_outputOnly && TryStartDrag(audio, AudioEndpoint.Input, x, y))))
        {
            return true;
        }

        if (pressed)
        {
            PointerReleased();
            for (var index = 0; HasPowerActions && index < Actions.Length; index++)
            {
                if (ActionRect(audio, index).Contains(x, y))
                {
                    Activate(index);
                    Close();
                    return true;
                }
            }
        }

        return true;
    }

    public void PointerReleased()
    {
        lock (_volumeGate)
        {
            _dragging = null;
        }
    }

    public void PointerMoved(int x, Rect clock, int outputWidth, int outputHeight)
        => PointerMoved(x, PanelRect(clock, outputWidth, outputHeight));

    public void PointerMoved(int x, Rect panel)
    {
        AudioEndpoint? dragging;
        lock (_volumeGate)
        {
            dragging = _dragging;
        }

        if (dragging is { } endpoint && IsOpen)
        {
            SetSliderFromX(endpoint, x, SliderTrackRect(AudioPanel(panel), SliderIndex(endpoint)));
        }
    }

    internal void Draw(Span<byte> pixels, int width, int height, int stride, int scale, Rect clock, (int X, int Y)? pointer)
        => Draw(pixels, stride, scale, PanelRect(clock, width, height), pointer, glass: null);

    public void Draw(Span<byte> pixels, int stride, int scale, Rect panel, (int X, int Y)? pointer, FrostedGlass? glass)
    {
        var clipW = stride / 4;
        var clipH = pixels.Length / stride;
        if (glass is not null)
        {
            glass.Draw(pixels, stride, panel, Chrome.PanelRadius, scale);
        }
        else
        {
            Chrome.DrawPanel(pixels, clipW, clipH, stride, panel, scale);
        }

        DrawControls(pixels, stride, scale, panel, pointer, _outputOnly ? SettingsPalette.Glass : SettingsPalette.Dark);
    }

    public void DrawControls(Span<byte> pixels, int stride, int scale, Rect panel, (int X, int Y)? pointer) =>
        DrawControls(pixels, stride, scale, panel, pointer, SettingsPalette.Glass);

    private void DrawControls(Span<byte> pixels, int stride, int scale, Rect panel, (int X, int Y)? pointer, SettingsPalette palette)
    {
        var clipW = stride / 4;
        var clipH = pixels.Length / stride;
        var audio = AudioPanel(panel);
        DrawSlider(pixels, clipW, clipH, stride, scale, audio, AudioEndpoint.Output, pointer, palette);
        if (!_outputOnly) DrawSlider(pixels, clipW, clipH, stride, scale, audio, AudioEndpoint.Input, pointer, palette);
        for (var index = 0; HasPowerActions && index < Actions.Length; index++)
        {
            var button = ActionRect(audio, index);
            var hovered = pointer is { } point && button.Contains(point.X, point.Y);
            SettingsPalette.Fill(pixels, clipW, clipH, stride, button, 12, hovered ? palette.Hover : palette.Control, scale);
            PowerIcons.Draw(pixels, clipW, clipH, stride, Actions[index].Glyph,
                button.X + (button.W / 2), button.Y + 19, palette.Text, scale);

            var label = Actions[index].Label;
            var labelWidth = ShellText.Measure(label, LabelEm).Width;
            var labelX = button.X + ((button.W - labelWidth) / 2);
            var labelY = button.Y + 34;
            ShellText.DrawText(pixels, clipW, clipH, stride, label, labelX * scale, labelY * scale, palette.Text, LabelEm, scale);
        }
    }

    private static int SliderIndex(AudioEndpoint endpoint) =>
        endpoint == AudioEndpoint.Output ? 0 : 1;

    private void RefreshDeviceLevel(AudioEndpoint endpoint)
    {
        var index = SliderIndex(endpoint);
        long generation;
        lock (_volumeGate)
        {
            generation = ++_levelGenerations[index];
        }

        var level = _volume.ReadLevel(endpoint);
        lock (_volumeGate)
        {
            if (_levelGenerations[index] == generation && level is { } current)
            {
                _levels[index] = current;
            }
        }
    }

    private bool TryShowDevices(Rect panel, AudioEndpoint endpoint, AudioDevicePicker picker, int x, int y)
    {
        if (!DeviceButtonInAudioPanel(panel, endpoint).Contains(x, y))
        {
            return false;
        }

        PointerReleased();
        var wasOpen = picker.IsExpanded;
        CloseDeviceMenu();
        if (!wasOpen) picker.Show();
        Dirty?.Invoke();
        return true;
    }

    private void DrawSlider(Span<byte> pixels, int clipW, int clipH, int stride, int scale,
        Rect panel, AudioEndpoint endpoint, (int X, int Y)? pointer, SettingsPalette palette)
    {
        var (percent, muted) = Level(endpoint);
        var track = SliderTrackRect(panel, SliderIndex(endpoint));
        var button = AudioIconRect(panel, endpoint);
        var centreY = track.Y + (track.H / 2);
        if (!_outputOnly)
        {
            ShellText.DrawText(pixels, clipW, clipH, stride, endpoint == AudioEndpoint.Output ? "Output volume" : "Microphone",
                (panel.X + PanelPad) * scale, (panel.Y + PanelPad + SliderIndex(endpoint) * SliderSectionHeight) * scale,
                palette.Secondary, LabelEm, scale);
        }
        var glyph = endpoint == AudioEndpoint.Output
            ? PowerIcons.VolumeGlyph(new AudioLevel(percent, muted))
            : muted ? PowerGlyph.MicrophoneMuted : PowerGlyph.Microphone;
        PowerIcons.Draw(pixels, clipW, clipH, stride, glyph,
            button.X + button.W / 2, centreY, muted ? palette.Secondary : palette.Text, scale, AudioIconSize);

        var percentText = $"{percent}%";
        var percentWidth = ShellText.Measure(percentText, SliderLabelEm).Width;
        var textY = centreY - (ShellText.LineHeight(SliderLabelEm) / 2);
        ShellText.DrawText(pixels, clipW, clipH, stride, percentText,
            (panel.X + panel.W - PanelPad - DeviceButtonSpace - percentWidth) * scale, textY * scale, palette.Secondary, SliderLabelEm, scale);

        var devices = DeviceButtonInAudioPanel(panel, endpoint);
        var expanded = (endpoint == AudioEndpoint.Output ? _outputDevices : _inputDevices)?.IsExpanded == true;
        var hovered = pointer is { } location && devices.Contains(location.X, location.Y);
        SettingsPalette.Fill(pixels, clipW, clipH, stride, devices, 8,
            expanded ? palette.Selected : hovered ? palette.Hover : palette.Control, scale);
        PowerIcons.Draw(pixels, clipW, clipH, stride, expanded ? PowerGlyph.ChevronUp : PowerGlyph.ChevronDown,
            devices.X + devices.W / 2, centreY, palette.Text, scale, AudioIconSize);

        DrawSliderShape(pixels, clipW, clipH, stride, track, palette.Track, scale);
        var fillWidth = (track.W * Math.Clamp(percent, 0, 100)) / 100;
        if (fillWidth > 0)
        {
            DrawSliderShape(pixels, clipW, clipH, stride, new Rect(track.X, track.Y, fillWidth, track.H),
                muted ? palette.Secondary : Chrome.AccentBlue, scale);
        }

        var thumbX = track.X + (Math.Max(0, track.W - 1) * Math.Clamp(percent, 0, 100) / 100);
        DrawSliderShape(pixels, clipW, clipH, stride, new Rect(thumbX - 6, centreY - 6, 12, 12), palette.Text, scale);
    }

    internal static void DrawSliderShape(Span<byte> pixels, int width, int height, int stride,
        Rect rect, uint colour, int scale)
    {
        var destination = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(pixels);
        var pitch = stride / 4;
        var left = rect.X * scale;
        var top = rect.Y * scale;
        var right = (rect.X + rect.W) * scale;
        var bottom = (rect.Y + rect.H) * scale;
        var radius = Math.Min(rect.W, rect.H) * scale / 2.0;
        for (var y = Math.Max(0, top); y < Math.Min(height, bottom); y++)
        for (var x = Math.Max(0, left); x < Math.Min(width, right); x++)
        {
            var dx = Math.Max(0, Math.Abs(x + 0.5 - (left + right) / 2.0) - (right - left) / 2.0 + radius);
            var dy = Math.Max(0, Math.Abs(y + 0.5 - (top + bottom) / 2.0) - (bottom - top) / 2.0 + radius);
            var coverage = Math.Clamp(radius + 0.5 - Math.Sqrt(dx * dx + dy * dy), 0, 1);
            var alpha = (uint)Math.Round((colour >> 24) * coverage);
            uint Channel(int shift) => (((colour >> shift) & 255) * alpha + 127) / 255;
            var source = (alpha << 24) | (Channel(16) << 16) | (Channel(8) << 8) | Channel(0);
            Blitter.Blend(ref destination[y * pitch + x], source);
        }
    }

    private bool TryStartDrag(Rect panel, AudioEndpoint endpoint, int x, int y)
    {
        var track = SliderTrackRect(panel, SliderIndex(endpoint));
        var hitTrack = new Rect(track.X - 8, track.Y - 8, track.W + 16, track.H + 16);
        if (!hitTrack.Contains(x, y))
        {
            return false;
        }

        lock (_volumeGate)
        {
            _dragging = endpoint;
        }

        SetSliderFromX(endpoint, x, track);
        return true;
    }

    private void SetSliderFromX(AudioEndpoint endpoint, int x, Rect track)
    {
        var percent = Math.Clamp((int)Math.Round((x - track.X) * 100d / Math.Max(1, track.W - 1)), 0, 100);
        // A refresh that reads during the write must finish before this
        // update or be rejected by its generation check.
        _volume.SetPercent(endpoint, percent);
        lock (_volumeGate)
        {
            var index = SliderIndex(endpoint);
            _levelGenerations[index]++;
            _levels[index] = _levels[index] with { Percent = percent };
        }
    }

    private void Activate(int index)
    {
        switch (index)
        {
            case 0:
                _systemActions.LogOut();
                break;
            case 1:
                _systemActions.Restart();
                break;
            case 2:
                _systemActions.ShutDown();
                break;
        }
    }
}
