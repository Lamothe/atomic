using System.Net.Sockets;
using Atomic.Desktop.Input;

namespace Atomic.Desktop.Compositor;

/// <summary>
/// Discovers evdev devices synchronously (before clients bind, so seat
/// capabilities are right from the start), grabs them exclusively, and runs
/// one reader thread per device feeding the router. A watcher thread polls
/// for hot-plugged devices (mice plugged in mid-session): new devices get
/// the same open/classify/grab treatment and the seat re-announces its
/// capabilities; unplugged devices end their reader, leave the seat, and
/// their path is forgotten so a replug works. While the session is parked
/// on another VT, hot-plugged devices join ungrabbed — the console owns
/// input until Resume() grabs them with the rest.
/// </summary>
internal sealed partial class InputThread : IDisposable
{
    private const int DragMotionThreshold = 12;

    private sealed class DeviceEntry(IInputDevice device, string path, bool isKeyboard, bool isPointer, TouchscreenAxes? touchscreen)
    {
        public IInputDevice Device { get; } = device;

        public string Path { get; } = path;

        public bool IsKeyboard { get; } = isKeyboard;

        public bool IsPointer { get; } = isPointer;

        public TouchscreenPointer? Touchscreen { get; private set; } = touchscreen is { } axes ? new TouchscreenPointer(axes) : null;

        public void ResetTouchscreen(TouchscreenAxes? currentAxes)
        {
            if ((currentAxes ?? touchscreen) is { } calibration)
            {
                Touchscreen = new TouchscreenPointer(calibration);
            }
        }

        /// <summary>Whether the exclusive grab is held. Guarded by the device gate.</summary>
        public volatile bool Grabbed;
        public int GrabRetries;

        // These fields are only read or changed under the input gate.
        public readonly HashSet<ushort> Pressed = [];
        public readonly HashSet<ushort> Suppressed = [];
        public int Generation;
        public bool Resynchronizing;
        public bool HasTouchEvents;
    }

    private readonly object _devicesGate = new();
    private readonly SeatState[] _seats;
    private readonly object _inputGate = new();
    private readonly InputRouter _primaryRouter;
    private readonly InputRouter? _secondaryRouter;
    private volatile InputRouter _activeRouter;
    private readonly HashSet<ushort> _held = new();
    private readonly Dictionary<ushort, int> _deviceHolds = new();
    private int _inputGeneration;
    private (DeviceEntry Device, ushort Code)? _bareAlt;
    private int _leftButtonMotion;
    private readonly HashSet<ushort> _untilRelease = new();
    private readonly IDeviceSource _source;
    private readonly string _handoverRole;
    private readonly bool _isGreeter;
    private readonly List<DeviceEntry> _devices = new();
    private readonly HashSet<string> _knownPaths = new();
    private readonly List<Thread> _threads = new();
    private Thread? _watchThread;
    private volatile bool _disposed;
    private volatile bool _started;
    private bool _suspended; // guarded by _devicesGate
    private int _keyboardCount;
    private int _pointerCount;
    private int _touchCount;

    internal InputThread(Scene scene, SeatState seat, Action quit, Shell? shell = null, ScreenPower? screenPower = null, Action<int>? switchVt = null, IDeviceSource? source = null, Action<ushort, int>? greeterKey = null,
        (InputRouter Router, SeatState Seat)? secondary = null, Action<int, int>? greeterClick = null)
    {
        _source = source ?? new EvdevDeviceSource();
        _isGreeter = greeterKey is not null;
        _handoverRole = _isGreeter ? "greeter" : "desktop";
        _seats = secondary is { } other && other.Seat != seat ? [seat, other.Seat] : [seat];
        _primaryRouter = new InputRouter(scene, seat, quit, shell, screenPower, switchVt, greeterKey, greeterClick);
        _secondaryRouter = secondary?.Router;
        _secondaryRouter?.SetDesktopActive(false);
        _activeRouter = _primaryRouter;
    }

    internal InputRouter Router => _activeRouter;
    internal InputRouter PrimaryRouter => _primaryRouter;

    internal void RevealEmptyDesktopAfterUnlock()
    {
        lock (_inputGate) _activeRouter.RevealEmptyDesktopAfterUnlock();
    }

    // Do not accept control-socket input on the unlock screen.
    internal void Inject(InputEvent e)
    {
        lock (_inputGate)
        {
            if (_activeRouter.SessionLocked) throw new InvalidOperationException("Session is locked.");
            ProcessEvent(e, injected: true);
        }
    }


