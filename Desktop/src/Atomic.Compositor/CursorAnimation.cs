namespace Atomic.Desktop.Compositor;

/// <summary>An Xcursor animation at one native nominal size, in TOC order.</summary>
internal sealed class CursorAnimation
{
    private readonly (CursorBitmap Bitmap, uint Delay)[] _frames;
    private readonly long _duration;

    internal CursorAnimation((CursorBitmap Bitmap, uint Delay)[] frames)
    {
        _frames = frames;
        _duration = frames.Sum(frame => (long)Math.Max(1u, frame.Delay));

        // Damage covers all frames: Xcursor allows different hotspots and
        // dimensions even when the nominal size is the same.
        var x = frames.Min(frame => -frame.Bitmap.HotspotX);
        var y = frames.Min(frame => -frame.Bitmap.HotspotY);
        var right = frames.Max(frame => frame.Bitmap.Width - frame.Bitmap.HotspotX);
        var bottom = frames.Max(frame => frame.Bitmap.Height - frame.Bitmap.HotspotY);
        Bounds = (x, y, right - x, bottom - y);
    }

    internal (int X, int Y, int Width, int Height) Bounds { get; }

    internal CursorBitmap FrameAt(long elapsedMilliseconds)
    {
        var remaining = elapsedMilliseconds % _duration;
        if (remaining < 0)
        {
            remaining += _duration;
        }

        foreach (var (bitmap, delay) in _frames)
        {
            remaining -= Math.Max(1u, delay);
            if (remaining < 0)
            {
                return bitmap;
            }
        }

        return _frames[0].Bitmap;
    }
}
