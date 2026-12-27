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
            Assert.True(preview.AdvanceBlock((note, pressed) => { if (pressed) starts.Add((block, note)); }));
        Assert.Equal([(0, new PianoNote(60)), (nextBlock, new PianoNote(62))], starts);
        Assert.Equal(1, preview.Frame.Step);
        Assert.Equal([new PianoNote(62)], preview.Frame.Sounding);
    }

    [Fact]
    public void SpeedChangeAndStopKeepThePublishedPositionAndReleaseNotes()
    {
        var preview = new PreviewPlayback(new ExercisePreview(Exercise.Presets[0], startStep: 2), PlaybackSpeed.Full);
        var on = new HashSet<PianoNote>();
        void Play(PianoNote note, bool pressed)
        {
            if (pressed) on.Add(note);
            else on.Remove(note);
        }
        for (var i = 0; i < 11; i++)
            preview.AdvanceBlock(Play);
        var before = preview.Frame;
        preview.ChangeSpeed(PlaybackSpeed.Half);
        preview.AdvanceBlock(Play);
        Assert.Equal(2, preview.Frame.Step);
        Assert.InRange(preview.Frame.Position - before.Position, 0, 0.03);
        Assert.NotEmpty(on);
        var position = preview.Frame.Position;
        preview.Stop(Play);
        Assert.Empty(on);
        Assert.Empty(preview.Frame.Sounding);
        Assert.False(preview.Frame.Playing);
        Assert.Equal(position, preview.Frame.Position);
    }
}
