namespace Atomic.Piano;

internal sealed record PreviewFrame(int Step, double SongSeconds, IReadOnlyList<PianoNote> Sounding, bool Playing);

/// <summary>Advances a preview in output frames. GTK only reads the latest published frame.</summary>
internal sealed class PreviewPlayback(ExercisePreview sequence, PlaybackSpeed speed)
{
    private readonly PlaybackClock clock = new(speed);
    private PreviewFrame frame = new(sequence.CurrentStep, sequence.StartSeconds, [], true);
    private long frames;
    public PreviewFrame Frame => Volatile.Read(ref frame);

    private double Elapsed => (double)frames / PianoVoiceMixer.SampleRate;

    public void ChangeSpeed(PlaybackSpeed speed) => clock.ChangeSpeed(speed, Elapsed);

    public bool AdvanceBlock(Action<PianoNote, bool> playKey)
    {
        var seconds = clock.At(Elapsed);
        var playing = sequence.Advance(seconds, playKey);
        Volatile.Write(ref frame, new(sequence.CurrentStep, sequence.StartSeconds + seconds, sequence.Sounding, playing));
        frames += PianoVoiceMixer.BlockSize;
        return playing;
    }

    public void Stop(Action<PianoNote, bool> playKey)
    {
        sequence.Stop(playKey);
        Volatile.Write(ref frame, Frame with { Sounding = [], Playing = false });
    }
}
