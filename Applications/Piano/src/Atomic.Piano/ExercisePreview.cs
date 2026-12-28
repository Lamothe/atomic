namespace Atomic.Piano;

internal readonly record struct HeldPreviewNote(PianoNote Note, int Step, int KeyIndex);

/// <summary>Plays only the notes in the selected exercise, independently of its practice position.</summary>
internal sealed class ExercisePreview
{
    private const double PracticeBeat = RollTimeline.PracticeBeat;
    private readonly record struct KeyEvent(double Seconds, HeldPreviewNote Key, byte Velocity);
    private readonly KeyEvent[] events;
    private readonly double[] steps;
    private readonly Dictionary<PianoNote, HeldPreviewNote> held = [];
    private readonly int firstStep;
    private int eventIndex;
    private int stepIndex;

    public ExercisePreview(Exercise exercise, int startStep = 0)
    {
        firstStep = Math.Clamp(startStep, 0, exercise.Steps.Count - 1);
        steps = new double[exercise.Steps.Count - firstStep];
        var sequence = new List<KeyEvent>();
        var midi = exercise.MidiSteps;
        var origin = midi?[firstStep].Seconds ?? 0;
        StartSeconds = midi is not null ? origin - midi[0].Seconds : firstStep * PracticeBeat;
        for (var i = 0; i < steps.Length; i++)
        {
            var step = i + firstStep;
            steps[i] = midi is not null ? midi[step].Seconds - origin : i * PracticeBeat;
            for (var key = 0; key < exercise.Steps[step].Count; key++)
            {
                var note = exercise.Steps[step][key];
                var start = steps[i] + (midi?[step].Offsets[key] ?? 0);
                var length = Math.Max(0.001, midi?[step].Lengths[key] ?? PracticeBeat * 0.8);
                var strike = new HeldPreviewNote(note, step, key);
                sequence.Add(new(start, strike, midi?[step].Velocities[key] ?? 80));
                sequence.Add(new(start + length, strike, 0));
            }
        }
        events = sequence.OrderBy(e => e.Seconds).ThenBy(e => e.Velocity != 0).ToArray(); // Note-off before note-on at the same time.
    }

    public IReadOnlyList<HeldPreviewNote> Held => held.Values.ToArray();
    public int CurrentStep => firstStep + stepIndex;
    public double StartSeconds { get; }

    public bool Advance(double seconds, Action<PianoNote, byte> playKey)
    {
        while (eventIndex < events.Length && events[eventIndex].Seconds <= seconds)
        {
            var e = events[eventIndex++];
            if (e.Velocity != 0)
            {
                held[e.Key.Note] = e.Key;
                playKey(e.Key.Note, e.Velocity);
            }
            else if (held.TryGetValue(e.Key.Note, out var latest) && latest == e.Key)
            {
                held.Remove(e.Key.Note);
                playKey(e.Key.Note, 0);
            }
        }
        if (eventIndex == events.Length)
            return false;

        while (stepIndex + 1 < steps.Length && steps[stepIndex + 1] <= seconds)
            stepIndex++;
        return true;
    }

    public void Stop(Action<PianoNote, byte> playKey)
    {
        foreach (var key in held.Keys)
            playKey(key, 0);
        held.Clear();
        eventIndex = events.Length;
    }
}
