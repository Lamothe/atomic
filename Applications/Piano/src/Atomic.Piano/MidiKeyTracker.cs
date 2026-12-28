namespace Atomic.Piano;

/// <summary>Groups physical key attacks into chords, independently of keys held from previous steps.</summary>
internal sealed class MidiKeyTracker(Action<AudioFrame> report)
{
    private const double ChordWindowMilliseconds = 55;
    private readonly HashSet<(int Channel, PianoNote Note)> held = [];
    private readonly HashSet<PianoNote> struck = [];
    private double deadline;

    public void DiscardAttempt() => struck.Clear();

    public void Push(ReadOnlySpan<byte> message, double now, bool acceptAttack = true)
    {
        Advance(now);
        if (message.Length != 3)
            return;
        var channel = message[0] & 15;
        var command = message[0] & 0xf0;
        if (command == 0xb0 && message[1] is 120 or 123) // All sound/notes off.
        {
            if (held.RemoveWhere(key => key.Channel == channel) > 0)
            {
                struck.Clear();
                Report([]);
            }
            return;
        }
        if (command is not (0x80 or 0x90) || message[1] is < PianoNote.Lowest or > PianoNote.Highest)
            return;
        var note = new PianoNote(message[1]);
        var key = (channel, note);
        if (command == 0x90 && message[2] != 0)
        {
            var alreadyHeld = held.Any(key => key.Note == note);
            if (!held.Add(key) || alreadyHeld)
                return; // A layered instrument can send the same key on two channels.
            if (acceptAttack)
            {
                if (struck.Contains(note))
                    Commit();
                if (struck.Count == 0)
                    deadline = now + ChordWindowMilliseconds;
                struck.Add(note);
            }
            Report([]);
        }
        else if (held.Remove(key))
        {
            // A quickly tapped note still counts. Do not merge successive taps into a chord.
            if (struck.Count > 0 && !held.Any(key => struck.Contains(key.Note)))
                Commit();
            else
                Report([]);
        }
    }

    public void Advance(double now)
    {
        if (struck.Count > 0 && now >= deadline)
            Commit();
    }

    private void Commit()
    {
        var notes = struck.OrderBy(note => note.Midi).ToArray();
        struck.Clear();
        Report(notes);
    }

    private void Report(PianoNote[] notes) => report(new AudioFrame(0,
        held.Select(key => key.Note).Distinct().OrderBy(note => note.Midi).ToArray(), notes));
}
