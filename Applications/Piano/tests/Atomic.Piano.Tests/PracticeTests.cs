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
    public void StepCounterFollowsTheVisiblePositionWithoutChangingPracticeProgress()
    {
        Assert.Equal((0, 0), new Practice(new Exercise("", [])).StepCounter(null, null));
        Assert.True(Exercise.TryParse("C4 D4 E4 F4 G4", out var exercise, out _));
        var practice = new Practice(exercise!);
        var preview = new ExercisePreview(exercise!);
        Assert.Equal((1, 5), practice.StepCounter(null, null));
        preview.Advance(0.9, (_, _) => { });
        Assert.Equal((3, 5), practice.StepCounter(null, preview.CurrentStep));
        Assert.Equal((4, 5), practice.StepCounter(3, preview.CurrentStep));
        Assert.Equal((1, 5), practice.StepCounter(null, null));
        practice.Seek(3);
        Assert.Equal((4, 5), practice.StepCounter(null, null));
        while (practice.ExpectedStep is { } expected)
            practice.Play(expected);
        Assert.Equal((5, 5), practice.StepCounter(null, null));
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
    public void TwoNoteHarmonyUsesTheTwinkleMelody()
    {
        var tune = Exercise.Presets.Single(e => e.Name == "Twinkle, Twinkle");
        var harmony = Exercise.Presets.Single(e => e.Name == "Twinkle, Twinkle (two-note harmony)");
        Assert.All(harmony.Steps, step => Assert.Equal(2, step.Count));
        Assert.Equal(tune.Steps.Select(step => step[0]), harmony.Steps.Select(step => step[^1]));
    }

    [Fact]
    public void KeyboardCoversAll88Keys()
    {
        var keys = KeyboardLayout.AtWidth(520);
        Assert.Equal(88, keys.Length);
        Assert.Equal(52, keys.Count(k => !k.Note.IsBlack));
        Assert.Equal(21, keys[0].Note.Midi);
        Assert.Equal(108, keys[^1].Note.Midi);
        Assert.Equal(520, keys[^1].X + keys[^1].Width);
        Assert.True(keys[1].Note.IsBlack);
        Assert.Equal(10, keys[1].X + keys[1].Width / 2);
        Assert.All(keys, key => Assert.InRange(key.X + key.Width, 0, 520));
    }
}
