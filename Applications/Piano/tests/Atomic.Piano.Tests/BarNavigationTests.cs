using Xunit;

namespace Atomic.Piano.Tests;

public sealed class BarNavigationTests
{
    [Fact]
    public void UsesFractionalTicksAndStartsNewBarAtMeterChanges()
    {
        var meter = new MidiMeter(7, [new(0, 9, 3), new(40, 3, 2), new(40, 5, 2)]);
        Assert.Equal(31.5, meter.StartOf(2));
        Assert.Equal(2, meter.BarAt(32));
        Assert.Equal(3, meter.BarAt(40));
        Assert.Equal(75, meter.StartOf(4));
        Assert.Equal(3, meter.LastBar(41, 75)); // Release exactly on the next barline.
        Assert.Equal(4, meter.LastBar(75, 75)); // Attack on that barline belongs to the new bar.
    }

    [Fact]
    public void UsesDefaultFourFourAndDoesNotAllocateForEveryBar()
    {
        var meter = new MidiMeter(480, []);
        Assert.Equal(1, meter.BarAt(1919));
        Assert.Equal(2, meter.BarAt(1920));
        Assert.Equal(1920e9, meter.StartOf(1_000_000_001));
    }

    [Fact]
    public void SeeksPastEmptyBarsAndTracksPlaybackThroughTempoChangesAndRests()
    {
        var clock = new MidiClock(480, [new(960, 1_000_000)]);
        var notes = new MidiStrike[] { new(240, 480, 60, 0, 0), new(6020, 8050, 64, 0, 0) };
        var song = MidiSong.Open(new([new("Piano", notes)], clock));
        var bars = Assert.IsType<MidiBarNavigation>(song.Bars);
        Assert.Equal(5, bars.Count);
        Assert.Equal(0, bars.StepFor(1));
        Assert.Equal(1, bars.StepFor(2)); // Empty bar: seek to first later attack.
        Assert.Equal(1, bars.StepFor(4));
        Assert.Equal(1, bars.StepFor(5)); // No later attack: seek to final step.
        Assert.Equal(4, bars.AtStep(1));
        Assert.Equal(1, bars.AtSongSeconds(2.749));
        Assert.Equal(2, bars.AtSongSeconds(2.75));
        Assert.Equal(3, bars.AtSongSeconds(6.75));
        Assert.Equal(5, bars.AtSongSeconds(14.75));
    }

    [Fact]
    public void DoesNotGroupNotesAcrossBarlineEvenWhenTheyAreCloseInTime()
    {
        var notes = new MidiStrike[] { new(1919, 1999, 60, 0, 0), new(1920, 2000, 64, 0, 0) };
        var song = MidiSong.Open(new([new("Piano", notes)], new(480, [])));
        Assert.Equal(2, song.Exercise.Steps.Count);
        Assert.Equal(1, song.Bars!.StepFor(2));
    }

    [Fact]
    public void OmitsBarNavigationForSmpte()
    {
        var notes = new MidiStrike[] { new(0, 1000, 60, 0, 0) };
        var song = MidiSong.Open(new([new("Piano", notes)], new(0xe728, [])));
        Assert.Null(song.Bars);
    }

    [Theory]
    [InlineData(1, 50)]
    [InlineData(3, 260)]
    [InlineData(72, 300)]
    [InlineData(10000000, 110)]
    public void RailStartsAtKeyboardAndSpacesVisibleLabels(long count, int height)
    {
        const double inset = 15;
        var labels = BarRailLayout.Labels(count, height - inset * 2).ToArray();
        Assert.Equal(1, labels[0]);
        if (height - inset * 2 >= 24)
            Assert.Equal(count, labels[^1]);
        Assert.Equal(count, BarRailLayout.BarAt(-50, height, inset, count));
        Assert.Equal(1, BarRailLayout.BarAt(1000, height, inset, count));
        foreach (var bar in labels)
            Assert.Equal(bar, BarRailLayout.BarAt(BarRailLayout.Position(bar, height, inset, count), height, inset, count));
        for (var i = 1; i < labels.Length; i++)
            Assert.True(BarRailLayout.Position(labels[i - 1], height, inset, count) -
                        BarRailLayout.Position(labels[i], height, inset, count) >= 23.999);
    }
}
