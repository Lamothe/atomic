using System.Collections.Concurrent;
using Atomic.Desktop.Input;

namespace Atomic.Desktop.Compositor.Tests;

/// <summary>
/// Device lifecycle around a VT switch: hot-plug while running grabs the
/// new device immediately; hot-plug while parked on another VT joins
/// ungrabbed and is grabbed on resume; and a failed grab or ungrab is
/// re-tried by the sweep until it sticks. A parked session must never
/// hold input hostage from the console it handed the screen to.
/// </summary>
public sealed class InputThreadTests
{
    private sealed class FakeDevice(string name) : IInputDevice
    {
        public string Name { get; } = name;

        private readonly BlockingCollection<(InputEvent Event, TaskCompletionSource Processed)> _events = new();
        private TaskCompletionSource? _previous;
        public TaskCompletionSource Removed { get; } = new();
        public IReadOnlySet<ushort> PressedKeys { get; set; } = new HashSet<ushort>();

        public int Grabs { get; private set; }

        public int Ungrabs { get; private set; }

        public bool FailNextGrab { get; set; }

        public bool FailNextUngrab { get; set; }

        public void Grab()
        {
            if (FailNextGrab)
            {
                FailNextGrab = false;
                throw new IOException("simulated grab failure");
            }

            Grabs++;
        }

        public void Ungrab()
        {
            if (FailNextUngrab)
            {
                FailNextUngrab = false;
                throw new IOException("simulated ungrab failure");
            }

            Ungrabs++;
        }

        public InputEvent ReadEvent()
        {
            _previous?.TrySetResult();
            try
            {
                var (input, processed) = _events.Take();
                _previous = processed;
                return input;
            }
            catch (InvalidOperationException)
            {
                throw new IOException("simulated disconnect");
            }
        }

        public IReadOnlySet<ushort> ReadPressedKeys() => PressedKeys;

        public Task Send(ushort type, ushort code, int value = 0)
        {
            var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _events.Add((new InputEvent(0, 0, type, code, value), processed));
            return processed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public Task Press(ushort code) => Send(InputConstants.EventKey, code, InputConstants.KeyPressed);

        public Task Release(ushort code) => Send(InputConstants.EventKey, code, InputConstants.KeyReleased);

        public void Disconnect() => _events.CompleteAdding();

        public void Dispose()
        {
            Disconnect();
            Removed.TrySetResult();
        }
    }

    private sealed class FakeSource : IDeviceSource
    {
        private readonly Dictionary<string, FakeDevice> _devices = new();
        private readonly HashSet<string> _keyboards = new();
        private readonly HashSet<string> _pointers = new();

        public FakeDevice Add(string path, bool keyboard, bool pointer)
        {
            var device = new FakeDevice(path);
            _devices[path] = device;
            if (keyboard)
            {
                _keyboards.Add(path);
            }

            if (pointer)
            {
                _pointers.Add(path);
            }

            return device;
        }

        public IReadOnlyList<string> EnumeratePaths() => [.. _devices.Where(item => !item.Value.Removed.Task.IsCompleted).Select(item => item.Key)];

        public IInputDevice? TryOpen(string path) => _devices.GetValueOrDefault(path);

        public bool IsKeyboard(IInputDevice device) => _keyboards.Contains(device.Name);

        public bool IsPointer(IInputDevice device) => _pointers.Contains(device.Name);
    }

    [Fact]
    public async Task HeldModifier_OwnershipSurvivesMultipleKeyboardsAndClearsOnRemoval()
    {
        var source = new FakeSource();
        var first = source.Add("event0", keyboard: true, pointer: false);
        var second = source.Add("event1", keyboard: true, pointer: false);
        var switches = new List<int>();
        using var input = new InputThread(new Scene(), new SeatState(), () => { }, switchVt: switches.Add, source: source);
        input.Discover();
        input.Start();

        await first.Press(InputConstants.KeyLeftAlt);
        await second.Press(InputConstants.KeyLeftAlt);
        await second.Release(InputConstants.KeyLeftAlt);
        await second.Press(InputConstants.KeyLeftCtrl);
        await second.Press(InputConstants.KeyF1);
        await second.Release(InputConstants.KeyF1);
        Assert.Equal([1], switches);

        first.Disconnect();
        await first.Removed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await second.Press(InputConstants.KeyF1);
        Assert.Equal([1], switches);
    }

