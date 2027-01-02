namespace Atomic.Desktop.Compositor;

/// <summary>Transient output volume feedback for the keyboard media controls.</summary>
internal sealed class VolumePopup
{
    internal const int VisibleMilliseconds = 1500;
    private readonly object _gate = new();
    private AudioLevel? _level;
    private long? _deadline;

    internal Func<long> Now { get; set; } = () => Environment.TickCount64;
    internal Action? Dirty { get; set; }

    internal void ShowPending()
    {
        bool wasVisible;
        lock (_gate)
        {
            var now = Now();
            wasVisible = _deadline > now;
            if (!wasVisible)
            {
                _level = null;
            }
            _deadline = now + VisibleMilliseconds;
        }
        if (!wasVisible)
        {
            Dirty?.Invoke();
        }
    }

    internal void Show(AudioLevel level)
    {
        lock (_gate)
        {
            _level = level;
            _deadline = Now() + VisibleMilliseconds;
        }
        Dirty?.Invoke();
    }

    internal TimeSpan? UntilExpiry()
    {
        lock (_gate)
        {
            return _deadline is { } deadline ? TimeSpan.FromMilliseconds(Math.Max(0, deadline - Now())) : null;
        }
    }

    internal void Expire()
    {
        lock (_gate)
        {
            if (_deadline is null || Now() < _deadline)
            {
                return;
            }
            _level = null;
            _deadline = null;
        }
        Dirty?.Invoke();
    }

    internal bool TryGetLevel(out AudioLevel? level)
    {
        lock (_gate)
        {
            level = _level;
            return _deadline is not null;
        }
    }
}
