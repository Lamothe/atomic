namespace Atomic.Piano;

internal sealed class RollTimeline(Exercise exercise)
{
    public const double PracticeBeat = 0.42;
    private int Last => exercise.Steps.Count - 1;

    internal double Row(double step) => exercise.Roll?.Position(step) ?? step;

    public double StepAfterDragging(double step, double rows) => StepAtRow(Row(step) + rows);

    public double StepAtRow(double row)
    {
        var target = Math.Clamp(row, 0, Row(Last));
        if (exercise.Roll is not { } roll)
            return Snap(target);
        var index = Array.BinarySearch(roll.Positions, target);
        if (index >= 0)
            return index;
        index = ~index - 1;
        return Snap(index + (target - roll.Positions[index]) / (roll.Positions[index + 1] - roll.Positions[index]));
    }

    private static double Snap(double step)
    {
        var nearest = Math.Round(step);
        return Math.Abs(step - nearest) < 1e-9 ? nearest : step;
    }

    private double SecondsPerRow => exercise.Roll is null ? PracticeBeat : MidiRoll.SecondsPerRow;

    public double RowAtSongTime(double seconds) => seconds / SecondsPerRow;

    public double SongSeconds(double step) => Row(step) * SecondsPerRow;

    public int PracticeStepAt(double position)
    {
        var at = ClampStep(position);
        var started = (int)at;
        var elapsed = SongSeconds(at) - SongSeconds(started);
        if (exercise.MidiSteps is { } midi)
        {
            var step = midi[started];
            for (var i = 0; i < step.Keys.Length; i++)
                if (elapsed >= step.Offsets[i] && elapsed < step.Offsets[i] + step.Lengths[i])
                    return started;
        }
        else if (elapsed < PracticeBeat * 0.68)
        {
            return started;
        }
        return (int)Math.Floor(at + 0.5);
    }

    public double ClampStep(double step) => Math.Clamp(step, 0, Last);
}

internal readonly record struct ScrubUpdate(bool Moving, bool Audible, int? CrossedStep);

/// <summary>Moves the roll with the pointer and measures its actual MIDI time against elapsed drag time.</summary>
internal sealed class RollScrub(RollTimeline timeline, double startStep, double startY, uint timestamp, double rowHeight)
{
    private const double DragThreshold = 5;
    private const double MaxAudibleRate = 2;
    private readonly double originY = startY;
    private double lastY = startY;
    private uint lastTime = timestamp;
    public double Position { get; private set; } = timeline.ClampStep(startStep);
    public bool Dragging { get; private set; }
    public int Destination => timeline.PracticeStepAt(Position);

    public ScrubUpdate Move(double y, uint time)
    {
        var previous = Position;
        var first = !Dragging;
        var delta = y - (first ? originY : lastY);
        // After a pause, do not average a fast flick over the whole time the pointer was held.
        var elapsed = Math.Min(unchecked(time - lastTime), 60u) / 1000.0;
        lastY = y;
        lastTime = time;
        if (first && Math.Abs(delta) < DragThreshold)
            return default;
        Dragging = true;
        var requestedRows = delta / rowHeight;
        Position = timeline.StepAfterDragging(previous, requestedRows);
        var movedRows = Math.Abs(timeline.Row(Position) - timeline.Row(previous));
        var songSeconds = Math.Abs(timeline.SongSeconds(Position) - timeline.SongSeconds(previous));
        // A fast flick into an endpoint is still fast, even though the visible roll clamps.
        var audible = movedRows > 0 && elapsed > 0 && songSeconds * Math.Abs(requestedRows) < MaxAudibleRate * elapsed * movedRows;
        int? crossed = null;
        if (audible && Position > previous && (int)Position > (int)previous)
            crossed = (int)Position;
        else if (audible && Position < previous && Math.Ceiling(Position) < Math.Ceiling(previous))
            crossed = (int)Math.Ceiling(Position);
        return new(true, audible, crossed);
    }
}
