namespace Atomic.Piano;

internal sealed record PreviewFrame(int Step, double SongSeconds, IReadOnlyList<PianoNote> Sounding, bool Playing);

/// <summary>Advances a preview on the chosen output clock. GTK only reads the published state.</summary>
internal sealed class PreviewPlayback(ExercisePreview sequence, PlaybackSpeed speed)
{
    private readonly PlaybackClock clock = new(speed);
    private PreviewFrame frame = new(sequence.CurrentStep, sequence.StartSeconds, [], true);
    private long frames;
    private string? outputDevice;
    private string? error;
    public string? OutputDevice => Volatile.Read(ref outputDevice);
    public string? Error => Volatile.Read(ref error);
    public PreviewFrame Frame => Volatile.Read(ref frame);

    private double Elapsed => (double)frames / PianoVoiceMixer.SampleRate;

    public void UseExternalOutput(string name) => Volatile.Write(ref outputDevice, name);

    public void ChangeSpeed(PlaybackSpeed speed, double? elapsed = null) => clock.ChangeSpeed(speed, elapsed ?? Elapsed);

    public bool AdvanceBlock(Action<PianoNote, byte> playKey)
    {
        var playing = AdvanceAt(Elapsed, playKey);
        frames += PianoVoiceMixer.BlockSize;
        return playing;
    }

    public bool AdvanceAt(double elapsed, Action<PianoNote, byte> playKey)
    {
        var seconds = clock.At(elapsed);
        var playing = sequence.Advance(seconds, playKey);
        Volatile.Write(ref frame, new(sequence.CurrentStep, sequence.StartSeconds + seconds, sequence.Sounding, playing));
        return playing;
    }

    public void Fail(string message)
    {
        Volatile.Write(ref error, message);
        Stop((_, _) => { });
    }

    public void Stop(Action<PianoNote, byte> playKey)
    {
        sequence.Stop(playKey);
        Volatile.Write(ref frame, Frame with { Sounding = [], Playing = false });
    }
}
