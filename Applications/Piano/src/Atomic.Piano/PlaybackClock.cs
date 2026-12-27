namespace Atomic.Piano;

internal enum PlaybackSpeed
{
    Full,
    Half,
    Quarter,
}

/// <summary>Maps a monotonic elapsed clock to song time without a jump when the speed changes.</summary>
internal sealed class PlaybackClock(PlaybackSpeed speed = PlaybackSpeed.Full)
{
    private double elapsedAnchor;
    private double songAnchor;
    private PlaybackSpeed speed = speed;

    public double At(double elapsed) => songAnchor + (elapsed - elapsedAnchor) * (speed switch
    {
        PlaybackSpeed.Half => 0.5,
        PlaybackSpeed.Quarter => 0.25,
        _ => 1,
    });

    public void ChangeSpeed(PlaybackSpeed value, double elapsed)
    {
        songAnchor = At(elapsed);
        elapsedAnchor = elapsed;
        speed = value;
    }
}
