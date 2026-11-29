namespace Atomic.Desktop.Compositor;

/// <summary>A short, reversible transition sampled by the scanout clock.</summary>
internal struct ShellTransition
{
    private double _start;
    private long _startedAt;
    private int _duration;
    private bool _show;
    internal bool InProgress => _duration != 0;

    internal double Advance(long now, bool show, int duration)
    {
        var progress = Sample(now);
        if (_show != show)
        {
            _start = progress;
            _startedAt = now;
            _duration = Math.Max(1, (int)Math.Round(duration * Math.Abs((show ? 1 : 0) - progress)));
            _show = show;
        }

        return progress;
    }

    private double Sample(long now)
    {
        var end = _show ? 1 : 0;
        if (!InProgress || now - _startedAt >= _duration)
        {
            _duration = 0;
            return end;
        }

        var time = Math.Clamp((double)(now - _startedAt) / _duration, 0, 1);
        var eased = time * time * (3 - 2 * time);
        return _start + (end - _start) * eased;
    }
}