    internal void ProcessEvent(InputEvent e, bool touchpad = false, bool fromTouchscreen = false, bool injected = false)
    {
        if (_secondaryRouter is not { } secondary)
        {
            _primaryRouter.ProcessEvent(e, touchpad, fromTouchscreen, injected);
            return;
        }

        lock (_inputGate)
        {
            if (_activeRouter.Suspended)
            {
                return;
            }

            if (_activeRouter.SessionLocked)
            {
                _held.Clear();
                _untilRelease.Clear();
                _activeRouter.ProcessEvent(e, touchpad, fromTouchscreen, injected);
                return;
            }

            if (e.Type == InputConstants.EventKey)
            {
                var destination = e.Code switch
                {
                    InputConstants.ButtonExtra or InputConstants.ButtonForward => _primaryRouter,
                    InputConstants.ButtonSide or InputConstants.ButtonBack => secondary,
                    _ => null,
                };
                if (destination is not null)
                {
                    if (e.Value == InputConstants.KeyPressed)
                    {
                        if (destination != _activeRouter)
                        {
                            if (_touchGesture is { } touch)
                            {
                                _touchGesture = null;
                                ReleaseMissingInput(touch.Device, pressed: null);
                            }
                            _untilRelease.UnionWith(_held);
                            _activeRouter.SetDesktopActive(false);
                            destination.SetDesktopActive(true);
                            _activeRouter = destination;
                            Console.WriteLine($"atomic: input switched to {(destination == _primaryRouter ? "Sony" : "Dell")}");
                        }
                        else
                        {
                            _activeRouter.ProcessEvent(e, touchpad, fromTouchscreen, injected);
                        }
                    }
                    return;
                }

                if (e.Value == InputConstants.KeyReleased)
                {
                    _held.Remove(e.Code);
                    if (_untilRelease.Remove(e.Code))
                    {
                        return;
                    }
                }
                else if (_untilRelease.Contains(e.Code))
                {
                    return;
                }
                else if (e.Value == InputConstants.KeyPressed)
                {
                    _held.Add(e.Code);
                }
            }

            _activeRouter.ProcessEvent(e, touchpad, fromTouchscreen, injected);
        }
    }

    /// <summary>
    /// VT switch away: release the exclusive grabs so the console or the
    /// other session receives input while we are parked. Events already in
    /// flight are discarded (the router ignores input while suspended).
    /// </summary>
    internal void Suspend()
    {
        lock (_inputGate)
        {
            _touchGesture = null;
            _primaryRouter.Suspended = true;
            if (_secondaryRouter is { } secondary)
            {
                secondary.Suspended = true;
            }
            _activeRouter.ResetInputState();
            _held.Clear();
            _untilRelease.Clear();
            _deviceHolds.Clear();
            _inputGeneration++;
            _bareAlt = null;
        }
        lock (_devicesGate)
        {
            _suspended = true;
            foreach (var entry in _devices)
            {
                try
                {
                    entry.Device.Ungrab();
                    entry.Grabbed = false;
                }
                catch (IOException)
                {
                    // Transient (the switch signals race these ioctls) or
                    // the device is gone. Grabbed stays set, and the grab
                    // reconciliation keeps re-trying: the console must
                    // never stay starved of input by one failed ioctl.
                }
            }
        }
    }

    /// <summary>VT switch back: re-grab every device and route input again.</summary>
    internal void Resume()
    {
        List<string>? log = null;
        lock (_devicesGate)
        {
            _suspended = false;
            foreach (var entry in _devices)
            {
                if (entry.Grabbed)
                {
                    continue; // still held from before (its ungrab failed)
                }

                try
                {
                    entry.Device.Grab();
                    entry.Grabbed = true;
                }
                catch (IOException exception)
                {
                    (log ??= []).Add($"atomic: input device '{entry.Device.Name}' re-grab failed (will retry): {exception.Message}");
                }
            }
        }

        if (log is not null)
        {
            foreach (var line in log)
            {
                Console.Error.WriteLine(line);
            }
        }

        lock (_inputGate)
        {
            _primaryRouter.Suspended = false;
            if (_secondaryRouter is { } secondary)
            {
                secondary.Suspended = false;
            }
        }
    }

