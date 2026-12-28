namespace Atomic.Piano;

/// <summary>
/// An exercise is a sequence of steps. Each step is one or more notes to be
/// played together: a single note for ordinary melodies, or two or more
/// notes for an exercise in harmony.
/// </summary>
internal sealed record Exercise(string Name, IReadOnlyList<IReadOnlyList<PianoNote>> Steps, MidiRoll? Roll = null,
    IReadOnlyList<MidiPracticeStep>? MidiSteps = null)
{
    public const int MaxSteps = 256;
    public const int MaxNotesPerStep = 4;

    public static IReadOnlyList<Exercise> Presets { get; } =
    [
        Preset("First five notes", "C4 D4 E4 F4 G4 F4 E4 D4 C4"),
        Preset("C major scale", "C4 D4 E4 F4 G4 A4 B4 C5 B4 A4 G4 F4 E4 D4 C4"),
        Preset("Black keys", "C#4 D#4 F#4 G#4 A#4 G#4 F#4 D#4 C#4"),
        Preset("Left-hand notes", "C3 D3 E3 F3 G3 F3 E3 D3 C3"),
        Preset("Twinkle, Twinkle", "C4 C4 G4 G4 A4 A4 G4 F4 F4 E4 E4 D4 D4 C4 G4 G4 F4 F4 E4 E4 D4 G4 G4 F4 F4 E4 E4 D4 C4 C4 G4 G4 A4 A4 G4 F4 F4 E4 E4 D4 D4 C4"),
        // The same Twinkle, Twinkle melody harmonised in thirds.
        Preset("Twinkle, Twinkle (two-note harmony)", """
            [A3+C4] [A3+C4] [E4+G4] [E4+G4] [F4+A4] [F4+A4] [E4+G4]
            [D4+F4] [D4+F4] [C4+E4] [C4+E4] [B3+D4] [B3+D4] [A3+C4]
            [E4+G4] [E4+G4] [D4+F4] [D4+F4] [C4+E4] [C4+E4] [B3+D4]
            [E4+G4] [E4+G4] [D4+F4] [D4+F4] [C4+E4] [C4+E4] [B3+D4]
            [A3+C4] [A3+C4] [E4+G4] [E4+G4] [F4+A4] [F4+A4] [E4+G4]
            [D4+F4] [D4+F4] [C4+E4] [C4+E4] [B3+D4] [B3+D4] [A3+C4]
            """),
    ];

    private static Exercise Preset(string name, string text) =>
        TryParse(text, out var exercise, out _) ? exercise! with { Name = name } : throw new InvalidOperationException(name);

    public static string FormatStep(IReadOnlyList<PianoNote> step) => string.Join(" + ", step);

    /// <summary>
    /// Parses a sequence of steps. Steps are separated by spaces or commas.
    /// Chords join their notes with <c>+</c>, optionally in brackets, for
    /// example <c>C4 [E4+G4] [A3 C4]</c>.
    /// </summary>
    public static bool TryParse(string text, out Exercise? exercise, out string? error)
    {
        exercise = null;
        error = null;
        var steps = new List<IReadOnlyList<PianoNote>>();
        var i = 0;
        while (true)
        {
            while (i < text.Length && (char.IsWhiteSpace(text[i]) || text[i] == ','))
                i++;
            if (i >= text.Length)
                break;
            string token;
            if (text[i] == '[')
            {
                var close = text.IndexOf(']', i);
                if (close < 0)
                {
                    error = "A chord is missing its closing bracket. Use notes such as C4 or [C4+E4+G4].";
                    return false;
                }
                token = text[(i + 1)..close];
                i = close + 1;
            }
            else
            {
                var start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != ',')
                    i++;
                token = text[start..i];
            }

            if (!TryParseStep(token, steps.Count + 1, out var step, out error))
                return false;
            steps.Add(step);
            if (steps.Count > MaxSteps)
            {
                error = $"Enter no more than {MaxSteps} steps.";
                return false;
            }
        }

        if (steps.Count == 0)
        {
            error = "Enter at least one note, such as C4.";
            return false;
        }
        exercise = new("Custom sequence", steps);
        return true;
    }

    private static bool TryParseStep(string token, int stepNumber, out IReadOnlyList<PianoNote> step, out string? error)
    {
        step = [];
        error = null;
        var parts = token.Split('+');
        if (parts.Length > MaxNotesPerStep)
        {
            error = $"Step {stepNumber} has too many notes. Play up to {MaxNotesPerStep} notes together.";
            return false;
        }
        var notes = new List<PianoNote>();
        foreach (var part in parts)
        {
            if (string.IsNullOrWhiteSpace(part))
            {
                error = $"Step {stepNumber} is invalid. Use notes such as C4 or [C4+E4+G4].";
                return false;
            }
            // Bracketed chords may also separate notes with spaces or commas.
            foreach (var piece in part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                         .SelectMany(p => p.Split(',')))
            {
                if (!PianoNote.TryParse(piece, out var note))
                {
                    error = $"Step {stepNumber} is invalid. Use notes from A0 to C8, such as C4, F#4 or Bb4, joined with + for chords.";
                    return false;
                }
                if (notes.Contains(note))
                {
                    error = $"Step {stepNumber} repeats {note}. Each note in a chord should be different.";
                    return false;
                }
                notes.Add(note);
                if (notes.Count > MaxNotesPerStep)
                {
                    error = $"Step {stepNumber} has too many notes. Play up to {MaxNotesPerStep} notes together.";
                    return false;
                }
            }
        }
        if (notes.Count == 0)
        {
            error = $"Step {stepNumber} is empty. Use notes such as C4 or [C4+E4+G4].";
            return false;
        }
        notes.Sort((a, b) => a.Midi.CompareTo(b.Midi));
        step = notes;
        return true;
    }
}

internal sealed class Practice(Exercise exercise)
{
    public Exercise Exercise { get; } = exercise;
    public int Completed { get; private set; }
    public IReadOnlyList<PianoNote>? ExpectedStep =>
        Completed < Exercise.Steps.Count ? Exercise.Steps[Completed] : null;

    public Attempt? Play(IReadOnlyList<PianoNote> heard)
    {
        if (ExpectedStep is not { } expected)
            return null;
        var heardSorted = heard.Distinct().OrderBy(note => note.Midi).ToArray();
        var correct = heardSorted.SequenceEqual(expected);
        if (correct)
            Completed++;
        return new Attempt(heardSorted, expected, correct);
    }

    public (int Current, int Total) StepCounter(int? seekStep, int? playbackStep)
    {
        var total = Exercise.Steps.Count;
        var step = seekStep ?? playbackStep ?? Completed;
        return (Math.Min(step + 1, total), total);
    }

    public void Restart() => Completed = 0;

    public void Seek(int step) => Completed = Math.Clamp(step, 0, Exercise.Steps.Count - 1);
}

internal sealed record Attempt(IReadOnlyList<PianoNote> Heard, IReadOnlyList<PianoNote> Expected, bool Correct)
{
    public IReadOnlyList<PianoNote> Missing =>
        Expected.Where(note => !Heard.Contains(note)).ToArray();

    public IReadOnlyList<PianoNote> Extra =>
        Heard.Where(note => !Expected.Contains(note)).ToArray();
}
