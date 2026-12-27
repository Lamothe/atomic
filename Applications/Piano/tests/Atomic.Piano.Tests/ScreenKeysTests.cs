using System.Buffers.Binary;
using Xunit;

namespace Atomic.Piano.Tests;

public sealed class ScreenKeysTests
{
    [Fact]
    public void HitTestingUsesBlackKeysAboveWhiteKeysAndIgnoresTheRoll()
    {
        var layout = KeyboardLayout.AtWidth(520);
        var black = layout[new PianoNote(61).Midi - PianoNote.Lowest];
        const int height = 500;
        var top = height - KeyboardLayout.KeyHeight(height);
        Assert.Equal(new PianoNote(61), KeyboardLayout.Hit(layout, 520, height, black.X + 0.8, top + 1));
        Assert.Equal(new PianoNote(60), KeyboardLayout.Hit(layout, 520, height, black.X + 0.8, height - 1));
        Assert.Null(KeyboardLayout.Hit(layout, 520, height, black.X, top - 1));
        Assert.Null(KeyboardLayout.Hit(layout, 520, height, 520, height - 1));
        Assert.Equal(new PianoNote(21), KeyboardLayout.Hit(layout, 520, height, 0, height - 1));
        Assert.Equal(new PianoNote(108), KeyboardLayout.Hit(layout, 520, height, 519, height - 1));
    }

    [Fact]
    public void TwoTouchesPlayOneChordAndCanRearticulateIt()
    {
        Assert.True(Exercise.TryParse("[C4+E4] [C4+E4]", out var exercise, out _));
        var practice = new Practice(exercise!);
        var keys = new ScreenKeys();
        for (var repeat = 0; repeat < 2; repeat++)
        {
            Assert.True(keys.Begin(1, new(64)));
            Assert.True(keys.Begin(2, new(60)));
            Assert.Equal([new PianoNote(60), new PianoNote(64)], keys.Held);
            Assert.True(practice.Play(keys.TakeStruck())!.Correct);
            Assert.True(keys.End(1));
            Assert.True(keys.End(2));
            Assert.Empty(keys.Held);
            Assert.Empty(keys.TakeStruck());
        }
        Assert.Equal(2, practice.Completed);
    }

    [Fact]
    public void DraggingAndSharedKeysOnlyReleaseTheLastContact()
    {
        var keys = new ScreenKeys();
        var c = new PianoNote(60);
        var d = new PianoNote(62);
        var transitions = new List<(PianoNote, bool)>();
        keys.KeyChanged += (note, pressed) => transitions.Add((note, pressed));
        Assert.False(keys.Begin(0, null));
        Assert.False(keys.Move(0, d));
        keys.Begin(0, c);
        keys.Begin(1, c);
        keys.Move(0, d);
        keys.End(1);
        keys.ReleaseAll();
        Assert.Equal([(c, true), (d, true), (c, false), (d, false)], transitions);
        Assert.Equal([c, d], keys.TakeStruck());
        Assert.Empty(keys.Held);
    }

    [Fact]
    public void EveryKeyHasAudiblePcmEvenIfReleasedBeforeTheFirstBlock()
    {
        var mixer = new PianoVoiceMixer();
        var pcm = new byte[PianoVoiceMixer.BlockSize * sizeof(short)];
        for (var midi = PianoNote.Lowest; midi <= PianoNote.Highest; midi++)
        {
            var key = new PianoNote(midi);
            mixer.SetKey(key, true);
            mixer.SetKey(key, false);
            var peak = 0;
            for (var i = 0; i < 18; i++)
            {
                mixer.Render(pcm);
                for (var s = 0; s < pcm.Length; s += sizeof(short))
                    peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(s))));
            }
            Assert.InRange(peak, 2_000, 16_384);
            Assert.False(mixer.IsSounding);
            Assert.All(pcm, sample => Assert.Equal(0, sample));
        }
    }

    [Fact]
    public void ChordMixesTwoVoicesWithoutCuttingEitherOff()
    {
        var mixer = new PianoVoiceMixer();
        var pcm = new byte[PianoVoiceMixer.BlockSize * sizeof(short)];
        var c = new PianoNote(60);
        var e = new PianoNote(64);
        mixer.SetKey(c, true);
        mixer.SetKey(e, true);
        for (var i = 0; i < 15; i++)
            mixer.Render(pcm);
        mixer.SetKey(c, false);
        for (var i = 0; i < 12; i++)
            mixer.Render(pcm);
        Assert.True(mixer.IsSounding);
        Assert.Contains(pcm, value => value != 0);
        mixer.SetKey(e, false);
        for (var i = 0; i < 12; i++)
            mixer.Render(pcm);
        Assert.False(mixer.IsSounding);
    }
}