    /// <summary>Opens, classifies, and grabs devices (no reader threads yet). Safe to call from tests.</summary>
    internal void Discover()
    {
        InputHandoverLog.Write(_handoverRole, "input discovery started");
        foreach (var path in _source.EnumeratePaths())
        {
            TryAddDevice(path);
        }
        lock (_devicesGate)
            InputHandoverLog.Write(_handoverRole, $"input discovery finished: {_devices.Count} devices, {_devices.Count(entry => entry.Grabbed)} grabbed");
    }

    /// <summary>Starts one reader thread per discovered device, plus the hot-plug watcher.</summary>
    internal void Start()
    {
        lock (_devicesGate)
        {
            _started = true;
            foreach (var entry in _devices)
            {
                StartReader(entry);
            }
        }

        _watchThread = new Thread(WatchLoop)
        {
            IsBackground = true,
            Name = "atomic-input-hotplug",
        };
        _watchThread.Start();
    }

    public void Dispose()
    {
        InputHandoverLog.Write(_handoverRole, "input shutdown started");
        List<DeviceEntry> devices;
        List<Thread> threads;
        lock (_devicesGate)
        {
            _disposed = true;
            Monitor.PulseAll(_devicesGate);
            devices = [.. _devices];
            _devices.Clear();
            threads = [.. _threads];
            _threads.Clear();
        }

        foreach (var entry in devices)
        {
            if (entry.Grabbed)
            {
                try
                {
                    entry.Device.Ungrab();
                    InputHandoverLog.Write(_handoverRole, $"released {entry.Path} ({entry.Device.Name})");
                }
                catch (IOException error)
                {
                    InputHandoverLog.Write(_handoverRole, $"release failed for {entry.Path} ({entry.Device.Name}): {error.Message}; closing device");
                }
            }
            entry.Device.Dispose();
        }
        InputHandoverLog.Write(_handoverRole, $"input release complete: {devices.Count} device handles closing");

        foreach (var thread in threads)
        {
            thread.Join(1000);
        }

        _watchThread?.Join(1000);
        lock (_inputGate)
            _activeRouter.CancelNativeTouch();
        InputHandoverLog.Write(_handoverRole, "input shutdown finished");
    }

    /// <summary>
    /// Opens one device and adds it to the seat; failure stays local and the
    /// path is left unknown, so the watcher retries on a later poll (udev
    /// permissions often lag the node's appearance at hot-plug).
    /// </summary>
    private void TryAddDevice(string path)
    {
        if (_source.TryOpen(path) is not { } device)
        {
            Console.Error.WriteLine($"atomic: input: {path} not opened (permission or busy)");
            InputHandoverLog.Write(_handoverRole, $"could not open {path} (permission or busy); will retry");
            return;
        }

        var touchscreen = _source.GetTouchscreenAxes(device);
        var isKeyboard = _source.IsKeyboard(device);
        var isPointer = touchscreen is not null || _source.IsPointer(device);
        if (!isKeyboard && !isPointer)
        {
            Console.Error.WriteLine($"atomic: input: {device.Name} skipped (not keyboard or pointer)");
            device.Dispose();
            lock (_devicesGate)
            {
                _knownPaths.Add(path); // permanently not ours: never retry
            }

            return;
        }

        var tag = touchscreen is not null ? "touchscreen" : (isKeyboard, isPointer) switch
        {
            (true, true) => "keyboard+pointer",
            (true, false) => "keyboard",
            (false, true) => "pointer",
            _ => string.Empty,
        };

        var capabilitiesChanged = false;
        string? logLine = null;
        var added = false;
        lock (_devicesGate)
        {
            if (!_disposed)
            {
                var grabbed = false;
                if (_suspended)
                {
                    // Parked on another VT: the console owns input. Join
                    // ungrabbed and let Resume() grab this device with the rest.
                    logLine = $"atomic: input: {device.Name} added (grab deferred until resume) ({tag})";
                }
                else
                {
                    try
                    {
                        device.Grab();
                        grabbed = true;
                        logLine = $"atomic: input: {device.Name} grabbed ({tag})";
                    }
                    catch (IOException exception)
                    {
                        // EBUSY just means another compositor owns the node
                        // (e.g. GNOME on another VT). Stay open with the grab
                        // unreconciled — the sweep retries the single ioctl —
                        // instead of re-opening the node every second.
                        logLine = $"atomic: input device '{device.Name}' not grabbed yet: {exception.Message}";
                    }
                }

                added = true;
                _knownPaths.Add(path);
                _devices.Add(new DeviceEntry(device, path, isKeyboard, isPointer, touchscreen) { Grabbed = grabbed });
                if (isKeyboard && ++_keyboardCount == 1)
                {
                    foreach (var seat in _seats)
                    {
                        seat.HasKeyboardDevice = true;
                    }
                    capabilitiesChanged = true;
                }

                if (isPointer && ++_pointerCount == 1)
                {
                    foreach (var seat in _seats)
                    {
                        seat.HasPointerDevice = true;
                    }
                    capabilitiesChanged = true;
                }

                if (touchscreen is not null && !_isGreeter && ++_touchCount == 1)
                {
                    foreach (var seat in _seats)
                        seat.HasTouchDevice = true;
                    capabilitiesChanged = true;
                }

                if (_started)
                {
                    StartReader(_devices[^1]);
                }
            }
        }

        if (!added)
        {
            // Disposed mid-add: never leave a grabbed device behind.
            device.Dispose();
        }

        if (logLine is not null)
        {
            // Outside the gate: stderr must never stall input or switching.
            Console.Error.WriteLine(logLine);
            InputHandoverLog.Write(_handoverRole, $"{path}: {logLine}");
        }

        if (capabilitiesChanged)
        {
            foreach (var seat in _seats)
            {
                seat.NotifyCapabilitiesChanged();
            }
        }
    }

