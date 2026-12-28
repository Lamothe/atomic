namespace Atomic.Piano;

internal readonly record struct RollBar(int Step, PianoNote Note, PianoHand Hand, double X, double Top, double Width, double Bottom, bool Held = false);

internal static class RollLayout
{
    public static double RowHeight(double strikeY) => Math.Clamp(strikeY / 8, 24, 68);

    public static void Arrange(List<RollBar> bars, IReadOnlyList<IReadOnlyList<PianoNote>> steps,
        IReadOnlyList<KeyBounds> keys, MidiRoll? roll, double position, double strikeY)
    {
        bars.Clear();
        var row = RowHeight(strikeY);
        var cursor = roll?.Position(position) ?? position;
        for (var step = Math.Max(0, (int)position); step < steps.Count; step++)
        {
            var bottom = strikeY - ((roll?.Positions[step] ?? step) - cursor) * row;
            if (bottom <= 0)
                break;
            for (var i = 0; i < steps[step].Count; i++)
            {
                var note = steps[step][i];
                var key = keys[note.Midi - PianoNote.Lowest];
                var width = Math.Max(1, key.Width * 0.79);
                var height = Math.Max(2, row * (roll?.Lengths[step][i] ?? 0.68));
                bars.Add(new(step, note, roll?.Hands[step][i] ?? PianoHand.Unknown, key.X + (key.Width - width) / 2,
                    bottom - height, width, bottom));
            }
        }
    }

    public static void ArrangePlayback(List<RollBar> bars, Exercise exercise, IReadOnlyList<KeyBounds> keys,
        PreviewFrame frame, double strikeY)
    {
        bars.Clear();
        var midi = exercise.MidiSteps;
        var origin = midi?[0].Seconds ?? 0;
        var stepTime = RollTimeline.PracticeBeat;
        var pixelsPerSecond = RowHeight(strikeY) / (midi is null ? stepTime : MidiRoll.SecondsPerRow);

        // Held bars can belong to earlier steps. Read just the still-held notes
        // instead of searching the entire preceding score on every frame.
        foreach (var key in frame.Held)
            if (key.Step < frame.Step)
                AddBar(key, StartTime(key.Step), held: true);

        for (var step = frame.Step; step < exercise.Steps.Count; step++)
        {
            var start = StartTime(step);
            if (strikeY - (start - frame.SongSeconds) * pixelsPerSecond <= 0)
                break;
            for (var i = 0; i < exercise.Steps[step].Count; i++)
            {
                var key = new HeldPreviewNote(exercise.Steps[step][i], step, i);
                var held = frame.Held.Contains(key);
                if (held || start + (midi?[step].Offsets[i] ?? 0) >= frame.SongSeconds)
                    AddBar(key, start, held);
            }
        }

        double StartTime(int step) => midi is not null ? midi[step].Seconds - origin : step * stepTime;

        void AddBar(HeldPreviewNote note, double start, bool held)
        {
            var step = midi?[note.Step];
            var onset = start + (step?.Offsets[note.KeyIndex] ?? 0);
            var bottom = strikeY - (onset - frame.SongSeconds) * pixelsPerSecond;
            var duration = Math.Max(0.001, step?.Lengths[note.KeyIndex] ?? stepTime * 0.8);
            var top = bottom - Math.Max(2, duration * pixelsPerSecond);
            if (top >= strikeY || bottom <= 0)
                return;
            var key = keys[note.Note.Midi - PianoNote.Lowest];
            var width = Math.Max(1, key.Width * 0.79);
            bars.Add(new(note.Step, note.Note, step?.Hands[note.KeyIndex] ?? PianoHand.Unknown,
                key.X + (key.Width - width) / 2, top, width, bottom, held));
        }
    }

    public static RollBar? Hit(IReadOnlyList<RollBar> bars, double x, double y, double strikeY)
    {
        if (y < 0 || y >= strikeY)
            return null;
        for (var i = bars.Count - 1; i >= 0; i--) // Match the drawing order where lanes overlap.
        {
            var bar = bars[i];
            if (x >= bar.X && x < bar.X + bar.Width && y >= bar.Top && y < bar.Bottom)
                return bar;
        }
        return null;
    }
}
