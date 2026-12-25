using Xunit;

namespace Atomic.Piano.Tests;

public sealed class PolyphonicTests
{
    [Theory]
    [InlineData(60)]
    [InlineData(45)]
    [InlineData(81)]
    public void FindsASingleNote(int midi)
    {
        var note = new PianoNote(midi);
        Assert.Equal([note], Detect(note));
    }

    [Fact]
    public void RejectsSilence()
    {
        Assert.Empty(new PolyphonicDetector().Detect(new float[PolyphonicDetector.WindowSize]));
    }

    [Theory]
    [InlineData("C4 E4 G4")]
    [InlineData("C4 G4")]
    [InlineData("A3 C4")]
    [InlineData("B3 D4")]
    [InlineData("C4 C5")]
    [InlineData("C3 G4")]
    [InlineData("F3 A3 C4 F4")]
    public void FindsNotesSoundingTogether(string text)
    {
        Assert.True(Exercise.TryParse(text.Replace(' ', '+'), out var exercise, out _));
        var expected = exercise!.Steps[0];
        Assert.Equal(expected, Detect([.. expected]));
    }

    private static PianoNote[] Detect(params PianoNote[] notes) =>
        new PolyphonicDetector().Detect(Tone(notes));

    // A piano-like tone: decaying harmonics, each with its own phase.
    private static float[] Tone(IReadOnlyList<PianoNote> notes)
    {
        var samples = new float[PolyphonicDetector.WindowSize];
        for (var i = 0; i < samples.Length; i++)
        {
            double time = (double)i / PitchDetector.SampleRate;
            double value = 0;
            foreach (var note in notes)
            {
                var envelope = Math.Exp(-3 * time);
                for (var harmonic = 1; harmonic <= 8; harmonic++)
                {
                    var amplitude = 0.30 / Math.Pow(harmonic, 0.7);
                    var phase = harmonic * 0.7 + note.Midi * 0.13;
                    value += amplitude * envelope *
                        Math.Sin(2 * Math.PI * note.Frequency * harmonic * time + phase);
                }
            }
            samples[i] = (float)value;
        }
        return samples;
    }
}
