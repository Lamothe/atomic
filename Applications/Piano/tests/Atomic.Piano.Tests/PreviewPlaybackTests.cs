using Xunit;

namespace Atomic.Piano.Tests;

public sealed class PreviewPlaybackTests
{
    [Theory]
    [InlineData("Full", 42)]
    [InlineData("Half", 84)]
    [InlineData("Quarter", 168)]
    public void NotesFollowAudioBlocksWithoutAnyDrawing(string speed, int nextBlock)
    {
        var preview = new PreviewPlayback(new ExercisePreview(Exercise.Presets[0]), Enum.Parse<PlaybackSpeed>(speed));
        var starts = new List<(int Block, PianoNote Note)>();
        var block = 0;
        for (; block <= nextBlock; block++)
            Assert.True(preview.AdvanceBlock((note, velocity) => { if (velocity != 0) starts.Add((block, note)); }));
        Assert.Equal([(0, new PianoNote(60)), (nextBlock, new PianoNote(62))], starts);
        Assert.Equal(1, preview.Frame.Step);
        Assert.Equal([new PianoNote(62)], preview.Frame.Held.Select(key => key.Note));
    }

    [Fact]
    public void SpeedChangeAndStopKeepThePublishedPositionAndReleaseNotes()
    {
        var preview = new PreviewPlayback(new ExercisePreview(Exercise.Presets[0], startStep: 2), PlaybackSpeed.Full);
        var on = new HashSet<PianoNote>();
        void Play(PianoNote note, byte velocity)
        {
            if (velocity != 0) on.Add(note);
            else on.Remove(note);
        }
        for (var i = 0; i < 11; i++)
            preview.AdvanceBlock(Play);
        var before = preview.Frame;
        preview.ChangeSpeed(PlaybackSpeed.Half);
        preview.AdvanceBlock(Play);
        Assert.Equal(2, preview.Frame.Step);
        Assert.InRange(preview.Frame.SongSeconds - before.SongSeconds, 0, 0.03);
        Assert.NotEmpty(on);
        var position = preview.Frame.SongSeconds;
        preview.Stop(Play);
        Assert.Empty(on);
        Assert.Empty(preview.Frame.Held);
        Assert.False(preview.Frame.Playing);
        Assert.Equal(position, preview.Frame.SongSeconds);
    }

    [Fact]
    public void PreviewFromASectionUsesTimeRelativeToTheExerciseAndKeepsMovingOnTheLastNote()
    {
        var part = new MidiPart("fixture", [new(5_000, 5_080, 60, 0, 0), new(6_000, 9_000, 64, 0, 0)]);
        var exercise = MidiPractice.Build(part, new MidiClock(500, [])).ExerciseFor("fixture", 1, 2);
        var preview = new PreviewPlayback(new ExercisePreview(exercise, startStep: 1), PlaybackSpeed.Full);
        Assert.Equal(1, preview.Frame.SongSeconds);
        for (var i = 0; i <= 180; i++)
            Assert.True(preview.AdvanceBlock((_, _) => { }));
        Assert.Equal(1, preview.Frame.Step);
        Assert.Equal(2.8, preview.Frame.SongSeconds, precision: 8);
    }

    [Fact]
    public void ExternalClockPreservesStrikeVelocitiesAndReleasesEveryHeldKeyOnStop()
    {
        var part = new MidiPart("fixture", [new(0, 1_000, 60, 0, 0, Velocity: 38),
            new(0, 1_000, 64, 0, 0, Velocity: 87), new(500, 1_000, 67, 0, 0, Velocity: 59)]);
        var exercise = MidiPractice.Build(part, new MidiClock(500, [])).ExerciseFor("fixture", 1, 2);
        var preview = new PreviewPlayback(new ExercisePreview(exercise), PlaybackSpeed.Half);
        var events = new List<(int Key, byte Velocity)>();
        void Send(PianoNote note, byte velocity) => events.Add((note.Midi, velocity));
        Assert.True(preview.AdvanceAt(0, Send));
        Assert.Equal([(60, (byte)38), (64, (byte)87)], events);
        preview.ChangeSpeed(PlaybackSpeed.Full, elapsed: 0.6);
        Assert.True(preview.AdvanceAt(0.79, Send));
        Assert.Equal(2, events.Count);
        Assert.True(preview.AdvanceAt(0.8, Send));
        Assert.Equal((67, (byte)59), events[^1]);
        preview.Stop(Send);
        Assert.Equal([(60, (byte)0), (64, (byte)0), (67, (byte)0)], events.Skip(3));
        Assert.False(preview.Frame.Playing);
        Assert.Empty(preview.Frame.Held);
    }
}
