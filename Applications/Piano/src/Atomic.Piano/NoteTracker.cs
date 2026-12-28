namespace Atomic.Piano;

internal readonly record struct AudioFrame(float Level, IReadOnlyList<PianoNote> Active, IReadOnlyList<PianoNote> NewNotes, int InputEpoch = 0);

/// <summary>
/// Judges one attempt per attack, not per change of pitch estimate. The first
/// spectrum includes the hammer transient and part of the previous tail. Vote
/// over later hops so one early harmonic or late member does not split a chord.
/// </summary>
internal sealed class NoteTracker
{
    // Hops are 20 ms. Vote on the spectra ending 160–260 ms after an attack.
    private const int VoteStart = 8;
    private const int VoteEnd = 13;
    private const int MinimumVotes = 3;
    private const int ReleaseHops = 3;
    private readonly int[] votes = new int[PianoNote.Highest + 1];
    private int age = VoteEnd;
    private int quietHops;
    private float envelope;
    private float previousLevel;
    private PianoNote[] active = [];

    public void DiscardAttempt()
    {
        // Preserve the signal envelope so an already sounding note is not a new attack.
        age = VoteEnd;
        Array.Clear(votes);
        active = [];
    }

    public AudioFrame Update(IReadOnlyList<PianoNote> detected, float level, float gate = PianoAudioAnalyser.DefaultGate)
    {
        if (level >= Math.Max(gate, Math.Max(1.6f * previousLevel, 1.35f * envelope)) && age >= VoteEnd)
        {
            age = 0;
            Array.Clear(votes);
        }
        previousLevel = level;
        envelope = Math.Max(level, 0.94f * envelope);

        if (detected.Count == 0)
        {
            quietHops = Math.Min(quietHops + 1, ReleaseHops);
            if (quietHops == ReleaseHops)
            {
                active = [];
                if (level < gate)
                    envelope = 0;
            }
        }
        else
        {
            quietHops = 0;
        }

        PianoNote[] onset = [];
        if (age < VoteEnd)
        {
            if (++age >= VoteStart)
            {
                foreach (var note in detected)
                    votes[note.Midi]++;
            }
            if (age == VoteEnd)
            {
                onset = Enumerable.Range(PianoNote.Lowest, PianoNote.Highest - PianoNote.Lowest + 1)
                    .Where(midi => votes[midi] >= MinimumVotes)
                    .OrderByDescending(midi => votes[midi]).Take(Exercise.MaxNotesPerStep).Order()
                    .Select(midi => new PianoNote(midi)).ToArray();
                active = onset;
            }
        }
        return new(level, active, onset);
    }
}