    [Fact]
    public async Task QueueOverrun_DiscardsPartialPacketAndDoesNotInventPresses()
    {
        var source = new FakeSource();
        var keyboard = source.Add("event0", keyboard: true, pointer: false);
        var events = new List<(ushort Code, int Value)>();
        using var input = new InputThread(new Scene(), new SeatState(), () => { }, source: source,
            greeterKey: (code, value) => events.Add((code, value)));
        input.Discover();
        input.Start();

        await keyboard.Press(InputConstants.KeyLeftShift);
        await keyboard.Send(InputConstants.EventSyn, InputConstants.SynDropped);
        await keyboard.Press(InputConstants.KeyA);
        keyboard.PressedKeys = new HashSet<ushort> { InputConstants.KeyA };
        await keyboard.Send(InputConstants.EventSyn, InputConstants.SynReport);
        await keyboard.Press(InputConstants.KeyA);
        await keyboard.Send(InputConstants.EventKey, InputConstants.KeyA, InputConstants.KeyRepeated);
        await keyboard.Release(InputConstants.KeyA);
        await keyboard.Press(InputConstants.KeyA);
        await keyboard.Release(InputConstants.KeyA);

        Assert.Equal([
            (InputConstants.KeyLeftShift, InputConstants.KeyPressed),
            (InputConstants.KeyLeftShift, InputConstants.KeyReleased),
            (InputConstants.KeyA, InputConstants.KeyPressed),
            (InputConstants.KeyA, InputConstants.KeyReleased),
        ], events);
    }

    [Fact]
    public async Task PhysicalDragRelease_IsRecordedWithoutAWaylandDataDrag()
    {
        var source = new FakeSource();
        var mouse = source.Add("drag diagnostic mouse", keyboard: false, pointer: true);
        using var input = new InputThread(new Scene(), new SeatState(), () => { }, source: source);
        input.Discover();
        input.Start();

        const string message = "Left button released after pointer motion from drag diagnostic mouse.";
        await mouse.Press(InputConstants.ButtonLeft);
        await mouse.Release(InputConstants.ButtonLeft);
        Assert.DoesNotContain(InputDiagnostics.Snapshot(), line => line.EndsWith(message, StringComparison.Ordinal));

        await mouse.Press(InputConstants.ButtonLeft);
        await mouse.Send(InputConstants.EventRelative, InputConstants.RelativeX, 20);
        await mouse.Release(InputConstants.ButtonLeft);
        Assert.Contains(InputDiagnostics.Snapshot(), line => line.EndsWith(message, StringComparison.Ordinal));
    }

    [Fact]
    public void HotPlug_WhileRunning_GrabsImmediately()
    {
        var source = new FakeSource();
        var keyboard = source.Add("event0", keyboard: true, pointer: false);
        using var input = new InputThread(new Scene(), new SeatState(), () => { }, source: source);
        input.Discover();
        Assert.Equal(1, keyboard.Grabs);

        var mouse = source.Add("event1", keyboard: false, pointer: true);
        input.PollHotPlug();
        Assert.Equal(1, mouse.Grabs);
    }

    [Fact]
    public void HotPlug_WhileSuspended_DefersTheGrabUntilResume()
    {
        var source = new FakeSource();
        var keyboard = source.Add("event0", keyboard: true, pointer: false);
        using var input = new InputThread(new Scene(), new SeatState(), () => { }, source: source);
        input.Discover();
        input.Suspend();
        Assert.Equal(1, keyboard.Ungrabs);

        // A mouse plugged in while parked must not be grabbed: the console
        // owns input until we are back.
        var mouse = source.Add("event1", keyboard: false, pointer: true);
        input.PollHotPlug();
        Assert.Equal(0, mouse.Grabs);

        input.Resume();
        Assert.Equal(1, mouse.Grabs);
        Assert.Equal(2, keyboard.Grabs);
    }

    [Fact]
    public void FailedGrab_IsRetriedByTheSweep()
    {
        var source = new FakeSource();
        var mouse = source.Add("event0", keyboard: false, pointer: true);
        mouse.FailNextGrab = true;
        using var input = new InputThread(new Scene(), new SeatState(), () => { }, source: source);
        input.Discover();
        Assert.Equal(0, mouse.Grabs); // first attempt failed

        input.PollHotPlug(); // the sweep reconciles the grab
        Assert.Equal(1, mouse.Grabs);
    }

    [Fact]
    public void FailedUngrab_IsRetriedByTheSweep()
    {
        var source = new FakeSource();
        var keyboard = source.Add("event0", keyboard: true, pointer: false);
        using var input = new InputThread(new Scene(), new SeatState(), () => { }, source: source);
        input.Discover();
        keyboard.FailNextUngrab = true;
        input.Suspend();
        Assert.Equal(0, keyboard.Ungrabs); // the switch-time ungrab failed

        input.PollHotPlug(); // the sweep must not leave the console starved
        Assert.Equal(1, keyboard.Ungrabs);
    }
}
