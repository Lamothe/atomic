using Xunit;

namespace Atomic.Piano.Tests;

public sealed class PianoHandTests
{
    [Theory]
    [InlineData("Main droite", "Right")]
    [InlineData("MAIN GAUCHE", "Left")]
    [InlineData("Piano — Right Hand", "Right")]
    [InlineData("left-hand piano", "Left")]
    [InlineData("Piano R.H.", "Right")]
    [InlineData("LH", "Left")]
    [InlineData("Piano", "Unknown")]
    [InlineData("right away", "Unknown")]
    [InlineData("Bass", "Unknown")]
    [InlineData("Left and Right Hand", "Unknown")]
    [InlineData("Main droite et gauche", "Unknown")]
    public void IdentifiesOnlyExplicitHandLabels(string name, string expected) =>
        Assert.Equal(expected, PianoHandLabel.FromTrackName(name).ToString());

    [Fact]
    public void MergedTracksKeepTheirColoursInSelectedSectionsAndAtUnevenPitches()
    {
        var doc = new MidiDocument([
            new("Piano", [new(0, 100, 60, 0, 0), new(480, 720, 65, 0, 0)]),
            new("Main droite", [new(480, 720, 45, 1, 0)]),
            new("Main gauche", [new(480, 720, 79, 2, 0)])
        ], new MidiClock(480, []));
        var parts = MidiPart.Choices(doc);
        var exercise = MidiPractice.Build(parts[0], doc.Clock).ExerciseFor("section", 2, 2);
        List<RollBar> bars = [];
        RollLayout.Arrange(bars, exercise.Steps, KeyboardLayout.AtWidth(1040), exercise.Roll, 0, 400);
        Assert.Equal([45, 65, 79], bars.Select(b => b.Note.Midi));
        Assert.Equal([PianoHand.Right, PianoHand.Unknown, PianoHand.Left], bars.Select(b => b.Hand));
        var isolated = MidiPractice.Build(parts[2], doc.Clock).ExerciseFor("right", 1, 1);
        Assert.Equal(PianoHand.Right, Assert.Single(Assert.Single(isolated.Roll!.Hands)));
    }

    [Fact]
    public void DuplicateNoteFromTwoExplicitHandsRemainsOneAmbiguousTarget()
    {
        var doc = new MidiDocument([
            new("Main droite", [new(0, 120, 60, 0, 0)]),
            new("Main gauche", [new(0, 240, 60, 1, 0)])
        ], new MidiClock(480, []));
        var step = Assert.Single(MidiPractice.Build(MidiPart.Choices(doc)[0], doc.Clock).Steps);
        Assert.Equal(new PianoNote(60), Assert.Single(step.Keys));
        Assert.Equal(PianoHand.Ambiguous, Assert.Single(step.Hands));
        Assert.Equal(0.25, Assert.Single(step.Lengths));
    }
}
