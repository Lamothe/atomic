using Xunit;

namespace Atomic.Piano.Tests;

public sealed class MidiKeyTrackerTests
{
    [Fact]
    public void ExactKeysAdvancePracticeWithUpToTwoHandsWithoutMicrophone()
    {
        int[] keys = [48, 52, 55, 60, 64, 67];
        var exercise = new Exercise("MIDI test", [keys.Select(key => new PianoNote(key)).ToArray(), [new PianoNote(62)]]);
        var practice = new Practice(exercise);
        var attempts = new List<Attempt>();
        var tracker = new MidiKeyTracker(frame =>
        {
            if (frame.NewNotes.Count > 0)
                attempts.Add(practice.Play(frame.NewNotes)!);
        });
        for (var i = 0; i < keys.Length; i++)
            tracker.Push([0x90, (byte)keys[i], 100], i * 6);
        tracker.Advance(60);
        tracker.Push([0x90, 62, 100], 85); // The previous notes are still held.
        tracker.Advance(150);
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts, attempt => Assert.True(attempt.Correct));
        Assert.Equal(2, practice.Completed);
    }

    [Fact]
    public void FastTapsRepeatsAndVelocityZeroReleasesRegisterSeparately()
    {
        var frames = new List<AudioFrame>();
        var tracker = new MidiKeyTracker(frames.Add);
        tracker.Push([0x90, 60, 97], 0);
        tracker.Push([0x90, 60, 0], 15);
        tracker.Push([0x90, 60, 105], 24);
        tracker.Push([0x80, 60, 43], 36);
        tracker.Push([0x90, 62, 102], 40);
        tracker.Advance(100);
        Assert.Equal([60, 60, 62], frames.SelectMany(frame => frame.NewNotes).Select(note => note.Midi));
        Assert.Equal(62, Assert.Single(frames[^1].Active).Midi);
    }

    [Fact]
    public void LayeredChannelsDontDuplicateKeysAndPedalsDontBecomeNotes()
    {
        var frames = new List<AudioFrame>();
        var tracker = new MidiKeyTracker(frames.Add);
        tracker.Push([0x90, 60, 93], 0);
        tracker.Push([0x91, 60, 95], 1);
        tracker.Push([0xb0, 64, 127], 3);
        tracker.Advance(60);
        tracker.Push([0x80, 60, 62], 75);
        Assert.Equal(60, Assert.Single(frames[^1].Active).Midi);
        tracker.Push([0xb1, 123, 0], 90);
        Assert.Empty(frames[^1].Active);
        Assert.Equal(60, Assert.Single(frames.SelectMany(frame => frame.NewNotes)).Midi);
    }
}
