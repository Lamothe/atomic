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

    [Fact]
    public void SeekingDropsPendingAndQueuedAttacksButKeepsTheConnectionAndHeldKeys()
    {
        var seek = new InputSeekGate();
        var epoch = seek.Epoch;
        var frames = new List<AudioFrame>();
        var tracker = new MidiKeyTracker(frame => frames.Add(frame with { InputEpoch = epoch }));
        var practice = new Practice(new Exercise("test", [[new PianoNote(60)], [new PianoNote(64), new PianoNote(67)]]));

        tracker.Push([0x90, 60, 90], 0);
        tracker.Advance(65); // A frame can be waiting in the UI queue when the seek starts.
        tracker.Push([0x90, 64, 90], 72); // An uncommitted chord may already be in the MIDI tracker.
        seek.Suspend();
        epoch = seek.Epoch;
        tracker.DiscardAttempt();
        tracker.Push([0x90, 67, 90], 85, acceptAttack: false);
        tracker.Advance(150);
        practice.Seek(1);
        seek.Resume();
        epoch = seek.Epoch;
        tracker.DiscardAttempt();

        Assert.Empty(frames.Where(frame => seek.Accepts(frame.InputEpoch)).SelectMany(frame => frame.NewNotes));
        tracker.Push([0x80, 64, 0], 180);
        tracker.Push([0x90, 67, 95], 185); // G4 is still held: no new strike.
        tracker.Push([0x80, 67, 0], 190);
        tracker.Advance(250);
        Assert.Empty(frames.Where(frame => seek.Accepts(frame.InputEpoch)).SelectMany(frame => frame.NewNotes));
        tracker.Push([0x90, 64, 90], 251);
        tracker.Push([0x90, 67, 90], 262);
        tracker.Advance(314);
        var fresh = Assert.Single(frames, frame => seek.Accepts(frame.InputEpoch) && frame.NewNotes.Count > 0);
        Assert.True(practice.Play(fresh.NewNotes)!.Correct);
        Assert.Equal(2, practice.Completed);
    }
}
