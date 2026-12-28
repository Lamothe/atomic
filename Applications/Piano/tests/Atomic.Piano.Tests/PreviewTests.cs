using Xunit;

namespace Atomic.Piano.Tests;

public sealed class PreviewTests
{
    [Fact]
    public void PresetPreviewPlaysChordsWithoutChangingPracticeProgress()
    {
        Assert.True(Exercise.TryParse("[C4+E4] D4", out var exercise, out _));
        var practice = new Practice(exercise!);
        practice.Play([new(60), new(64)]);
        var preview = new ExercisePreview(practice.Exercise);
        var events = new List<(int Key, bool Pressed)>();
        void Play(PianoNote key, byte velocity) => events.Add((key.Midi, velocity != 0));
        Assert.True(preview.Advance(0, Play));
        Assert.Equal([(60, true), (64, true)], events);
        Assert.True(preview.Advance(0.23, Play));
        Assert.Equal(0, preview.CurrentStep);
        Assert.False(preview.Advance(0.9, Play));
        Assert.Equal([(60, true), (64, true), (60, false), (64, false), (62, true), (62, false)], events);
        Assert.Equal(1, practice.Completed);
        Assert.Equal([new PianoNote(62)], practice.ExpectedStep);
    }

    [Fact]
    public void MidiSectionKeepsAttackOffsetsLengthsAndRests()
    {
        var part = new MidiPart("Fixture", [new(0, 100, 70, 0, 0), new(500, 720, 60, 0, 0),
            new(518, 950, 64, 0, 0), new(1300, 1500, 62, 0, 0), new(1900, 2050, 75, 0, 0)]);
        var section = MidiPractice.Build(part, new MidiClock(500, [])).ExerciseFor("Only the middle", 2, 3);
        var preview = new ExercisePreview(section);
        var events = new List<(int Key, bool Pressed)>();
        void Play(PianoNote key, byte velocity) => events.Add((key.Midi, velocity != 0));
        Assert.True(preview.Advance(0, Play));
        Assert.Equal([(60, true)], events);
        Assert.True(preview.Advance(0.019, Play));
        Assert.Equal([(60, true), (64, true)], events);
        Assert.True(preview.Advance(0.23, Play));
        Assert.Equal([(60, true), (64, true), (60, false)], events);
        Assert.True(preview.Advance(0.46, Play));
        Assert.Empty(preview.Held);
        Assert.True(preview.Advance(0.81, Play));
        Assert.Equal([new PianoNote(62)], preview.Held.Select(key => key.Note));
        Assert.False(preview.Advance(1.20, Play));
        Assert.Equal([(60, true), (64, true), (60, false), (64, false), (62, true), (62, false)], events);
    }

    [Fact]
    public void EarlierReleaseCannotStopARepeatAndStopReleasesAllHeldKeys()
    {
        var part = new MidiPart("Fixture", [new(0, 300, 60, 0, 0), new(200, 700, 60, 0, 0), new(201, 800, 67, 0, 0)]);
        var exercise = MidiPractice.Build(part, new MidiClock(500, [])).ExerciseFor("Repeat", 1, 2);
        var preview = new ExercisePreview(exercise);
        var events = new List<(int Key, bool Pressed)>();
        void Play(PianoNote key, byte velocity) => events.Add((key.Midi, velocity != 0));
        Assert.True(preview.Advance(0.35, Play));
        Assert.Equal([(60, true), (60, true), (67, true)], events);
        preview.Stop(Play);
        Assert.Empty(preview.Held);
        Assert.False(preview.Advance(5, Play));
        Assert.Equal([(60, true), (60, true), (67, true), (60, false), (67, false)], events);
    }

    [Fact]
    public void PlaybackAfterSeekingStartsAtTheChosenStep()
    {
        var preview = new ExercisePreview(Exercise.Presets[0], startStep: 2);
        var notes = new List<PianoNote>();
        Assert.True(preview.Advance(0, (note, velocity) => { if (velocity != 0) notes.Add(note); }));
        Assert.Equal(new PianoNote(64), Assert.Single(notes));
        Assert.Equal(2, preview.CurrentStep);
    }

    [Fact]
    public void StopRetainsTheCurrentStepAfterSeekingAndPlayingThroughARest()
    {
        var part = new MidiPart("Fixture", [new(0, 100, 60, 0, 0), new(400, 500, 62, 0, 0),
            new(1_100, 1_200, 64, 0, 0), new(2_000, 2_200, 65, 0, 0)]);
        var exercise = MidiPractice.Build(part, new MidiClock(500, [])).ExerciseFor("Test", 1, 4);
        var preview = new ExercisePreview(exercise, startStep: 1);
        Assert.True(preview.Advance(0.83, (_, _) => { }));
        Assert.Empty(preview.Held);
        Assert.Equal(2, preview.CurrentStep);
        preview.Stop((_, _) => { });
        var practice = new Practice(exercise);
        practice.Seek(preview.CurrentStep);
        Assert.Equal(2, practice.Completed);
        Assert.Equal([new PianoNote(64)], practice.ExpectedStep);
        var resumed = new ExercisePreview(exercise, preview.CurrentStep);
        var notes = new List<PianoNote>();
        Assert.True(resumed.Advance(0, (note, velocity) => { if (velocity != 0) notes.Add(note); }));
        Assert.Equal(new PianoNote(64), Assert.Single(notes));
    }

    [Theory]
    [InlineData("Full", 0.42)]
    [InlineData("Half", 0.84)]
    [InlineData("Quarter", 1.68)]
    public void SpeedControlsWhenTheNextNoteStarts(string value, double secondNoteAt)
    {
        var clock = new PlaybackClock(Enum.Parse<PlaybackSpeed>(value));
        var preview = new ExercisePreview(Exercise.Presets[0]);
        var keys = new List<PianoNote>();
        void Play(PianoNote key, byte velocity) { if (velocity != 0) keys.Add(key); }
        Assert.True(preview.Advance(clock.At(secondNoteAt - 0.005), Play));
        Assert.Equal(new PianoNote(60), Assert.Single(keys));
        Assert.True(preview.Advance(clock.At(secondNoteAt), Play));
        Assert.Equal([new PianoNote(60), new PianoNote(62)], keys);
    }

    [Fact]
    public void ChangingSpeedKeepsTheCurrentSongPosition()
    {
        var clock = new PlaybackClock();
        clock.ChangeSpeed(PlaybackSpeed.Half, 3);
        Assert.Equal(3, clock.At(3));
        clock.ChangeSpeed(PlaybackSpeed.Quarter, 7);
        Assert.Equal(5, clock.At(7));
        Assert.Equal(6, clock.At(11));
    }
}
