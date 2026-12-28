namespace Atomic.Piano;

internal readonly record struct MidiTimeSignature(long Tick, int Numerator, int DenominatorPower);

/// <summary>Bar positions in musical time, independent of tempo and without allocating one entry per bar.</summary>
internal sealed class MidiMeter
{
    private const int UnitsPerTick = 64; // Exact even at low MIDI resolutions, down to a 1/256 note.
    private readonly record struct Segment(long Start, long Bar, long Length);
    private readonly Segment[] segments;

    public MidiMeter(int ticksPerQuarter, IEnumerable<MidiTimeSignature> signatures)
    {
        var points = new List<Segment> { new(0, 1, ticksPerQuarter * 4L * UnitsPerTick) };
        foreach (var signature in signatures.OrderBy(s => s.Tick))
        {
            var last = points[^1];
            var start = signature.Tick * UnitsPerTick;
            var length = ticksPerQuarter * 4L * UnitsPerTick * signature.Numerator / (1 << signature.DenominatorPower);
            // An explicit change starts a new bar, even when the preceding bar was shortened.
            var point = new Segment(start, last.Bar + (start - last.Start + last.Length - 1) / last.Length, length);
            if (start == last.Start)
                points[^1] = point;
            else
                points.Add(point);
        }
        segments = [.. points];
    }

    public long BarAt(long tick) => BarAtUnits(tick * UnitsPerTick);

    public long LastBar(long lastAttack, long lastRelease) =>
        BarAtUnits(Math.Max(lastAttack * UnitsPerTick, lastRelease * UnitsPerTick - 1));

    private long BarAtUnits(long units)
    {
        var segment = Find(units, byBar: false);
        return segment.Bar + (units - segment.Start) / segment.Length;
    }

    public double StartOf(long bar)
    {
        var segment = Find(bar, byBar: true);
        return (segment.Start + (bar - segment.Bar) * segment.Length) / (double)UnitsPerTick;
    }

    private Segment Find(long value, bool byBar)
    {
        int lo = 0, hi = segments.Length;
        while (lo + 1 < hi)
        {
            var mid = (lo + hi) / 2;
            if ((byBar ? segments[mid].Bar : segments[mid].Start) <= value)
                lo = mid;
            else
                hi = mid;
        }
        return segments[lo];
    }
}

internal sealed class MidiBarNavigation(MidiMeter meter, MidiClock clock, IReadOnlyList<MidiPracticeStep> steps, long count)
{
    public long Count => count;
    public long AtStep(int step) => meter.BarAt(steps[Math.Clamp(step, 0, steps.Count - 1)].Tick);

    public int StepFor(long bar)
    {
        var tick = meter.StartOf(Math.Clamp(bar, 1, Count));
        int lo = 0, hi = steps.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (steps[mid].Tick < tick)
                lo = mid + 1;
            else
                hi = mid;
        }
        // Empty bars lead to the next playable step, or the final step if none follows.
        return Math.Min(lo, steps.Count - 1);
    }

    public long AtSongSeconds(double seconds)
    {
        var absoluteTime = seconds + steps[0].Seconds;
        long lo = 1, hi = Count + 1;
        while (lo + 1 < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (clock.Seconds(meter.StartOf(mid)) <= absoluteTime + 1e-9)
                lo = mid;
            else
                hi = mid;
        }
        return lo;
    }
}
