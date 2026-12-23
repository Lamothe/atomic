namespace Atomic.Piano;

internal sealed record Exercise(string Name, IReadOnlyList<PianoNote> Notes)
{
    public const int MaxNotes = 256;

    public static IReadOnlyList<Exercise> Presets { get; } =
    [
        Preset("First five notes", "C4 D4 E4 F4 G4 F4 E4 D4 C4"),
        Preset("C major scale", "C4 D4 E4 F4 G4 A4 B4 C5 B4 A4 G4 F4 E4 D4 C4"),
        Preset("Black keys", "C#4 D#4 F#4 G#4 A#4 G#4 F#4 D#4 C#4"),
        Preset("Left-hand notes", "C3 D3 E3 F3 G3 F3 E3 D3 C3"),
        Preset("Twinkle, Twinkle", "C4 C4 G4 G4 A4 A4 G4 F4 F4 E4 E4 D4 D4 C4 G4 G4 F4 F4 E4 E4 D4 G4 G4 F4 F4 E4 E4 D4 C4 C4 G4 G4 A4 A4 G4 F4 F4 E4 E4 D4 D4 C4")
    ];

    private static Exercise Preset(string name, string text) =>
        TryParse(text, out var exercise, out _) ? exercise! with { Name = name } : throw new InvalidOperationException(name);

    public static bool TryParse(string text, out Exercise? exercise, out string? error)
    {
        exercise = null;
        var tokens = text.Replace(',', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        error = tokens.Length switch
        {
            0 => "Enter at least one note, such as C4.",
            > MaxNotes => $"Enter no more than {MaxNotes} notes.",
            _ => null
        };
        if (error is not null)
            return false;
        var notes = new PianoNote[tokens.Length];
        for (var i = 0; i < tokens.Length; i++)
        {
            if (!PianoNote.TryParse(tokens[i], out notes[i]))
            {
                error = $"Note {i + 1} is invalid. Use notes from A0 to C8, such as C4, F#4 or Bb4.";
                return false;
            }
        }
        exercise = new("Custom sequence", notes);
        return true;
    }
}

internal sealed class Practice(Exercise exercise)
{
    public Exercise Exercise { get; } = exercise;
    public int Completed { get; private set; }
    public PianoNote? Expected => Completed < Exercise.Notes.Count ? Exercise.Notes[Completed] : null;

    public Attempt? Play(PianoNote note)
    {
        if (Expected is not { } expected)
            return null;
        var correct = note == expected;
        if (correct)
            Completed++;
        return new(note, correct);
    }

    public void Restart() => Completed = 0;
}

internal readonly record struct Attempt(PianoNote Note, bool Correct);
