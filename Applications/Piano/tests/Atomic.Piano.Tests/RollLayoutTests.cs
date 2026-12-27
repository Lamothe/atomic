using Xunit;

namespace Atomic.Piano.Tests;

public sealed class RollLayoutTests
{
    [Fact]
    public void HitsTheRenderedWhiteAndBlackBarsNotTheEmptyLanesOrKeyboard()
    {
        Assert.True(Exercise.TryParse("[C4+C#4] D4 C4", out var exercise, out _));
        List<RollBar> bars = [];
        const double strike = 450;
        RollLayout.Arrange(bars, exercise!.Steps, KeyboardLayout.AtWidth(1040), null, 0, strike);
        Assert.Equal(4, bars.Count);
        foreach (var bar in bars)
            Assert.Equal(bar, RollLayout.Hit(bars, bar.X + bar.Width / 2, (bar.Top + bar.Bottom) / 2, strike));
        Assert.Null(RollLayout.Hit(bars, 0, 20, strike));
        Assert.Null(RollLayout.Hit(bars, bars[0].X + 1, strike, strike));
        Assert.Null(RollLayout.Hit(bars, bars[0].X + 1, -1, strike));
    }

    [Fact]
    public void HitsUseMidiLengthsAndTheCurrentRollPosition()
    {
        var document = MidiPractice.Build(new("test", [new(0, 400, 60, 0, 0), new(900, 960, 64, 0, 0)]), new MidiClock(500, []));
        var exercise = document.ExerciseFor("test", 1, 2);
        List<RollBar> bars = [];
        RollLayout.Arrange(bars, exercise.Steps, KeyboardLayout.AtWidth(520), exercise.Roll, 0.35, 300);
        Assert.Equal(2, bars.Count);
        Assert.True(bars[0].Bottom > 300);
        Assert.Equal(300.0 / 8 * 0.06 / MidiRoll.SecondsPerRow, bars[1].Bottom - bars[1].Top, precision: 8);
        foreach (var bar in bars)
            Assert.Equal(bar, RollLayout.Hit(bars, bar.X + bar.Width / 2, Math.Min(299, bar.Bottom - 1), 300));
    }

    [Theory]
    [InlineData("Full", 1.0, 100)]
    [InlineData("Half", 0.5, 200)]
    [InlineData("Quarter", 0.25, 400)]
    public void PreviewBarMovesAtAConstantRateThroughATrillAndARest(string speed, double rate, int blocks)
    {
        // Non-zero offset in the original score, then a dense passage, a long rest and a marker note.
        var part = new MidiPart("fixture", [new(3_000, 3_040, 60, 0, 0), new(3_050, 3_080, 62, 0, 0),
            new(3_100, 3_140, 60, 0, 0), new(3_150, 3_180, 62, 0, 0), new(4_500, 4_680, 72, 0, 0)]);
        var exercise = MidiPractice.Build(part, new MidiClock(500, [])).ExerciseFor("fixture", 1, 5);
        var preview = new PreviewPlayback(new ExercisePreview(exercise), Enum.Parse<PlaybackSpeed>(speed));
        var timeline = new RollTimeline(exercise);
        var keys = KeyboardLayout.AtWidth(1040);
        List<RollBar> bars = [];
        const double strike = 450;
        var pixelsPerSecond = RollLayout.RowHeight(strike) / MidiRoll.SecondsPerRow;
        double? previous = null;

        for (var block = 0; block < blocks; block++)
        {
            Assert.True(preview.AdvanceBlock((_, _) => { }));
            var frame = preview.Frame;
            RollLayout.Arrange(bars, exercise.Steps, keys, exercise.Roll, frame.Step, strike, timeline.RowAtSongTime(frame.SongSeconds));
            var marker = Assert.Single(bars, bar => bar.Note.Midi == 72);
            if (previous is { } bottom)
                Assert.Equal(rate * pixelsPerSecond / 100, marker.Bottom - bottom, precision: 8);
            previous = marker.Bottom;
        }
    }

    [Fact]
    public void BarsUseRecordedIntervalsAndStayVisibleForRepeatedShortNotes()
    {
        var part = new MidiPart("fixture", [new(0, 90, 60, 0, 0), new(20, 24, 60, 0, 0), new(1_250, 1_350, 62, 0, 0)]);
        var exercise = MidiPractice.Build(part, new MidiClock(500, [])).ExerciseFor("fixture", 1, 3);
        var roll = exercise.Roll!;
        var timeline = new RollTimeline(exercise);
        Assert.Equal(0.020, timeline.SongSeconds(1), precision: 8);
        Assert.Equal(1.25, timeline.SongSeconds(2), precision: 8);
        Assert.InRange(roll.Lengths[0][0], 0, roll.Positions[1]);
        List<RollBar> bars = [];
        RollLayout.Arrange(bars, exercise.Steps, KeyboardLayout.AtWidth(1040), roll, 0, 450);
        Assert.Equal(2, bars[1].Bottom - bars[1].Top);
    }
}
