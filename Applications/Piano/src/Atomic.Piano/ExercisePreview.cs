namespace Atomic.Piano;

/// <summary>Plays only the notes in the selected exercise, independently of its practice position.</summary>
internal sealed class ExercisePreview
{
    private const double PracticeBeat = RollTimeline.PracticeBeat;
    private readonly record struct KeyEvent(double Seconds, PianoNote Note, int Strike, bool Pressed);
    private readonly KeyEvent[] events;
    private readonly double[] steps;
    private readonly Dictionary<PianoNote, int> held = [];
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
        for (var i = 0; i < steps.Length; i++)
        {
            var step = i + firstStep;
            steps[i] = midi is not null ? midi[step].Seconds - origin : i * PracticeBeat;
            for (var key = 0; key < exercise.Steps[step].Count; key++)
            {
                var note = exercise.Steps[step][key];
                var start = steps[i] + (midi?[step].Offsets[key] ?? 0);
                var length = Math.Max(0.001, midi?[step].Lengths[key] ?? PracticeBeat * 0.8);
                var strike = sequence.Count;
                sequence.Add(new(start, note, strike, true));
                sequence.Add(new(start + length, note, strike, false));
            }
        }
        events = sequence.OrderBy(e => e.Seconds).ThenBy(e => e.Pressed).ToArray(); // Note-off before note-on at the same time.
    }

    public IReadOnlyList<PianoNote> Sounding => held.Keys.ToArray();
    public int CurrentStep => firstStep + stepIndex;
    public double StepPosition { get; private set; }

    public bool Advance(double seconds, Action<PianoNote, bool> playKey)
    {
        while (eventIndex < events.Length && events[eventIndex].Seconds <= seconds)
        {
            var e = events[eventIndex++];
            if (e.Pressed)
            {
                held[e.Note] = e.Strike;
                playKey(e.Note, true);
            }
            else if (held.TryGetValue(e.Note, out var latest) && latest == e.Strike)
            {
                held.Remove(e.Note);
                playKey(e.Note, false);
            }
        }
        if (eventIndex == events.Length)
            return false;

        while (stepIndex + 1 < steps.Length && steps[stepIndex + 1] <= seconds)
            stepIndex++;
        var next = stepIndex + 1 < steps.Length ? steps[stepIndex + 1] : Math.Max(steps[stepIndex] + PracticeBeat, events[^1].Seconds);
        StepPosition = CurrentStep + Math.Clamp((seconds - steps[stepIndex]) / (next - steps[stepIndex]), 0, 1);
        return true;
    }

    public void Stop(Action<PianoNote, bool> playKey)
    {
        foreach (var key in held.Keys)
            playKey(key, false);
        held.Clear();
        eventIndex = events.Length;
    }
}