    /// <summary>Must hold the device gate. Reader threads end at unplug or dispose.</summary>
    private void StartReader(DeviceEntry entry)
    {
        var captured = entry;
        var thread = new Thread(() => ReadLoop(captured))
        {
            IsBackground = true,
            Name = $"atomic-input-{captured.Device.Name}",
        };
        thread.Start();
        _threads.Add(thread);
    }

    /// <summary>
    /// Reconciles grabs toward the session's current target: parked means
    /// every device ends up released to the console; active means every
    /// device ends up grabbed. A failed grab or ungrab (transient error,
    /// another compositor holding the node) is re-tried on each sweep until
    /// it sticks, so one bad ioctl can never starve the console or strand a
    /// device. Success is logged; silent failure was logged at its origin.
    /// </summary>
    private void ReconcileGrabs()
    {
        List<string>? log = null;
        lock (_devicesGate)
        {
            var target = !_suspended;
            foreach (var entry in _devices)
            {
                if (entry.Grabbed == target)
                {
                    continue;
                }

                try
                {
                    if (target)
                    {
                        entry.Device.Grab();
                    }
                    else
                    {
                        entry.Device.Ungrab();
                    }

                    entry.Grabbed = target;
                    (log ??= []).Add($"{entry.Path} ({entry.Device.Name}) {(target ? "grabbed" : "released")} after {entry.GrabRetries} retries");
                    entry.GrabRetries = 0;
                }
                catch (IOException error)
                {
                    entry.GrabRetries++;
                    if (entry.GrabRetries == 1 || entry.GrabRetries % 30 == 0)
                        (log ??= []).Add($"{entry.Path} ({entry.Device.Name}) {(target ? "grab" : "release")} retry {entry.GrabRetries} failed: {error.Message}");
                }
            }
        }

        if (log is not null)
        {
            foreach (var line in log)
            {
                InputHandoverLog.Write(_handoverRole, line);
            }
        }
    }

    /// <summary>One hot-plug sweep: opens and adds anything new. Safe to call from tests.</summary>
    internal void PollHotPlug()
    {
        ReconcileGrabs();
        foreach (var path in _source.EnumeratePaths())
        {
            bool known;
            lock (_devicesGate)
            {
                known = _knownPaths.Contains(path);
            }

            if (!known)
            {
                Console.Error.WriteLine($"atomic: input: hot-plug {path}");
                TryAddDevice(path);
            }
        }
    }

    /// <summary>Polls for hot-plugged devices; the device set is never frozen.</summary>
    private void WatchLoop()
    {
        while (true)
        {
            lock (_devicesGate)
            {
                if (!_disposed)
                {
                    Monitor.Wait(_devicesGate, 1000);
                }

                if (_disposed)
                {
                    return;
                }
            }

            try
            {
                PollHotPlug();
            }
            catch (IOException)
            {
                // /dev/input raced; the next poll sees it.
            }
        }
    }

