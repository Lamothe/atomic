using System.Buffers.Binary;
using Xunit;

namespace Atomic.Piano.Tests;

/// <summary>Replays recorded key strikes (not generated harmonic stacks) as microphone PCM.</summary>
public sealed class RecordedAudioTests
{
    private const int Rate = PianoAudioAnalyser.SampleRate;
    private const int LeadIn = 500;
    private const int TrialLength = 1_100;

    [Theory]
    [InlineData("A1", "A1v11")]
    [InlineData("C3", "C3v11")]
    [InlineData("A3", "A3v6")]
    [InlineData("C4", "C4v6")]
    [InlineData("C4", "C4v11")]
    [InlineData("C4", "C4v15")]
    [InlineData("D#4", "D#4v11")]
    [InlineData("F#4", "F#4v11")]
    [InlineData("A4", "A4v11")]
    [InlineData("A6", "A6v11")]
    [InlineData("C7", "C7v11")]
    public void SingleStrikeIsExactlyOneAttempt(string expected, string sample) =>
        Assert.Equal([expected.Replace('#', '♯')], Replay([new(sample)]));

    [Theory]
    [InlineData("A3+C4", "A3v11", "C4v11")]
    [InlineData("C4+D#4", "C4v11", "D#4v11")]
    [InlineData("F#4+A4", "F#4v11", "A4v11")]
    [InlineData("C4+F#5", "C4v11", "F#5v11")]
    public void StaggeredUnevenChordIsOneCompleteAttempt(string expected, string first, string second) =>
        Assert.Equal([expected.Replace('#', '♯')], Replay([new(first), new(second, 22, 0.57)]));

    [Fact]
    public void DistinguishesARecordedOctaveWithAWellDefinedUpperStrike() =>
        Assert.Equal(["C3+C4"], Replay([new("C3v11"), new("C4v11", 22, 1.2)]));

    [Fact]
    public void FourKeysAreNotMistakenForAnArpeggioOrHarmonics() =>
        Assert.Equal(["A3+C4+D♯4+F♯4"], Replay([new("A3v11"), new("C4v11", 8, 0.85),
            new("D#4v11", 14, 0.8), new("F#4v11", 26, 0.65)]));

    [Fact]
    public void BackgroundHumHissAndKeyReleaseDoNotReportNotes() =>
        Assert.Empty(Replay([new("rel41", 20, 0.7)], loudNoise: true));

    [Fact]
    public void WrongRecordedNotesNeverAdvanceTheExercise()
    {
        Assert.True(Exercise.TryParse("[A3+C4]", out var exercise, out _));
        var practice = new Practice(exercise!);
        var frames = Analyse(Render([new("C4v11"), new("D#4v11", 10, 0.70)]));
        var heard = Assert.Single(frames, x => x.Frame.NewNotes.Count > 0);
        Assert.InRange(heard.EndMs - LeadIn, 0, 300);
        var attempt = practice.Play(heard.Frame.NewNotes)!;
        Assert.False(attempt.Correct);
        Assert.Equal([new PianoNote(57)], attempt.Missing);
        Assert.Equal([new PianoNote(63)], attempt.Extra);
        Assert.Equal(0, practice.Completed);
    }

    [Fact]
    public void RepeatAndSharedNotesAdvanceRealPractice()
    {
        Assert.True(Exercise.TryParse("[A3+C4] [A3+C4] [C4+D#4]", out var exercise, out _));
        var practice = new Practice(exercise!);
        var strikes = new Strike[] { new("A3v11"), new("C4v11", 14), new("A3v6", 540, 0.8),
            new("C4v6", 559, 0.85), new("C4v11", 1_065), new("D#4v11", 1_093, 0.7) };
        var attempts = new List<string>();
        foreach (var (_, frame) in Analyse(Render(strikes, duration: 2_250)))
        {
            if (frame.NewNotes.Count > 0)
            {
                attempts.Add(Format(frame.NewNotes));
                practice.Play(frame.NewNotes);
            }
        }
        Assert.Equal(["A3+C4", "A3+C4", "C4+D♯4"], attempts);
        Assert.Equal(3, practice.Completed);
    }

    private static string[] Replay(Strike[] strikes, bool loudNoise = false) =>
        Analyse(Render(strikes, loudNoise)).Where(x => x.Frame.NewNotes.Count > 0)
            .Select(x => Format(x.Frame.NewNotes)).ToArray();

    private static string Format(IReadOnlyList<PianoNote> notes) => string.Join('+', notes);

    private static IEnumerable<(int EndMs, AudioFrame Frame)> Analyse(byte[] pcm)
    {
        var analyser = new PianoAudioAnalyser();
        for (var i = 0; i + PianoAudioAnalyser.HopBytes <= pcm.Length; i += PianoAudioAnalyser.HopBytes)
            yield return ((i + PianoAudioAnalyser.HopBytes) * 500 / Rate,
                analyser.Push(pcm.AsSpan(i, PianoAudioAnalyser.HopBytes)));
    }

    private static byte[] Render(Strike[] strikes, bool loudNoise = false, int duration = TrialLength)
    {
        var mix = new double[duration * Rate / 1000];
        var random = new Random(2917);
        var gain = loudNoise ? 1.0 : 0.18;
        for (var i = 0; i < mix.Length; i++)
        {
            var t = (double)i / Rate;
            mix[i] = gain * (0.018 * Math.Sin(2 * Math.PI * 50 * t) + 0.009 * Math.Sin(2 * Math.PI * 100 * t)
                + 0.006 * Math.Sin(2 * Math.PI * 150 * t) + 0.012 * (2 * random.NextDouble() - 1));
        }

        foreach (var strike in strikes)
        {
            var wav = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", strike.File + ".wav"));
            // These fixtures have a canonical 44-byte PCM header (see Fixtures/README.md).
            Assert.Equal("data", System.Text.Encoding.ASCII.GetString(wav, 36, 4));
            var count = (wav.Length - 44) / 2;
            var start = (LeadIn + strike.DelayMs) * Rate / 1000;
            for (var i = 0; i < count && start + i < mix.Length; i++)
            {
                var fade = Math.Min(1.0, (count - i) / (Rate * 0.035));
                mix[start + i] += strike.Gain * fade * BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44 + 2 * i)) / 32768.0;
            }
        }

        var pcm = new byte[2 * mix.Length];
        for (var i = 0; i < mix.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(2 * i), (short)Math.Clamp(mix[i] * 32768, short.MinValue, short.MaxValue));
        return pcm;
    }

    private sealed record Strike(string File, int DelayMs = 0, double Gain = 1);
}
