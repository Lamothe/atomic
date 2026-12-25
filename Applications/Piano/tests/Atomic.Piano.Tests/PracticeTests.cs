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
    [InlineData("C4++E4")]
    [InlineData("C4+C4")]
    [InlineData("[C4 E4")]
    [InlineData("[C4+D4+E4+F4+G4]")]
    public void RejectsInvalidSequences(string text)
    {
        Assert.False(Exercise.TryParse(text, out var exercise, out var error));
        Assert.Null(exercise);
        Assert.NotNull(error);
    }

    [Fact]
    public void ParsesChordsJoinedWithPlusOrInBrackets()
    {
        Assert.True(Exercise.TryParse("C4 [E4+G4] [A3 C4] D4", out var exercise, out var error));
        Assert.Null(error);
        Assert.Equal(
            [[new PianoNote(60)], [new PianoNote(64), new PianoNote(67)], [new PianoNote(57), new PianoNote(60)], [new PianoNote(62)]],
            exercise!.Steps);
    }

    [Fact]
    public void WrongNotesAndOctavesDoNotAdvance()
    {
        Assert.True(Exercise.TryParse("C4, c4\tEb4", out var exercise, out _));
        var practice = new Practice(exercise!);
        var wrong = practice.Play([new(48)])!;
        Assert.False(wrong.Correct);
        Assert.Equal([new PianoNote(60)], wrong.Missing);
        Assert.Equal(0, practice.Completed);
        Assert.True(practice.Play([new(60)])!.Correct);
        Assert.Equal(1, practice.Completed);
        Assert.Equal([new PianoNote(60)], practice.ExpectedStep);
        practice.Play([new(60)]);
        Assert.Equal([new PianoNote(63)], practice.ExpectedStep);
        practice.Play([new(63)]);
        Assert.Null(practice.ExpectedStep);
        Assert.Null(practice.Play([new(62)]));
        Assert.Equal(3, practice.Completed);
        practice.Restart();
        Assert.Equal([new PianoNote(60)], practice.ExpectedStep);
    }

    [Fact]
    public void ChordsMustBeCompleteAndExactToAdvance()
    {
        Assert.True(Exercise.TryParse("[C4+E4+G4] D4", out var exercise, out _));
        var practice = new Practice(exercise!);

        var partial = practice.Play([new(60), new(64)])!;
        Assert.False(partial.Correct);
        Assert.Equal([new PianoNote(67)], partial.Missing);
        Assert.Equal(0, practice.Completed);

        var extra = practice.Play([new(60), new(64), new(67), new(69)])!;
        Assert.False(extra.Correct);
        Assert.Equal([new PianoNote(69)], extra.Extra);
        Assert.Equal(0, practice.Completed);

        // The order the notes are reported in does not matter.
        Assert.True(practice.Play([new(67), new(60), new(64)])!.Correct);
        Assert.Equal(1, practice.Completed);
        Assert.Equal([new PianoNote(62)], practice.ExpectedStep);
    }

    [Fact]
    public void ChopsticksIsATwoNoteChordExercise()
    {
        var exercise = Exercise.Presets.Single(e => e.Name.StartsWith("Chopsticks", StringComparison.Ordinal));
        Assert.Equal(42, exercise.Steps.Count);
        Assert.All(exercise.Steps, step => Assert.Equal(2, step.Count));
        Assert.Equal([new PianoNote(57), new PianoNote(60)], exercise.Steps[0]);
        // The upper note of each chord is the Chopsticks melody.
        var melody = exercise.Steps.Select(step => step[^1]).ToArray();
        Assert.Equal(
            [60, 60, 67, 67, 69, 69, 67, 65, 65, 64, 64, 62, 62, 60],
            melody.Take(14).Select(note => note.Midi).ToArray());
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
            var zoom = KeyboardRange.AroundStep([key.Note]);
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
