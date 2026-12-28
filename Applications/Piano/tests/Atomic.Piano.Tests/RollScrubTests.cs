using Xunit;

namespace Atomic.Piano.Tests;

public sealed class RollScrubTests
{
    private static readonly Exercise Exercise = Atomic.Piano.Exercise.Presets[0];

    [Fact]
    public void SlowDraggingAuditionsStepsForwardAndBackward()
    {
        var drag = new RollScrub(new(Exercise), 0, 100, 0, 50);
        Assert.False(drag.Move(103, 25).Moving); // Click slop.
        ScrubUpdate move = default;
        for (uint time = 50; time <= 250; time += 50)
            move = drag.Move(100 + time / 5, time);
        Assert.True(move.Audible);
        Assert.Equal(1, move.CrossedStep);
        Assert.Equal(1.0, drag.Position, precision: 8);
        for (uint time = 300; time <= 500; time += 50)
            move = drag.Move(150 - (time - 250) / 5, time);
        Assert.True(move.Audible);
        Assert.Equal(0, move.CrossedStep);
        Assert.Equal(0, drag.Destination);
    }

    [Fact]
    public void FastFlickAfterHoldingStillMovesSilentlyAndCannotOvershootEnds()
    {
        var drag = new RollScrub(new(Exercise), 0, 100, 50, 50);
        var fast = drag.Move(300, 5_000);
        Assert.False(fast.Audible);
        Assert.Null(fast.CrossedStep);
        Assert.Equal(4, drag.Destination);
        var beyondEnd = drag.Move(5_000, 5_001);
        Assert.False(beyondEnd.Audible);
        Assert.Equal(Exercise.Steps.Count - 1, drag.Destination);
        drag.Move(4_950, 5_020);
        Assert.Equal(Exercise.Steps.Count - 2, drag.Destination); // No dead zone at the end.
    }

    [Fact]
    public void AuditionSpeedHasTheSameThresholdInDenseAndSparsePassages()
    {
        var part = new MidiPart("fixture", [new(0, 40, 60, 0, 0), new(160, 240, 62, 0, 0), new(3_160, 3_220, 64, 0, 0)]);
        var exercise = MidiPractice.Build(part, new MidiClock(500, [])).ExerciseFor("test", 1, 3);
        var timeline = new RollTimeline(exercise);
        var quickPassage = new RollScrub(timeline, 0, 100, 0, 50);
        var longGap = new RollScrub(timeline, 1, 100, 0, 50);
        Assert.True(quickPassage.Move(110, 50).Audible);
        Assert.True(longGap.Move(110, 50).Audible);
        Assert.False(quickPassage.Move(125, 70).Audible);
        Assert.False(longGap.Move(125, 70).Audible);
    }

    [Fact]
    public void SeekingSelectsTheNextNoteWithoutJudgingIt()
    {
        var practice = new Practice(Exercise);
        practice.Seek(2);
        Assert.Equal([new PianoNote(64)], practice.ExpectedStep);
        Assert.False(practice.Play([new(60)])!.Correct);
        Assert.Equal(2, practice.Completed);
        Assert.True(practice.Play([new(64)])!.Correct);
        practice.Seek(100);
        Assert.NotNull(practice.ExpectedStep);
        practice.Seek(-1);
        Assert.Equal(0, practice.Completed);
    }

    [Fact]
    public void LandingInsideAChordSnapsBackToItsAttackEvenWhenTheNextNoteIsCloser()
    {
        var part = new MidiPart("fixture", [new(0, 120, 60, 0, 0), new(500, 910, 64, 0, 0),
            new(515, 960, 67, 0, 0), new(1_000, 1_150, 62, 0, 0)]);
        var exercise = MidiPractice.Build(part, new MidiClock(500, [])).ExerciseFor("test", 1, 3);
        var timeline = new RollTimeline(exercise);
        var drag = new RollScrub(timeline, 0, 100, 0, 50);
        var at = 100 + 50 * timeline.RowAtSongTime(0.93);
        drag.Move(at, 60);
        Assert.True(drag.Position > 1.5);
        Assert.Equal(1, drag.Destination);
        var practice = new Practice(exercise);
        practice.Seek(drag.Destination);
        Assert.Equal([new PianoNote(64), new PianoNote(67)], practice.ExpectedStep);
        Assert.Equal(2, timeline.PracticeStepAt(timeline.StepAtRow(timeline.RowAtSongTime(0.98))));
    }
}
