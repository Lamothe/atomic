using Xunit;

namespace Atomic.Piano.Tests;

public sealed class PitchTests
{
    [Fact]
    public void FindsEveryPianoKeyNotJustItsPitchClass()
    {
        var detector = new PitchDetector();
        for (var midi = PianoNote.Lowest; midi <= PianoNote.Highest; midi++)
        {
            var note = new PianoNote(midi);
            Assert.Equal(note, detector.Detect(Tone(note, [0.4, 0.5, 0.2])));
        }
    }

    [Fact]
    public void RejectsSilenceAndUnpitchedNoise()
    {
        var detector = new PitchDetector();
        var samples = new float[PitchDetector.WindowSize];
        Assert.Null(detector.Detect(samples));
        var random = new Random(2);
        for (var i = 0; i < samples.Length; i++)
            samples[i] = 0.2f * (random.NextSingle() - 0.5f);
        Assert.Null(detector.Detect(samples));
    }

    [Fact]
    public void HeldNotesDoNotRepeatAndSilenceRearmsTheSameKey()
    {
        var tracker = new PolyphonicNoteTracker();
        var a4 = new PianoNote(69);
        var onsets = Feed(tracker, a4, 0.2f, 10);
        Assert.Equal([a4], onsets);
        Assert.Empty(Feed(tracker, a4, 0.2f, 30));
        Assert.Equal([a4], tracker.Update([a4], 0.2f).Active);
        Assert.Equal([a4], tracker.Update([], 0).Active);
        Assert.Equal([a4], tracker.Update([], 0).Active);
        Assert.Empty(tracker.Update([], 0).Active);
        Assert.Equal([a4], Feed(tracker, a4, 0.2f, 10));
    }

    [Fact]
    public void NotesStruckTogetherAreReportedAsOneChordOnset()
    {
        var tracker = new PolyphonicNoteTracker();
        var c4 = new PianoNote(60);
        var e4 = new PianoNote(64);
        Assert.Empty(tracker.Update([c4], 0.2f).NewNotes);
        // E4 joins a hop after C4, as notes in a struck chord may be
        // settled on by the detector in successive hops.
        Assert.Empty(tracker.Update([c4, e4], 0.2f).NewNotes);
        Assert.Empty(tracker.Update([c4, e4], 0.2f).NewNotes);
        var onsets = Enumerable.Range(0, 10)
            .SelectMany(_ => tracker.Update([c4, e4], 0.2f).NewNotes)
            .ToArray();
        Assert.Equal([c4, e4], onsets);
    }

    [Theory]
    [InlineData(69)] // restrike while the previous note is still ringing
    [InlineData(70)] // a new pitch instead of a restrike
    public void ReportsOneOnsetAfterANewAttack(int nextMidi)
    {
        var tracker = new PolyphonicNoteTracker();
        var a4 = new PianoNote(69);
        var next = new PianoNote(nextMidi);
        Feed(tracker, a4, 0.045f, 20);
        Assert.Empty(tracker.Update([a4], 0.2f).NewNotes);
        var onsets = Enumerable.Range(0, 20)
            .SelectMany(i => tracker.Update(i < 2 ? [a4] : [next], 0.2f - 0.003f * i).NewNotes);
        Assert.Equal([next], onsets);
    }

    [Fact]
    public void ReportsOneOnsetAfterAChordIsRestruck()
    {
        var tracker = new PolyphonicNoteTracker();
        var chord = new[] { new PianoNote(57), new PianoNote(60) };
        Feed(tracker, chord, 0.045f, 20);
        Assert.Empty(tracker.Update(chord, 0.2f).NewNotes);
        var onsets = Enumerable.Range(0, 20)
            .SelectMany(_ => tracker.Update(chord, 0.2f).NewNotes);
        Assert.Equal(chord, onsets);
    }

    private static PianoNote[] Feed(PolyphonicNoteTracker tracker, PianoNote note, float level, int hops) =>
        Feed(tracker, [note], level, hops);

    private static PianoNote[] Feed(PolyphonicNoteTracker tracker, IReadOnlyList<PianoNote> notes, float level, int hops) =>
        Enumerable.Range(0, hops)
            .SelectMany(_ => tracker.Update(notes, level).NewNotes)
            .ToArray();

    private static float[] Tone(PianoNote note, double[] harmonics)
    {
        var samples = new float[PitchDetector.WindowSize];
        for (var i = 0; i < samples.Length; i++)
        {
            double time = (double)i / PitchDetector.SampleRate;
            for (var harmonic = 1; harmonic <= harmonics.Length; harmonic++)
                samples[i] += (float)(harmonics[harmonic - 1] * Math.Sin(2 * Math.PI * note.Frequency * harmonic * time) * Math.Exp(-4 * time));
        }
        return samples;
    }
}
