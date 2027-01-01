#if ATOMIC_TASKBAR
using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.Taskbar;
#else
namespace Atomic.Desktop.Compositor;
#endif

internal sealed class TaskbarImplementation : ITaskbarModule
{
    private readonly TaskbarIcons _icons;
    private readonly TaskbarWeather _weather;
    private readonly TaskbarHoverAnimation _hover = new();
    private ISettingsPanel? _settings;
    private int _hoverFramePending;

    // The host wires the panel's redraw callback to the scene for this module generation.
    public TaskbarImplementation()
    {
        _weather = new TaskbarWeather();
        _weather.Dirty = () => _settings?.Dirty?.Invoke();
        _icons = new(redrawPinned: () => _settings?.Dirty?.Invoke());
    }

    public string ClockString()
    {
        // Scanout checks the clock periodically even when the dock is hidden.
        if (_settings?.Dirty is not null) _ = _weather.RefreshAsync();
        return Bar.ClockString();
    }

    internal Func<long> Now { get; set; } = () => Environment.TickCount64;

    public BarLayout ComputeLayout(int width, int height, string clock, IReadOnlyList<BarTask> tasks,
        IReadOnlyList<PinnedLauncher> pinned) => Bar.ComputeLayout(width, height, clock, tasks, pinned, _weather.Tile, showVolume: true);

    public void Draw(Span<byte> pixels, int width, int height, int stride, int scale, BarLayout layout,
        string clock, SurfaceHandler? focused, (int X, int Y)? pointer, int pressedPin, FrostedGlass glass)
    {
        _hover.BeginFrame(Now());
        Bar.Draw(pixels, width, height, stride, scale, layout, clock, focused, pointer, pressedPin, glass, _icons, _hover);
        if (_hover.EndFrame() && Interlocked.Exchange(ref _hoverFramePending, 1) == 0)
        {
            _ = RequestHoverFrame();
        }
    }

    private async Task RequestHoverFrame()
    {
        await Task.Delay(16).ConfigureAwait(false);
        Volatile.Write(ref _hoverFramePending, 0);
        _settings?.Dirty?.Invoke();
    }

    public ISettingsPanel CreateSettings(ISystemActions systemActions, IVolumeControl volume) =>
        _settings = new SettingsPanel(systemActions, volume);

    public IVolumePopupRenderer CreateVolumePopupRenderer() => new VolumePopupRenderer();
}

internal sealed class TaskbarHoverAnimation
{
    private const double DurationMs = 140;
    private const int ExitMargin = 3;
    private readonly Dictionary<object, Transition> _transitions = new(ReferenceEqualityComparer.Instance);
    private long _now;
    private bool _moving;

    internal void BeginFrame(long now)
    {
        _now = now;
        _moving = false;
    }

    internal double Zoom(object icon, Rect cell, (int X, int Y)? pointer)
    {
        _transitions.TryGetValue(icon, out var transition);
        // Keep an active zoom through small pointer movements across the cell edge.
        var margin = transition?.Hovered == true ? ExitMargin : 0;
        var hoverBounds = new Rect(cell.X - margin, cell.Y - margin, cell.W + 2 * margin, cell.H + 2 * margin);
        var hovered = pointer is { } point && hoverBounds.Contains(point.X, point.Y);
        if (transition is null)
        {
            if (!hovered)
            {
                return 0;
            }

            transition = new Transition(_now);
            _transitions.Add(icon, transition);
        }

        var target = transition.Hovered ? 1d : 0d;
        var elapsed = Math.Min(1, (_now - transition.Started) / DurationMs);
        var eased = elapsed * elapsed * (3 - 2 * elapsed);
        var current = transition.From + (target - transition.From) * eased;
        if (hovered != transition.Hovered)
        {
            transition.Hovered = hovered;
            transition.Started = _now;
            transition.From = current;
        }

        transition.Seen = true;
        _moving |= current != (hovered ? 1d : 0d);
        return current;
    }

    internal bool EndFrame()
    {
        foreach (var (icon, transition) in _transitions)
        {
            if (!transition.Seen || (!transition.Hovered && _now - transition.Started >= DurationMs))
            {
                _transitions.Remove(icon);
            }
            transition.Seen = false;
        }
        return _moving;
    }

    private sealed class Transition(long started)
    {
        internal long Started = started;
        internal double From;
        internal bool Hovered = true;
        internal bool Seen;
    }
}
