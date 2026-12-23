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
        public TouchscreenAxes? Touchscreen { get; set; }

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

        public Task Send(ushort type, ushort code, int value = 0, long timeMs = 0)
        {
            var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _events.Add((new InputEvent(timeMs / 1000, timeMs % 1000 * 1000, type, code, value), processed));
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

        public TouchscreenAxes? GetTouchscreenAxes(IInputDevice device) => ((FakeDevice)device).Touchscreen;
    }

    [Fact]
    public async Task Touchscreen_GreeterTapUsesAbsolutePositionFromTheWholeFrame()
    {
        var source = new FakeSource();
        var digitiser = source.Add("touchscreen", keyboard: false, pointer: false);
        digitiser.Touchscreen = new TouchscreenAxes(new AbsoluteAxis(100, 100, 1100), new AbsoluteAxis(-250, -250, 750));
        var scene = new Scene { OutputSize = (1001, 501), Scale = 2 };
        var seat = new SeatState();
        var clicks = new List<(int X, int Y)>();
        using var input = new InputThread(scene, seat, () => { }, source: source,
            greeterKey: (_, _) => { }, greeterClick: (x, y) => clicks.Add((x, y)));
        input.Discover();
        Assert.True(seat.HasPointerDevice);
        input.Start();

        await digitiser.Press(InputConstants.ButtonTouch);
        await digitiser.Send(InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 950);
        await digitiser.Send(InputConstants.EventAbsolute, InputConstants.AbsoluteX, 350);
        await digitiser.Send(InputConstants.EventAbsolute, InputConstants.AbsoluteY, 500);
        Assert.Empty(clicks);
        await digitiser.Send(InputConstants.EventSyn, InputConstants.SynReport);
        Assert.Equal([(250, 375)], clicks);

        await digitiser.Send(InputConstants.EventAbsolute, InputConstants.AbsoluteX, 900);
        await digitiser.Send(InputConstants.EventSyn, InputConstants.SynReport);
        Assert.Equal((800, 375), input.Router.Cursor);
        await digitiser.Release(InputConstants.ButtonTouch);
        await digitiser.Send(InputConstants.EventSyn, InputConstants.SynReport);
        Assert.Equal([(250, 375)], clicks);

        await digitiser.Send(InputConstants.EventAbsolute, InputConstants.AbsoluteX, -500);
        await digitiser.Send(InputConstants.EventAbsolute, InputConstants.AbsoluteY, 2000);
        await digitiser.Press(InputConstants.ButtonTouch);
        await digitiser.Send(InputConstants.EventSyn, InputConstants.SynReport);
        Assert.Equal([(250, 375), (0, 500)], clicks);
    }

    [Fact]
    public async Task Touchscreen_DropsIncompleteAndStaleContactFramesOnOverrun()
    {
        var source = new FakeSource();
        var digitiser = source.Add("touchscreen", keyboard: false, pointer: false);
        digitiser.Touchscreen = new TouchscreenAxes(new AbsoluteAxis(20, 0, 100), new AbsoluteAxis(30, 0, 100));
        var clicks = 0;
        using var input = new InputThread(new Scene(), new SeatState(), () => { }, source: source,
            greeterKey: (_, _) => { }, greeterClick: (_, _) => clicks++);
        input.Discover();
        input.Start();

        await digitiser.Press(InputConstants.ButtonTouch);
        await digitiser.Send(InputConstants.EventSyn, InputConstants.SynDropped);
        await digitiser.Send(InputConstants.EventSyn, InputConstants.SynReport);
        Assert.Equal(0, clicks);

        await digitiser.Release(InputConstants.ButtonTouch);
        await digitiser.Send(InputConstants.EventSyn, InputConstants.SynReport);
        await digitiser.Press(InputConstants.ButtonTouch);
        await digitiser.Send(InputConstants.EventSyn, InputConstants.SynReport);
        Assert.Equal(1, clicks);

        await digitiser.Send(InputConstants.EventSyn, InputConstants.SynDropped);
        await digitiser.Send(InputConstants.EventSyn, InputConstants.SynReport);
        await digitiser.Release(InputConstants.ButtonTouch);
        await digitiser.Send(InputConstants.EventSyn, InputConstants.SynReport);
        await digitiser.Press(InputConstants.ButtonTouch);
        await digitiser.Send(InputConstants.EventSyn, InputConstants.SynReport);
        Assert.Equal(2, clicks);
    }

    private sealed class TouchDesktop : IDisposable
    {
        private readonly InputTests.Harness _harness = new();
        private readonly InputThread _input;
        private readonly FakeDevice _digitiser;

        public TouchDesktop()
        {
            _harness.BindXdg();
            _harness.MapWindow(8, 11, 12);
            _harness.BindDragSource();
            var source = new FakeSource();
            _digitiser = source.Add("touchscreen", keyboard: false, pointer: false);
            var (width, height) = _harness.Scene.OutputSize;
            _digitiser.Touchscreen = new TouchscreenAxes(new AbsoluteAxis(100, 0, width - 1), new AbsoluteAxis(120, 0, height - 1));
            _input = new InputThread(_harness.Scene, _harness.Seat, () => { }, source: source);
            _input.Discover();
            _input.Start();
        }

        private Task Sync(long atMs) => _digitiser.Send(InputConstants.EventSyn, InputConstants.SynReport, timeMs: atMs);

        public async Task Down(long atMs)
        {
            await _digitiser.Send(InputConstants.EventKey, InputConstants.ButtonTouch, InputConstants.KeyPressed, atMs);
            await Sync(atMs);
        }

        public async Task Lift(long atMs)
        {
            await _digitiser.Send(InputConstants.EventKey, InputConstants.ButtonTouch, InputConstants.KeyReleased, atMs);
            await Sync(atMs);
        }

        public async Task MoveTo(int x, long atMs)
        {
            await _digitiser.Send(InputConstants.EventAbsolute, InputConstants.AbsoluteX, x, atMs);
            await Sync(atMs);
        }

        public Task Drop(long atMs) => _digitiser.Send(InputConstants.EventSyn, InputConstants.SynDropped, timeMs: atMs);
        public void SuspendAndResume()
        {
            _input.Suspend();
            _input.Resume();
        }
        public async Task Unplug()
        {
            _digitiser.Disconnect();
            await _digitiser.Removed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        public void NoButton() => Assert.DoesNotContain((22u, "button"), _harness.CollectUntilRoundTrip());

        public void ExpectButton(ushort code, bool pressed)
        {
            var button = _harness.Client.ReadUntil(22, "button");
            Assert.Equal((uint)code, button.Arguments[2].AsUInt32());
            Assert.Equal(pressed ? 1u : 0u, button.Arguments[3].AsUInt32());
        }

        public (int X, int Y) Cursor => _input.Router.Cursor;
        public void Dispose()
        {
            _input.Dispose();
            _harness.Dispose();
        }
    }

    [Theory]
    [InlineData(500)]
    [InlineData(900)]
    public async Task Touchscreen_LongPressRightClicksOnceOnlyOnLift(int durationMs)
    {
        using var desktop = new TouchDesktop();
        const int startMs = 970; // The kernel timestamps cross a second boundary.
        await desktop.Down(startMs);
        await desktop.MoveTo(103, startMs + 500);
        desktop.NoButton();
        await desktop.Lift(startMs + durationMs);
        desktop.ExpectButton(InputConstants.ButtonRight, pressed: true);
        desktop.ExpectButton(InputConstants.ButtonRight, pressed: false);
        desktop.NoButton();
        Assert.Equal((100, 120), desktop.Cursor);
    }

    [Fact]
    public async Task Touchscreen_QuickTapSendsOnlyALeftClick()
    {
        using var desktop = new TouchDesktop();
        await desktop.Down(970);
        desktop.NoButton();
        await desktop.Lift(1469);
        desktop.ExpectButton(InputConstants.ButtonLeft, pressed: true);
        desktop.ExpectButton(InputConstants.ButtonLeft, pressed: false);
        desktop.NoButton();
    }

    [Theory]
    [InlineData(50)]
    [InlineData(900)]
    public async Task Touchscreen_MovementStartsALeftDragEvenAfterALongHold(int holdMs)
    {
        using var desktop = new TouchDesktop();
        await desktop.Down(0);
        await desktop.MoveTo(103, holdMs);
        desktop.NoButton();
        await desktop.MoveTo(140, holdMs + 10);
        desktop.ExpectButton(InputConstants.ButtonLeft, pressed: true);
        Assert.Equal((140, 120), desktop.Cursor);
        await desktop.MoveTo(100, holdMs + 20); // Returning to the start doesn't turn a drag into a click.
        desktop.NoButton();
        await desktop.Lift(1200);
        desktop.ExpectButton(InputConstants.ButtonLeft, pressed: false);
        desktop.NoButton();
    }

    [Theory]
    [InlineData("overrun")]
    [InlineData("unplug")]
    [InlineData("suspend")]
    public async Task Touchscreen_LostContactNeverRightClicks(string cause)
    {
        using var desktop = new TouchDesktop();
        await desktop.Down(0);
        switch (cause)
        {
            case "overrun":
                await desktop.Drop(800);
                await desktop.Lift(900);
                break;
            case "unplug":
                await desktop.Unplug();
                break;
            case "suspend":
                desktop.SuspendAndResume();
                await desktop.Lift(900);
                break;
        }
        desktop.NoButton();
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
