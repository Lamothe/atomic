namespace Atomic.Piano;

internal sealed record MidiPart(string Label, IReadOnlyList<MidiStrike> Notes)
{
    public static IReadOnlyList<MidiPart> Choices(MidiDocument document)
    {
        var parts = new List<MidiPart>();
        var melodic = new List<MidiStrike>();
        var pianos = new List<MidiStrike>();
        for (var i = 0; i < document.Tracks.Count; i++)
        {
            var track = document.Tracks[i];
            var hand = PianoHandLabel.FromTrackName(track.Name);
            foreach (var channel in track.Notes.Where(n => n.Channel != 9).GroupBy(n => n.Channel).OrderBy(g => g.Key))
            {
                var notes = channel.Select(note => note with { Hand = hand }).ToArray();
                melodic.AddRange(notes);
                pianos.AddRange(notes.Where(n => n.Program < 8));
                if (notes.Any(InRange))
                {
                    var name = track.Name.Length > 0 ? $" — {track.Name}" : "";
                    parts.Add(new($"Track {i + 1} · Channel {channel.Key + 1}{name}", notes));
                }
            }
        }
        if (parts.Count <= 1)
            return parts;
        if (pianos.Count != melodic.Count)
            parts.Insert(0, new("All melodic parts", melodic));
        if (pianos.Any(InRange))
            parts.Insert(0, new("All piano parts", pianos));
        return parts;
    }

    public static bool InRange(MidiStrike note) => note.Key is >= PianoNote.Lowest and <= PianoNote.Highest;
}

internal sealed record MidiSong(Exercise Exercise, MidiMetadata Metadata, int Skipped, MidiBarNavigation? Bars)
{
    public const string Untitled = "Untitled song";

    public static MidiSong Open(MidiDocument document, string fallbackTitle = Untitled)
    {
        var part = MidiPart.Choices(document).FirstOrDefault()
            ?? throw new InvalidDataException("This song has no melodic notes on the A0–C8 keyboard.");
        var resolution = document.Clock.TicksPerQuarter;
        var meter = resolution > 0 ? new MidiMeter(resolution, document.TimeSignatures ?? []) : null;
        var selection = MidiPractice.Build(part, document.Clock, meter);
        var metadata = document.Metadata ?? new MidiMetadata();
        var title = metadata.Title ?? fallbackTitle;
        var bars = meter is null ? null : new MidiBarNavigation(meter, document.Clock, selection.Steps,
            meter.LastBar(selection.Steps[^1].Tick, part.Notes.Where(MidiPart.InRange).Max(note => note.End)));
        return new(selection.ExerciseFor(title, 1, selection.Steps.Count), metadata, selection.Skipped, bars);
    }
}

internal sealed record MidiPracticeStep(double Seconds, PianoNote[] Keys, double[] Lengths, double[] Offsets, PianoHand[] Hands, byte[] Velocities, long Tick = 0);

internal sealed record MidiPractice(IReadOnlyList<MidiPracticeStep> Steps, int Skipped)
{
    private const double ChordWindow = 0.030;

    public static MidiPractice Build(MidiPart part, MidiClock clock, MidiMeter? meter = null)
    {
        var notes = part.Notes.Where(MidiPart.InRange).OrderBy(n => n.Start).ToArray();
        var steps = new List<MidiPracticeStep>();
        var chord = new SortedDictionary<byte, (long Tick, double Length, double Offset, PianoHand Hand, byte Velocity)>();
        var i = 0;
        while (i < notes.Length)
        {
            var tick = notes[i].Start;
            var start = clock.Seconds(tick);
            var nextBar = meter?.StartOf(meter.BarAt(tick) + 1) ?? double.PositiveInfinity;
            while (i < notes.Length)
            {
                var note = notes[i];
                var attack = clock.Seconds(note.Start);
                var repeated = chord.TryGetValue(note.Key, out var existing) && existing.Tick != note.Start;
                if (attack - start > ChordWindow || repeated || note.Start >= nextBar)
                    break; // A repeat of the same key is a new step, not a chord member.
                var length = clock.Seconds(note.End) - attack;
                // A unison is still one target; two explicit hands are ambiguous and draw purple.
                chord[note.Key] = (note.Start, Math.Max(length, existing.Length), attack - start, existing.Hand | note.Hand, Math.Max(existing.Velocity, note.Velocity));
                i++;
            }
            steps.Add(new(start, chord.Keys.Select(n => new PianoNote(n)).ToArray(),
                chord.Values.Select(v => v.Length).ToArray(), chord.Values.Select(v => v.Offset).ToArray(),
                chord.Values.Select(v => v.Hand).ToArray(), chord.Values.Select(v => v.Velocity).ToArray(), tick));
            chord.Clear();
        }
        return new(steps, part.Notes.Count - notes.Length);
    }

    public Exercise ExerciseFor(string name, int first, int last)
    {
        if (first < 1 || last < first || last > Steps.Count)
            throw new ArgumentOutOfRangeException(nameof(first));
        var section = Steps.Skip(first - 1).Take(last - first + 1).ToArray();
        return new(name, section.Select(step => (IReadOnlyList<PianoNote>)step.Keys).ToArray(), MidiRoll.Build(section), section);
    }
}

/// <summary>Uniform time scale for the roll, regardless of note density or tempo changes.</summary>
internal sealed record MidiRoll(double[] Positions, double[][] Lengths, PianoHand[][] Hands)
{
    public const double SecondsPerRow = 0.32;

    public static MidiRoll Build(IReadOnlyList<MidiPracticeStep> steps)
    {
        var origin = steps[0].Seconds;
        var positions = new double[steps.Count + 1];
        for (var i = 1; i < steps.Count; i++)
            positions[i] = (steps[i].Seconds - origin) / SecondsPerRow;
        positions[^1] = positions[^2] + 1;
        var lengths = new double[steps.Count][];
        var next = new Dictionary<PianoNote, double>();
        for (var i = steps.Count - 1; i >= 0; i--)
        {
            var step = steps[i];
            lengths[i] = new double[step.Keys.Length];
            for (var k = 0; k < step.Keys.Length; k++)
            {
                var key = step.Keys[k];
                var length = step.Lengths[k] / SecondsPerRow;
                if (next.TryGetValue(key, out var later))
                {
                    var gap = later - positions[i];
                    length = Math.Min(length, gap - Math.Min(0.12, gap * 0.15));
                }
                lengths[i][k] = length;
                next[key] = positions[i];
            }
        }
        return new(positions, lengths, steps.Select(step => step.Hands).ToArray());
    }

    public double Position(double step)
    {
        var index = (int)step;
        return index >= Positions.Length - 1 ? Positions[^1]
            : Positions[index] + (step - index) * (Positions[index + 1] - Positions[index]);
    }
}
