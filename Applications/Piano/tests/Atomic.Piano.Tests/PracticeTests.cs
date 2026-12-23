using Xunit;

namespace Atomic.Piano.Tests;

public sealed class PracticeTests
{
    [Theory]
    [InlineData("A0", 21, "A0")]
    [InlineData("b♭3", 58, "A♯3")]
    [InlineData("D#4", 63, "D♯4")]
    [InlineData("B#7", 108, "C8")]
    [InlineData("C8", 108, "C8")]
    public void ParsesNamedNotes(string text, int midi, string label)
    {
        Assert.True(PianoNote.TryParse(text, out var note));
        Assert.Equal(midi, note.Midi);
        Assert.Equal(label, note.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("C4 G9")]
    [InlineData("C0")]
    [InlineData("C#8")]
    [InlineData("Q4")]
    public void RejectsInvalidSequences(string text)
    {
        Assert.False(Exercise.TryParse(text, out var exercise, out var error));
        Assert.Null(exercise);
        Assert.NotNull(error);
    }

    [Fact]
    public void WrongNotesAndOctavesDoNotAdvance()
    {
        Assert.True(Exercise.TryParse("C4, c4\tEb4", out var exercise, out _));
        var practice = new Practice(exercise!);
        Assert.Equal(new Attempt(new(48), false), practice.Play(new(48)));
        Assert.Equal(0, practice.Completed);
        Assert.Equal(new Attempt(new(60), true), practice.Play(new(60)));
        Assert.Equal(1, practice.Completed);
        Assert.Equal(new PianoNote(60), practice.Expected);
        practice.Play(new(60));
        Assert.Equal(new PianoNote(63), practice.Expected);
        practice.Play(new(63));
        Assert.Null(practice.Expected);
        Assert.Null(practice.Play(new(62)));
        Assert.Equal(3, practice.Completed);
        practice.Restart();
        Assert.Equal(new PianoNote(60), practice.Expected);
    }

    [Fact]
    public void KeyboardCoversAll88Keys()
    {
        var keys = KeyboardRange.Full.Layout(520).ToArray();
        Assert.Equal(88, keys.Length);
        Assert.Equal(52, keys.Count(k => !k.Note.IsBlack));
        Assert.Equal(21, keys[0].Note.Midi);
        Assert.Equal(108, keys[^1].Note.Midi);
        Assert.Equal(520, keys[^1].X + keys[^1].Width);
        Assert.True(keys[1].Note.IsBlack);
        Assert.Equal(10, keys[1].X + keys[1].Width / 2);
        foreach (var key in keys)
        {
            var zoom = KeyboardRange.Around(key.Note);
            Assert.True(zoom.Contains(key.Note));
            Assert.All(zoom.Layout(300), bounds => Assert.InRange(bounds.X, 0, 300));
        }
    }

    [Fact]
    public void AudioInputsExcludePlaybackMonitors()
    {
        var inputs = PulseAudio.ParseInputs("""
            [
                {"name":"monitor1","monitor_source":"speakers"},
                {"name":"monitor2","properties":{"device.class":"monitor"}},
                {"name":"hdmi.monitor"},
                {"name":"built_in", "description":"Built-in mic", "monitor_source":"n/a"},
                {"name":"usb", "description":"USB audio interface"}
            ]
            """);
        Assert.Equal([new("built_in", "Built-in mic"), new AudioInput("usb", "USB audio interface")], inputs);
    }
}