    private void ProcessDeviceEvent(DeviceEntry entry, InputEvent input)
    {
        lock (_inputGate)
        {
            if (_disposed || !entry.Grabbed || _activeRouter.Suspended)
            {
                return;
            }
            ResetDeviceGeneration(entry);

            if (input is { Type: InputConstants.EventSyn, Code: InputConstants.SynDropped })
            {
                entry.Resynchronizing = true;
                if (_touchGesture?.Device == entry)
                {
                    _activeRouter.CancelNativeTouch();
                    _touchGesture = null;
                }
                _bareAlt = null;
                InputDiagnostics.Record($"Input queue overrun on {entry.Device.Name} ({entry.Path}).");
                return;
            }
            if (entry.Resynchronizing)
            {
                if (input is { Type: InputConstants.EventSyn, Code: InputConstants.SynReport })
                {
                    if (entry.Touchscreen is not null)
                    {
                        // Lost contact frames cannot complete a click or drop. Forget the
                        // contact and wait for a fresh BTN_TOUCH press from the device.
                        ReleaseMissingInput(entry, pressed: null);
                        entry.ResetTouchscreen(_source.GetTouchscreenAxes(entry.Device));
                        entry.Resynchronizing = false;
                        return;
                    }

                    var pressed = entry.Device.ReadPressedKeys();
                    // Keep forwarded presses that still exist. A key newly
                    // found down must be released and pressed again before
                    // it can generate any event or shortcut.
                    ReleaseMissingInput(entry, pressed);
                    entry.Suppressed.Clear();
                    entry.Suppressed.UnionWith(pressed);
                    entry.Suppressed.ExceptWith(entry.Pressed);
                    entry.Resynchronizing = false;
                }
                return;
            }

            if (entry.Touchscreen is { } touchscreen)
            {
                if (touchscreen.Process(input) is { } frame)
                {
                    RouteTouchscreenFrame(entry, frame, input);
                }
                return;
            }

            if (input.Type == InputConstants.EventKey)
            {
                if (!AcceptDeviceKey(entry, input.Code, input.Value))
                {
                    return;
                }
                if (_touchGesture is { Native: false, Dragging: false } && input is { Value: InputConstants.KeyPressed,
                    Code: >= InputConstants.ButtonLeft and <= InputConstants.ButtonMiddle })
                {
                    _touchGesture = null;
                }
                DiagnoseDeviceKey(entry, input);
            }
            else if (input is { Type: InputConstants.EventRelative, Code: InputConstants.RelativeX or InputConstants.RelativeY } &&
                _deviceHolds.ContainsKey(InputConstants.ButtonLeft))
            {
                _leftButtonMotion = (int)Math.Min(DragMotionThreshold, _leftButtonMotion + Math.Abs((long)input.Value));
            }
            else if (input is { Type: InputConstants.EventAbsolute,
                Code: InputConstants.AbsMtSlot or InputConstants.AbsMtTrackingId or InputConstants.AbsMtPositionX or InputConstants.AbsMtPositionY })
            {
                entry.HasTouchEvents = true;
            }

            ProcessEvent(input, entry.HasTouchEvents);
        }
    }

    private void DiagnoseDeviceKey(DeviceEntry entry, InputEvent input)
    {
        if (input.Value == InputConstants.KeyPressed)
        {
            _bareAlt = _deviceHolds.Count == 1 && input.Code is InputConstants.KeyLeftAlt or InputConstants.KeyRightAlt
                ? (entry, input.Code) : null;
            if (input.Code == InputConstants.ButtonLeft)
            {
                _leftButtonMotion = 0;
            }
        }
        else if (input.Value == InputConstants.KeyReleased)
        {
            if (_bareAlt is { } tap && tap.Code == input.Code)
            {
                InputDiagnostics.Record($"Standalone Alt tap from {tap.Device.Device.Name}.");
                _bareAlt = null;
            }
            if (input.Code == InputConstants.ButtonLeft)
            {
                if (_activeRouter.IsDataDragActive)
                {
                    InputDiagnostics.Record($"Left button released during a Wayland drag from {entry.Device.Name}.");
                }
                else if (_leftButtonMotion == DragMotionThreshold)
                {
                    // An X11 app can run its own drag without a Wayland data-device drag.
                    InputDiagnostics.Record($"Left button released after pointer motion from {entry.Device.Name}.");
                }
            }
        }
    }

    private void ResetDeviceGeneration(DeviceEntry entry, bool refreshTouchscreen = true)
    {
        if (entry.Generation == _inputGeneration)
        {
            return;
        }

        entry.Generation = _inputGeneration;
        if (refreshTouchscreen && entry.Touchscreen is not null && entry.Grabbed)
        {
            entry.ResetTouchscreen(_source.GetTouchscreenAxes(entry.Device));
        }
        entry.Pressed.Clear();
        entry.Suppressed.Clear();
        entry.Resynchronizing = false;
    }

