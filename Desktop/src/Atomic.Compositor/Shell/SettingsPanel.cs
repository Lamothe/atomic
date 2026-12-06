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
    private const int SliderSectionHeight = 36;
    private const int AudioIconSize = 18;
    private const int AudioButtonSize = 26;
    private const int AudioGap = 12;
    private const int TrackHeight = 6;
    private const int SliderCount = 2;
    private const int ActionGap = 6;
    private const int ActionHeight = 56;
    private const int LabelEm = 12;
    private const int SliderLabelEm = 13;
    private const int ReloadFeedbackMilliseconds = 450;
    private const int ReopenedModules = -2;

    private static readonly (string Label, PowerGlyph Glyph)[] Actions =
    [
        ("Log Out", PowerGlyph.LogOut),
        ("Restart", PowerGlyph.Restart),
        ("Shut Down", PowerGlyph.ShutDown),
    ];

    private readonly ISystemActions _systemActions;
    private readonly IVolumeControl _volume;
    private readonly AudioDevicePicker _outputDevices;
    private readonly AudioDevicePicker _inputDevices;
    private readonly bool _fillWidth;
    private readonly object _volumeGate = new();
    private readonly AudioLevel[] _levels = [new(50, false), new(50, false)];
    private readonly long[] _levelGenerations = new long[SliderCount];
    private AudioEndpoint? _dragging;
    private readonly Queue<(AudioEndpoint Endpoint, VolumeShortcut Shortcut, Action<AudioLevel>? ShowLevel)> _volumeShortcuts = new();
    private bool _processingVolumeShortcuts;

    public ResolutionPicker? Resolution { get; set; }

    public Action? Dirty { get; set; }
    public TaskbarModuleControls? Modules { get; set; }

    private volatile bool _modulesOpen;
    private volatile int _pressedReload = -1;
    private ReloadFeedback? _reloadFeedback;
    public bool ModulesOpen => _modulesOpen;

    internal SettingsPanel(ISystemActions systemActions, IVolumeControl volume, bool fillWidth = false)
    {
        _systemActions = systemActions;
        _volume = volume;
        _fillWidth = fillWidth;
        _outputDevices = new AudioDevicePicker(volume, AudioEndpoint.Output,
            () => RefreshDeviceLevel(AudioEndpoint.Output), () => Dirty?.Invoke());
        _inputDevices = new AudioDevicePicker(volume, AudioEndpoint.Input,
            () => RefreshDeviceLevel(AudioEndpoint.Input), () => Dirty?.Invoke());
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
        var input = _volume.ReadLevel(AudioEndpoint.Input);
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
            if (IsOpen)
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
        _inputDevices.SetActive(true);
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
        CloseModules();
        _outputDevices.SetActive(false);
        _inputDevices.SetActive(false);
        if (Resolution is { } resolution) { resolution.IsOpen = false; }
        lock (_volumeGate)
        {
            _dragging = null;
        }
    }

    public void OpenModules()
    {
        if (!IsOpen)
        {
            Toggle();
        }
        _modulesOpen = true;
        // A settings module can reload itself and reopen this view on a new
        // panel instance. The next paint identifies the button under the pointer.
        ShowReloadFeedback(ReopenedModules);
    }

    private void CloseModules()
    {
        _modulesOpen = false;
        _pressedReload = -1;
        Volatile.Write(ref _reloadFeedback, null);
    }

    public bool HandleKey(ushort key)
    {
        if (IsOpen && key == InputConstants.KeyEsc)
        {
            if (_modulesOpen)
            {
                CloseModules();
            }
            else if (Resolution is { IsOpen: true } resolution)
            {
                resolution.IsOpen = false;
            }
            else if (!_outputDevices.Back() && !_inputDevices.Back())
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
        var width = _fillWidth && clock == default ? outputWidth : Math.Min(PanelWidth, outputWidth);
        var detailHeight = _modulesOpen ? ModulePicker.Height(Modules?.Choices.Count ?? 0) :
            Resolution is { IsOpen: true } resolution ? resolution.Height : _outputDevices.PanelHeight ?? _inputDevices.PanelHeight;
        var selectors = (Resolution is null ? 0 : 1) + (Modules is null ? 0 : 1);
        var height = detailHeight ?? (PanelPad * 2) + AudioSectionHeight + PanelGap +
            selectors * (SettingsSelector.Height + PanelGap) + (InDashboard ? 0 : ActionHeight);
        return new Rect(Math.Clamp(clock.X + clock.W - width, 0, Math.Max(0, outputWidth - width)),
            Math.Max(0, outputHeight - Shell.BarHeight - PanelGap - height), width, height);
    }

    /// <summary>One slider section: its label, track and the gap below it.</summary>
    private static int AudioSectionHeight => SliderSectionHeight * SliderCount;

    internal Rect VolumeTrackRect(Rect panel) => SliderTrackRect(panel, 0);

    internal Rect MicrophoneTrackRect(Rect panel) => SliderTrackRect(panel, 1);

    internal static Rect AudioButtonRect(Rect panel, AudioEndpoint endpoint)
    {
        var index = SliderIndex(endpoint);
        return new Rect(panel.X + PanelPad + (AudioIconSize - AudioButtonSize) / 2,
            panel.Y + PanelPad + index * SliderSectionHeight + (SliderSectionHeight - AudioButtonSize) / 2,
            AudioButtonSize, AudioButtonSize);
    }

    internal static Rect DeviceButtonRect(Rect panel, AudioEndpoint endpoint) => AudioButtonRect(panel, endpoint) with
    {
        X = panel.X + panel.W - PanelPad - AudioButtonSize,
    };

    private const int DeviceButtonSpace = AudioButtonSize + AudioGap;

    private static Rect SliderTrackRect(Rect panel, int index)
    {
        var left = PanelPad + AudioIconSize + AudioGap;
        var right = PanelPad + ShellText.Measure("100%", SliderLabelEm).Width + AudioGap + DeviceButtonSpace;
        return new Rect(panel.X + left,
            panel.Y + PanelPad + (index * SliderSectionHeight) + (SliderSectionHeight - TrackHeight) / 2,
            Math.Max(0, panel.W - left - right), TrackHeight);
    }

    internal static Rect ActionRect(Rect panel, int index, bool showResolution = false, bool showModules = false)
    {
        var innerWidth = Math.Max(0, panel.W - (2 * PanelPad) - (2 * ActionGap));
        var left = innerWidth * index / Actions.Length;
        var right = innerWidth * (index + 1) / Actions.Length;
        var row = showModules ? NextSelector(ModulesRow(panel, showResolution)) :
            showResolution ? NextSelector(ResolutionRow(panel)) : ResolutionRow(panel);
        return new Rect(panel.X + PanelPad + left + (index * ActionGap),
            row.Y, right - left, ActionHeight);
    }

    private static Rect ResolutionRow(Rect panel) => new(panel.X + PanelPad,
        panel.Y + PanelPad + AudioSectionHeight + PanelGap, Math.Max(0, panel.W - (2 * PanelPad)), SettingsSelector.Height);

    internal static Rect ModulesRow(Rect panel, bool showResolution) =>
        showResolution ? NextSelector(ResolutionRow(panel)) : ResolutionRow(panel);

    private static Rect NextSelector(Rect row) => row with { Y = row.Y + row.H + PanelGap };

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

        if (_modulesOpen && Modules is { } modules)
        {
            if (pressed && ModulePicker.Back(panel).Contains(x, y))
            {
                CloseModules();
                Dirty?.Invoke();
            }
            else if (pressed && ModulePicker.HitReload(panel, x, y, modules.Choices.Count) is var index && index >= 0)
            {
                Volatile.Write(ref _reloadFeedback, null);
                _pressedReload = index;
                Dirty?.Invoke();
                try
                {
                    modules.Choices[index].Reload();
                }
                finally
                {
                    if (_modulesOpen)
                    {
                        ShowReloadFeedback(index);
                    }
                }
            }
            return true;
        }

        if (Resolution is { IsOpen: true } picker)
        {
            if (pressed) { picker.Press(panel, y); Dirty?.Invoke(); }
            return true;
        }

        if (pressed && (_outputDevices.HandlePress(panel, x, y) || _inputDevices.HandlePress(panel, x, y)))
        {
            Dirty?.Invoke();
            return true;
        }

        if (pressed && Resolution is { } modes && ResolutionRow(panel).Contains(x, y))
        {
            modes.IsOpen = true;
            Dirty?.Invoke();
            return true;
        }

        if (pressed && Modules is not null && ModulesRow(panel, Resolution is not null).Contains(x, y))
        {
            PointerReleased();
            _modulesOpen = true;
            Dirty?.Invoke();
            return true;
        }

        if (pressed && (TryShowDevices(panel, AudioEndpoint.Output, _outputDevices, x, y) ||
            TryShowDevices(panel, AudioEndpoint.Input, _inputDevices, x, y)))
        {
            return true;
        }

        if (pressed && (TryToggleMute(panel, AudioEndpoint.Output, x, y) ||
            TryToggleMute(panel, AudioEndpoint.Input, x, y)))
        {
            return true;
        }

        if (pressed && TryStartDrag(panel, AudioEndpoint.Output, x, y))
        {
            return true;
        }

        if (pressed && TryStartDrag(panel, AudioEndpoint.Input, x, y))
        {
            return true;
        }

        if (pressed)
        {
            PointerReleased();
            for (var index = 0; !InDashboard && index < Actions.Length; index++)
            {
                if (ActionRect(panel, index, Resolution is not null, Modules is not null).Contains(x, y))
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

        if (_pressedReload >= 0)
        {
            _pressedReload = -1;
            Dirty?.Invoke();
        }
    }

    private void ShowReloadFeedback(int index)
    {
        var feedback = new ReloadFeedback(index);
        Volatile.Write(ref _reloadFeedback, feedback);
        Dirty?.Invoke();
        _ = ClearReloadFeedbackAfterDelay(feedback);
    }

    private async Task ClearReloadFeedbackAfterDelay(ReloadFeedback feedback)
    {
        await Task.Delay(ReloadFeedbackMilliseconds).ConfigureAwait(false);
        if (Interlocked.CompareExchange(ref _reloadFeedback, null, feedback) == feedback)
        {
            Dirty?.Invoke();
        }
    }

    private sealed class ReloadFeedback(int index)
    {
        internal int Index = index;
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
            SetSliderFromX(endpoint, x, SliderTrackRect(panel, SliderIndex(endpoint)));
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

        DrawControls(pixels, stride, scale, panel, pointer, SettingsPalette.Dark);
    }

    public void DrawControls(Span<byte> pixels, int stride, int scale, Rect panel, (int X, int Y)? pointer) =>
        DrawControls(pixels, stride, scale, panel, pointer, SettingsPalette.Glass);

    private void DrawControls(Span<byte> pixels, int stride, int scale, Rect panel, (int X, int Y)? pointer, SettingsPalette palette)
    {
        var clipW = stride / 4;
        var clipH = pixels.Length / stride;
        if (_modulesOpen && Modules is { } modules)
        {
            var feedback = Volatile.Read(ref _reloadFeedback);
            if (feedback is not null && Volatile.Read(ref feedback.Index) == ReopenedModules)
            {
                var hovered = pointer is { } point ? ModulePicker.HitReload(panel, point.X, point.Y, modules.Choices.Count) : -1;
                Interlocked.CompareExchange(ref feedback.Index, hovered, ReopenedModules);
            }
            var completed = feedback is null ? -1 : Volatile.Read(ref feedback.Index);
            ModulePicker.Draw(pixels, clipW, clipH, stride, scale, panel, pointer, modules, palette, _pressedReload, completed);
            return;
        }

        if (Resolution is { IsOpen: true } picker)
        {
            picker.Draw(pixels, clipW, clipH, stride, scale, panel);
            return;
        }

        var devicePicker = _outputDevices.PanelHeight.HasValue ? _outputDevices :
            _inputDevices.PanelHeight.HasValue ? _inputDevices : null;
        if (devicePicker is not null)
        {
            devicePicker.DrawChoices(pixels, clipW, clipH, stride, scale, panel, pointer, palette);
            return;
        }

        DrawSlider(pixels, clipW, clipH, stride, scale, panel, AudioEndpoint.Output, pointer, palette);
        DrawSlider(pixels, clipW, clipH, stride, scale, panel, AudioEndpoint.Input, pointer, palette);
        if (Resolution is { } modes)
        {
            SettingsSelector.Draw(pixels, clipW, clipH, stride, scale, ResolutionRow(panel), pointer,
                "Resolution", modes.Summary, palette);
        }
        if (Modules is not null)
        {
            SettingsSelector.Draw(pixels, clipW, clipH, stride, scale, ModulesRow(panel, Resolution is not null), pointer,
                "Modules", Modules.HasChoices ? "Taskbar and dashboard" : Modules.Selected.Label, palette);
        }

        for (var index = 0; !InDashboard && index < Actions.Length; index++)
        {
            var button = ActionRect(panel, index, Resolution is not null, Modules is not null);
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
        if (!DeviceButtonRect(panel, endpoint).Contains(x, y))
        {
            return false;
        }

        PointerReleased();
        picker.Show();
        Dirty?.Invoke();
        return true;
    }

    private bool TryToggleMute(Rect panel, AudioEndpoint endpoint, int x, int y)
    {
        if (!AudioButtonRect(panel, endpoint).Contains(x, y))
        {
            return false;
        }

        PointerReleased();
        QueueVolumeShortcut(endpoint, VolumeShortcut.ToggleMute);
        return true;
    }

    private void DrawSlider(Span<byte> pixels, int clipW, int clipH, int stride, int scale,
        Rect panel, AudioEndpoint endpoint, (int X, int Y)? pointer, SettingsPalette palette)
    {
        var (percent, muted) = Level(endpoint);
        var track = SliderTrackRect(panel, SliderIndex(endpoint));
        var button = AudioButtonRect(panel, endpoint);
        var centreY = track.Y + (track.H / 2);
        var glyph = endpoint == AudioEndpoint.Output
            ? muted ? PowerGlyph.SpeakerMuted : PowerGlyph.Speaker
            : muted ? PowerGlyph.MicrophoneMuted : PowerGlyph.Microphone;
        var hovered = pointer is { } point && button.Contains(point.X, point.Y);
        SettingsPalette.Fill(pixels, clipW, clipH, stride, button, 8, hovered ? palette.Hover : palette.Control, scale);
        PowerIcons.Draw(pixels, clipW, clipH, stride, glyph,
            button.X + button.W / 2, centreY, muted ? palette.Secondary : palette.Text, scale, AudioIconSize);

        var percentText = $"{percent}%";
        var percentWidth = ShellText.Measure(percentText, SliderLabelEm).Width;
        var textY = centreY - (ShellText.LineHeight(SliderLabelEm) / 2);
        ShellText.DrawText(pixels, clipW, clipH, stride, percentText,
            (panel.X + panel.W - PanelPad - DeviceButtonSpace - percentWidth) * scale, textY * scale, palette.Secondary, SliderLabelEm, scale);

        var devices = DeviceButtonRect(panel, endpoint);
        var devicesHovered = pointer is { } location && devices.Contains(location.X, location.Y);
        SettingsPalette.Fill(pixels, clipW, clipH, stride, devices, 8, devicesHovered ? palette.Hover : palette.Control, scale);
        PowerIcons.Draw(pixels, clipW, clipH, stride, PowerGlyph.ChevronRight,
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

internal readonly record struct SettingsPalette(uint Text, uint Secondary, uint Control, uint Hover,
    uint Selected, uint Accent, uint Track, uint Button)
{
    internal static SettingsPalette Glass { get; } = new(
        0xFFFFFFFF, 0xFFD4CED0, 0x16FFFFFF, 0x2DFFFFFF, 0x3897C9F4, 0xFF90BCE5, 0xFF84848B, 0x27FFFFFF);
    internal static SettingsPalette Dark { get; } = new(
        Chrome.PanelText, Chrome.PanelSecondaryText, Chrome.PanelControlBackground, 0xFF42424A,
        0xFF273B54, Chrome.AccentBlue, 0xFF54545D, 0xFF393B44);

    internal static void Fill(Span<byte> pixels, int width, int height, int stride, Rect bounds, int radius, uint colour, int scale)
    {
        if (colour >> 24 == 255)
        {
            Chrome.FillRoundedRect(pixels, width, height, stride, bounds, radius, colour, scale);
        }
        else
        {
            Chrome.BlendRoundedRect(pixels, stride, bounds, radius, colour, scale, DamageRect.For(width, height));
        }
    }
}
