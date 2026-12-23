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
        var tracker = new NoteTracker();
        var a4 = new PianoNote(69);
        Assert.Null(tracker.Update(a4, 0.2f).NewNote);
        Assert.Equal(a4, tracker.Update(a4, 0.2f).NewNote);
        for (var i = 0; i < 40; i++)
        {
            var frame = tracker.Update(a4, 0.2f - 0.004f * i);
            Assert.Equal(a4, frame.Active);
            Assert.Null(frame.NewNote);
        }
        Assert.Equal(a4, tracker.Update(null, 0).Active);
        Assert.Equal(a4, tracker.Update(null, 0).Active);
        Assert.Null(tracker.Update(null, 0).Active);
        Assert.Null(tracker.Update(a4, 0.2f).NewNote);
        Assert.Equal(a4, tracker.Update(a4, 0.2f).NewNote);
    }

    [Theory]
    [InlineData(69)] // restrike while the previous note is still ringing
    [InlineData(70)] // a new pitch instead of a restrike
    public void ReportsOneOnsetAfterANewAttack(int nextMidi)
    {
        var tracker = new NoteTracker();
        var a4 = new PianoNote(69);
        var next = new PianoNote(nextMidi);
        for (var i = 0; i < 20; i++)
            tracker.Update(a4, 0.045f);
        Assert.Null(tracker.Update(a4, 0.2f).NewNote);
        var onsets = Enumerable.Range(0, 20)
            .Select(i => tracker.Update(i < 2 ? a4 : next, 0.2f - 0.003f * i).NewNote)
            .OfType<PianoNote>();
        Assert.Equal([next], onsets);
    }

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