    private bool AcceptDeviceKey(DeviceEntry entry, ushort code, int value)
    {
        if (entry.Suppressed.Contains(code))
        {
            if (value == InputConstants.KeyReleased)
            {
                entry.Suppressed.Remove(code);
            }
            return false;
        }

        switch (value)
        {
            case InputConstants.KeyPressed:
                if (!entry.Pressed.Add(code))
                {
                    return false;
                }
                var owners = _deviceHolds.GetValueOrDefault(code) + 1;
                _deviceHolds[code] = owners;
                return owners == 1;

            case InputConstants.KeyReleased:
                return entry.Pressed.Remove(code) && RemoveKeyOwner(code);

            case InputConstants.KeyRepeated:
                return code < 0x100 && entry.Pressed.Contains(code) && _deviceHolds.GetValueOrDefault(code) == 1;

            default:
                return false;
        }
    }

    private bool RemoveKeyOwner(ushort code)
    {
        if (_deviceHolds[code] == 1)
        {
            _deviceHolds.Remove(code);
            return true;
        }

        _deviceHolds[code]--;
        return false;
    }

    private void ReleaseMissingInput(DeviceEntry entry, IReadOnlySet<ushort>? pressed)
    {
        var lost = new List<ushort>();
        foreach (var code in entry.Pressed.ToArray())
        {
            if (pressed?.Contains(code) == true)
            {
                continue;
            }
            entry.Pressed.Remove(code);
            if (RemoveKeyOwner(code))
            {
                _held.Remove(code);
                if (!_untilRelease.Remove(code))
                {
                    lost.Add(code);
                }
            }
        }

        if (_bareAlt?.Device == entry)
        {
            _bareAlt = null;
        }
        _activeRouter.ReleaseLostInput(lost, entry.HasTouchEvents);
    }

    /// <summary>An unplugged device leaves the seat (and may change capabilities).</summary>
    private void RemoveDevice(DeviceEntry entry)
    {
        var capabilitiesChanged = false;
        lock (_devicesGate)
        {
            if (!_devices.Remove(entry))
            {
                // Dispose() already took it; nothing to unwind.
                return;
            }

            // Forget the path: a replug of the same evdev node must work.
            _knownPaths.Remove(entry.Path);
            if (entry.IsKeyboard && --_keyboardCount == 0)
            {
                foreach (var seat in _seats)
                {
                    seat.HasKeyboardDevice = false;
                }
                capabilitiesChanged = true;
            }

            if (entry.IsPointer && --_pointerCount == 0)
            {
                foreach (var seat in _seats)
                {
                    seat.HasPointerDevice = false;
                }
                capabilitiesChanged = true;
            }
            if (entry.Touchscreen is not null && !_isGreeter && --_touchCount == 0)
            {
                foreach (var seat in _seats)
                    seat.HasTouchDevice = false;
                capabilitiesChanged = true;
            }
        }

        lock (_inputGate)
        {
            if (_touchGesture?.Device == entry)
            {
                _activeRouter.CancelNativeTouch();
                _touchGesture = null;
            }
            ResetDeviceGeneration(entry, refreshTouchscreen: false);
            var hadInput = entry.Pressed.Count > 0 || entry.HasTouchEvents;
            ReleaseMissingInput(entry, pressed: null);
            if (hadInput)
            {
                InputDiagnostics.Record($"Recovered held input after {entry.Device.Name} ({entry.Path}) was removed.");
            }
        }
        entry.Device.Dispose();
        if (capabilitiesChanged)
        {
            foreach (var seat in _seats)
            {
                seat.NotifyCapabilitiesChanged();
            }
        }
    }

    private void ReadLoop(DeviceEntry entry)
    {
        try
        {
            while (true)
            {
                var e = entry.Device.ReadEvent();
                try
                {
                    ProcessDeviceEvent(entry, e);
                }
                catch (SocketException)
                {
                    // A client vanished mid-send; its session teardown owns
                    // that. The device reader continues.
                }
            }
        }
        catch (IOException)
        {
            // Device unplugged or disposed: the reader ends.
        }
        catch (ObjectDisposedException)
        {
            // Shutdown during a read.
        }

        if (!_disposed)
        {
            RemoveDevice(entry);
        }
    }
}
