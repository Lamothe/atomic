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

internal readonly record struct AudioFrame(float Level, IReadOnlyList<PianoNote> Active, IReadOnlyList<PianoNote> NewNotes);

/// <summary>
/// Turns the notes detected in each analysis hop into the notes currently
/// sounding and the onsets of newly struck notes or chords.
///
/// A note must be seen in two successive hops before it counts as sounding,
/// and it leaves after three hops without it. New notes are collected for a
/// few hops before their onset is reported, so notes struck together as a
/// chord are judged as one attempt even if the detector settles on them a
/// hop apart. Re-striking a held note or chord is recognised from a sudden
/// rise in level once the previous attack has had time to leave the window.
/// </summary>
internal sealed class PolyphonicNoteTracker
{
    private const int StableFrames = 2;
    private const int ReleaseFrames = 3;
    private const int ChordCollectFrames = 4;
    private const int RepeatWindowFrames = (PolyphonicDetector.WindowSize + PitchDetector.HopSize - 1) / PitchDetector.HopSize;

    private readonly Dictionary<PianoNote, int> presentFor = [];
    private readonly Dictionary<PianoNote, int> absentFor = [];
    private readonly HashSet<PianoNote> active = [];
    private readonly HashSet<PianoNote> pendingOnsets = [];
    private int pendingCountdown;
    private int repeatCountdown;
    private int hopsSinceOnset;
    private float previousLevel;

    public AudioFrame Update(IReadOnlyList<PianoNote> detected, float level)
    {
        var heard = detected.Distinct().ToHashSet();
        hopsSinceOnset = Math.Min(hopsSinceOnset + 1, 8);

        var newlyActive = new List<PianoNote>();
        foreach (var note in heard)
        {
            presentFor[note] = Math.Min(presentFor.GetValueOrDefault(note) + 1, StableFrames);
            absentFor[note] = 0;
            if (!active.Contains(note) && presentFor[note] >= StableFrames)
            {
                active.Add(note);
                newlyActive.Add(note);
            }
        }

        foreach (var note in presentFor.Keys.ToArray())
        {
            if (!heard.Contains(note))
                presentFor.Remove(note);
        }

        foreach (var note in active.ToArray())
        {
            if (heard.Contains(note))
                continue;
            if (++absentFor[note] >= ReleaseFrames)
            {
                active.Remove(note);
                absentFor.Remove(note);
                pendingOnsets.Remove(note);
            }
        }

        IReadOnlyList<PianoNote> onset = [];
        if (newlyActive.Count > 0)
        {
            pendingOnsets.UnionWith(newlyActive);
            pendingCountdown = ChordCollectFrames;
            repeatCountdown = 0;
        }

        if (pendingOnsets.Count > 0)
        {
            if (--pendingCountdown <= 0)
            {
                onset = pendingOnsets.Where(active.Contains).OrderBy(note => note.Midi).ToArray();
                pendingOnsets.Clear();
                hopsSinceOnset = 0;
                repeatCountdown = 0;
            }
        }
        else if (repeatCountdown > 0)
        {
            if (--repeatCountdown == 0 && heard.SetEquals(active))
            {
                onset = active.OrderBy(note => note.Midi).ToArray();
                hopsSinceOnset = 0;
            }
        }
        else if (active.Count > 0 && hopsSinceOnset == 8 && level >= 2.2f * Math.Max(previousLevel, 0.001f))
        {
            // The same note or chord struck again while it is still ringing.
            repeatCountdown = RepeatWindowFrames;
        }

        previousLevel = level;
        return new(level, active.OrderBy(note => note.Midi).ToArray(), onset);
    }
}
