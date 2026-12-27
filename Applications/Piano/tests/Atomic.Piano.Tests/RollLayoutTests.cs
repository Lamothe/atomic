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
        Assert.InRange(bars[1].Bottom - bars[1].Top, 8, 10);
        foreach (var bar in bars)
            Assert.Equal(bar, RollLayout.Hit(bars, bar.X + bar.Width / 2, Math.Min(299, bar.Bottom - 1), 300));
    }
}
