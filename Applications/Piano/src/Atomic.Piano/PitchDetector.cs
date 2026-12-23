using System.Numerics;

namespace Atomic.Piano;

internal sealed class PitchDetector
{
    public const int SampleRate = 48_000;
    public const int HopSize = SampleRate / 50;
    public const int WindowSize = HopSize * 6;
    private const int MinLag = SampleRate / 4_400;
    private const int MaxLag = SampleRate / 26;
    private const float Threshold = 0.19f;
    private readonly float[] scores = new float[MaxLag + 1];

    // YIN cumulative mean normalised difference. The first convincing trough gives
    // the period without mistaking the loudest harmonic for the fundamental.
    public PianoNote? Detect(ReadOnlySpan<float> samples)
    {
        if (samples.Length != WindowSize)
            throw new ArgumentException("Expected a full pitch analysis window.", nameof(samples));
        var reference = samples[..^MaxLag];
        float sum = 0;
        scores[0] = 1;
        for (var lag = 1; lag <= MaxLag; lag++)
        {
            var difference = SquaredDifference(reference, samples.Slice(lag, reference.Length));
            sum += difference;
            scores[lag] = sum > 0 ? difference * lag / sum : 1;
            if (lag > MinLag && scores[lag - 1] < Threshold && scores[lag] >= scores[lag - 1])
            {
                var left = scores[lag - 2];
                var centre = scores[lag - 1];
                var right = scores[lag];
                var divisor = 2 * (left + right - 2 * centre);
                var shift = divisor > 0 ? Math.Clamp((left - right) / divisor, -0.5f, 0.5f) : 0;
                return PianoNote.FromFrequency(SampleRate / (lag - 1.0 + shift));
            }
        }
        return null;
    }

    private static float SquaredDifference(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var total = Vector<float>.Zero;
        var i = 0;
        for (; i <= a.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            var delta = new Vector<float>(a[i..]) - new Vector<float>(b[i..]);
            total += delta * delta;
        }
        var sum = Vector.Sum(total);
        for (; i < a.Length; i++)
        {
            var delta = a[i] - b[i];
            sum += delta * delta;
        }
        return sum;
    }
}

internal readonly record struct AudioFrame(float Level, PianoNote? Active, PianoNote? NewNote);

internal sealed class NoteTracker
{
    private PianoNote? active;
    private PianoNote? candidate;
    private int stable;
    private float previousLevel;
    private int hopsSinceOnset;
    private int repeatCountdown;

    public AudioFrame Update(PianoNote? detected, float level)
    {
        if (candidate != detected)
        {
            candidate = detected;
            stable = 0;
        }
        stable = Math.Min(stable + 1, 3);
        hopsSinceOnset = Math.Min(hopsSinceOnset + 1, 8);

        PianoNote? onset = null;
        if (active != candidate && stable >= (candidate.HasValue ? 2 : 3))
        {
            active = candidate;
            onset = active;
            repeatCountdown = 0;
        }
        else if (repeatCountdown > 0)
        {
            // Wait until the incoming samples have replaced the old analysis window.
            // If the pitch changed, the normal stable-pitch path reports that note instead.
            if (--repeatCountdown == 0 && active == candidate && stable >= 2)
                onset = active;
        }
        else if (active.HasValue && hopsSinceOnset == 8 && level >= 2.2f * Math.Max(previousLevel, 0.001f))
        {
            repeatCountdown = PitchDetector.WindowSize / PitchDetector.HopSize;
        }

        previousLevel = level;
        if (onset.HasValue)
            hopsSinceOnset = 0;
        return new(level, active, onset);
    }
}
