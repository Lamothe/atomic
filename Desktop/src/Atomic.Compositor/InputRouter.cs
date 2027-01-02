using System.Text.Json;
using Atomic.Desktop.Input;

namespace Atomic.Desktop.Compositor;

/// <summary>
/// The input policy, and deliberately the only policy there is: the cursor
/// moves and hit-tests windows, a click focuses and raises, keys go to the
/// keyboard focus, and the keybindings are fixed: Alt+F4 closes the focused
/// window, Alt+Tab switches windows, Super+arrows tile windows, Super opens the dashboard and Super+Esc quits. On the
/// touchpad, one finger moves the pointer, a quick tap clicks (left, right or
/// middle by finger count), two or more fingers scroll and a tap then a quick
/// second touch drags; a physical click always beats a pending tap. Anything
/// else typed or clicked is ordinary input. Nothing is configurable.
/// </summary>
internal sealed partial class InputRouter
{
    private readonly Scene _scene;
    private readonly SeatState _seat;
    private readonly Action _quit;
    private readonly Action<int>? _switchVt;
    private readonly Shell? _shell;
    private readonly ScreenPower? _screenPower;
    private readonly Action<ushort, int>? _greeterKey;
    private readonly Action<int, int>? _greeterClick;
    private readonly object _gate = new();
    private readonly HashSet<int> _pressedKeys = new();
    private readonly HashSet<int> _consumedKeys = new();
    private bool _superTap;
    private int _cursorX;
    private int _cursorY;

    /// <summary>Button codes pressed over the shell chrome and consumed there.</summary>
    private readonly HashSet<int> _chromePressConsumedButtons = new();
    private readonly HashSet<int> _settingsPressConsumedButtons = new();
    private (SurfaceHandler Surface, TitleBarAction Action)? _titleBarPress;
    private FullscreenPress? _fullscreenPress;

    /// <summary>
    /// Where each button's press landed (the implicit grab, lite): its
    /// release goes back there and nowhere else. Per-button, so a tap-drag
    /// and a physical click cannot steal each other's releases.
    /// </summary>
    private readonly Dictionary<int, SurfaceHandler> _buttonPressTargets = new();
    private int _moveRemainderX;
    private int _moveRemainderY;

    /// <summary>The shake-to-find gesture, per axis of pointer motion.</summary>
    private readonly CursorShake _shake = new();

    /// <summary>Buttons currently held, so a drag never reads as a shake.</summary>
    private readonly HashSet<int> _heldButtons = new();

    // Touchpad gestures own the multitouch slot state (tap-to-click, scroll,
    // tap-drag); the router supplies the pointer, axis and button plumbing.
    private readonly TouchpadGestures _gestures;
    private bool _touchpadRightHeld;
    private bool _numLocked;
    private int _lastDepressed = -1;
    private int _lastLocked = -1;
    private bool _desktopActive = true;
    private SurfaceHandler? _desktopFocus;
    private bool _routedWhileLocked;
    internal bool SessionLocked => _scene.DesktopLock?.IsLocked == true;

    private void SynchroniseLock(bool locked)
    {
        if (_routedWhileLocked == locked) return;
        _routedWhileLocked = locked;
        if (locked)
        {
            ResetInputState();
            _scene.DismissPopupGrabs();
            _shell?.Switcher.Cancel();
            _seat.SetKeyboardFocus(null, []);
            _seat.SetPointerFocus(null, 0, 0);
        }
        else
        {
            ResetInputState();
            _seat.SetKeyboardFocus(_scene.TopmostVisible(), []);
        }
    }


    internal InputRouter(Scene scene, SeatState seat, Action quit, Shell? shell = null, ScreenPower? screenPower = null, Action<int>? switchVt = null, Action<ushort, int>? greeterKey = null, Action<int, int>? greeterClick = null)
    {
        _scene = scene;
        _seat = seat;
        _quit = quit;
        _shell = shell;
        _screenPower = screenPower;
        _switchVt = switchVt;
        _greeterKey = greeterKey;
        _greeterClick = greeterClick;
        _gestures = new TouchpadGestures(
            move: (dx, dy, time) =>
            {
                _scene.TouchscreenCursorHidden = false;
                MoveCursor(dx == 0 ? 0 : ScaleTouchpadX(dx), dy == 0 ? 0 : ScaleTouchpadY(dy), time);
            },
            scroll: SendTouchpadScroll,
            button: (code, pressed, time) =>
            {
                if (pressed)
                {
                    _scene.TouchscreenCursorHidden = false;
                }
                HandleButton(code, pressed, time);
                _scene.MarkDirty();
            },
            isTyping: IsTyping);
    }

    /// <summary>Where the arrow's hotspot sits.</summary>
    internal (int X, int Y) Cursor
    {
        get
        {
            lock (_gate)
            {
                return (_cursorX, _cursorY);
            }
        }
    }

    internal void FocusNewWindow(SurfaceHandler surface)
    {
        lock (_gate)
        {
            if (SessionLocked) return;
            var dialogProcess = _scene.DashboardDialogProcess;
            if (dialogProcess != 0 && !Scene.IsDashboardDialog(surface, dialogProcess))
            {
                return;
            }
            if (!Suspended && surface.Scene == _scene && surface.IsInputVisible && surface.XdgRole?.Toplevel is not null)
            {
                if (!_desktopActive)
                {
                    _desktopFocus = surface;
                    return;
                }

                _scene.DismissPopupGrabs();
                _scene.RaiseAndFocus(surface, _seat, _pressedKeys);
            }
        }
    }

    internal void SetDesktopActive(bool active)
    {
        lock (_gate)
        {
            if (_desktopActive == active)
            {
                return;
            }

            _desktopActive = active;
            _scene.SetDesktopActive(active);
            if (active && !SessionLocked)
            {
                var focus = _desktopFocus is { IsInputVisible: true } remembered && remembered.Scene == _scene
                    ? remembered : _scene.TopmostVisible();
                _desktopFocus = null;
                _seat.SetKeyboardFocus(focus, _pressedKeys);
                var pointer = PointerWindow(_scene.DashboardDialogProcess, out _);
                _seat.SetPointerFocus(pointer, LocalX(pointer), LocalY(pointer));
                if (pointer is not null)
                {
                    _seat.SendPointerFrame(pointer);
                }
                if (_screenPower?.MarkActivity() == ScreenPowerAction.Unblank)
                {
                    _scene.MarkDirty();
                }
            }
            else
            {
                var focus = _seat.KeyboardFocus;
                _desktopFocus = focus?.XdgRole?.RootToplevelSurface ?? focus;
                ResetInputState();
                _scene.DismissPopupGrabs();
                _shell?.Switcher.Cancel();
                if (_shell is { } shell)
                {
                    shell.DockMenu = null;
                }
                var previousPointer = _seat.PointerFocus;
                _seat.SetPointerFocus(null, 0, 0);
                if (previousPointer is not null)
                {
                    _seat.SendPointerFrame(previousPointer);
                }
                _seat.SetKeyboardFocus(null, _pressedKeys);
            }
        }
    }

    /// <summary>Places the cursor outright (startup centring).</summary>
    internal void PlaceCursor(int x, int y)
    {
        if (Suspended)
        {
            return;
        }

        lock (_gate)
        {
            _cursorX = x;
            _cursorY = y;
            _scene.Cursor = (x, y);
        }
    }

    internal void SetOutputScale(OutputScale scale, (int Width, int Height) logicalSize, Action notifyOutput)
    {
        lock (_gate)
        {
            var (width, height) = _scene.OutputSize;
            // Keep the hot spot in the same place on the physical panel.
            _cursorX = Remap(_cursorX, width, logicalSize.Width);
            _cursorY = Remap(_cursorY, height, logicalSize.Height);
            _moveRemainderX = _moveRemainderY = 0;
            _touchpadRemainderX = _touchpadRemainderY = 0;
            _shake.Reset();
            _scene.SetOutputScale(scale, logicalSize, (_cursorX, _cursorY), notifyOutput);
        }

        static int Remap(int coordinate, int from, int to) =>
            Math.Clamp((int)Math.Round(coordinate * (double)to / Math.Max(1, from)), 0, Math.Max(0, to - 1));
    }

    /// <summary>
    /// While another VT owns the display, injected events are dropped: the
    /// session is invisible and must not move windows nobody can see.
    /// </summary>
    internal volatile bool Suspended;

    /// <summary>
    /// The VT-switch reset: everything pressed or consumed right now is
    /// gone — the matching releases arrive while the devices belong to
    /// another session and are dropped. Without this, the chord that
    /// triggered the switch (Ctrl+Alt) would read as still held on return.
    /// </summary>
    internal void ResetInputState()
    {
        lock (_gate)
        {
            _seat.CancelTouch();
            if (_seat.EndDialogDrag() is { } dialogButton)
            {
                _buttonPressTargets.Remove(dialogButton);
            }
            if (_seat.ResetPointerDrag() is { } dragButton)
            {
                _buttonPressTargets.Remove(dragButton);
            }
            // Gestures first: a tap-drag's release must route through the
            // still-set press target before the fields below are cleared.
            _gestures.Reset();
            _touchpadRightHeld = false;
            foreach (var (button, target) in _buttonPressTargets)
            {
                if (!target.Gone)
                {
                    _seat.SendButton(target, (ushort)button, pressed: false, time: 0);
                    _seat.SendPointerFrame(target);
                }
            }
            _seat.ReleaseAllHeld();
            if (_seat.CapturedPointer(_scene) is not null)
            {
                _seat.SetPointerFocus(null, 0, 0);
            }
            _pressedKeys.Clear();
            _superTap = false;
            _consumedKeys.Clear();
            _chromePressConsumedButtons.Clear();
            _settingsPressConsumedButtons.Clear();
            _titleBarPress = null;
            _fullscreenPress = null;
            _scene.CancelFullscreenControlsReveal();
            if (_shell is { } keyboardShell)
            {
                CloseKeyboard(keyboardShell);
                keyboardShell.Keyboard.Physical = OnScreenModifiers.None;
            }
            _shell?.Settings.PointerReleased();
            _shell?.OutputAudio.Close();
            if (_shell is { Dashboard.IsOpen: true } dashboardShell)
            {
                dashboardShell.Dashboard.Close();
                _dashboardReturnFocus = null;
                dashboardShell.Settings.InDashboard = false;
                dashboardShell.Settings.Close();
                _scene.MarkDirty();
            }
            if (_shell?.Screenshot.Cancel() == true)
            {
                _scene.MarkDirty();
            }
            if (_shell is { } shell && (shell.DockMenu is not null || shell.TaskbarPress is not null))
            {
                shell.DockMenu = null;
                shell.TaskbarPress = null;
                _scene.MarkDirty();
            }
            _buttonPressTargets.Clear();
            _heldButtons.Clear();
            _shake.Reset();
            _lastDepressed = -1;
            _lastLocked = -1;
            _seat.Drag.SetModifiers(shift: false, control: false);
        }
    }

    internal bool IsDataDragActive => _seat.Drag.IsActive;

    internal void ReleaseLostInput(IReadOnlyList<ushort> keys, bool resetTouchpad)
    {
        if (keys.Count == 0 && !resetTouchpad)
        {
            return;
        }

        lock (_gate)
        {
            var shiftWasDown = ShiftDown;
            var keyboardChanged = false;
            foreach (var key in keys)
            {
                var code = resetTouchpad ? TouchpadButton(key, pressed: false) : key;
                if (code is >= InputConstants.ButtonLeft and <= InputConstants.ButtonMiddle)
                {
                    _gestures.NotePhysicalButton(code, pressed: false, timeMs: 0);
                    ReleaseLostButton(code);
                }
                else if (code < 0x100)
                {
                    keyboardChanged |= _pressedKeys.Remove(code);
                    keyboardChanged |= _consumedKeys.Remove(code);
                }
            }

            if (keyboardChanged)
            {
                _superTap = false;
                _shell?.Switcher.Cancel();
                (_lastDepressed, _lastLocked) = ModifierMasks();
                UpdateKeyboardModifiers(_lastDepressed);
                _seat.Drag.SetModifiers(ShiftDown, CtrlDown);
                _seat.ResyncKeyboard(_pressedKeys, _lastDepressed, _lastLocked);
                if (shiftWasDown && !ShiftDown)
                {
                    _greeterKey?.Invoke(InputConstants.KeyLeftShift, InputConstants.KeyReleased);
                }
            }

            if (resetTouchpad)
            {
                if (_gestures.HasTapDrag)
                {
                    ReleaseLostButton(InputConstants.ButtonLeft);
                }
                _gestures.Reset(recoveringTouchDevice: true);
            }
            _scene.MarkDirty();
        }
    }

    private ushort TouchpadButton(ushort code, bool pressed)
    {
        if (code != InputConstants.ButtonLeft)
        {
            return code;
        }

        if (pressed)
        {
            _touchpadRightHeld = _gestures.HasTwoFingerContact;
        }
        var mapped = _touchpadRightHeld ? InputConstants.ButtonRight : code;
        if (!pressed)
        {
            _touchpadRightHeld = false;
        }
        return mapped;
    }

    private void ReleaseLostButton(ushort code)
    {
        _heldButtons.Remove(code);
        var dialogDragEnded = _seat.EndDialogDrag(code) is not null;
        var dragCancelled = _seat.CancelDragForButton(code);
        if (dragCancelled)
        {
            InputDiagnostics.Record("A Wayland drag was cancelled after its pointer button was lost.");
        }
        if (_buttonPressTargets.Remove(code, out var target) && !dialogDragEnded && !dragCancelled && !target.Gone)
        {
            // Balance an ordinary press. An active Wayland data drag was
            // cancelled above so this recovery cannot commit its drop.
            _seat.SendButton(target, code, pressed: false, time: 0);
            _seat.SendPointerFrame(target);
        }
        if (_settingsPressConsumedButtons.Remove(code))
        {
            _shell?.Settings.PointerReleased();
            _shell?.OutputAudio.PointerReleased();
        }
        if (code == InputConstants.ButtonLeft)
        {
            _titleBarPress = null;
            _fullscreenPress = null;
            _keyboardPress = null;
            if (_shell is { TaskbarPress: not null } shell)
            {
                shell.TaskbarPress = null;
            }
        }
        _chromePressConsumedButtons.Remove(code);
        _shake.Reset();
    }

    /// <summary>Processes one evdev event (thread-safe; called by device readers).</summary>
    internal void ProcessEvent(InputEvent e, bool touchpad = false, bool fromTouchscreen = false, bool injected = false)
    {
        if (Suspended)
        {
            return;
        }

        lock (_gate)
        {
            if (!_desktopActive || Suspended)
            {
                return;
            }

            var locker = _scene.DesktopLock;
            var locked = locker?.IsLocked == true;
            SynchroniseLock(locked);
            if (!locked && locker is not null && e is { Type: InputConstants.EventKey, Code: InputConstants.KeyL, Value: InputConstants.KeyPressed }
                && SuperDown && !CtrlDown && !AltDown && !ShiftDown)
            {
                locker.Lock();
                SynchroniseLock(true);
                return;
            }

            // A touchscreen click is also a pointer button for clients, but must not reveal the mouse cursor.
            if (fromTouchscreen)
            {
                HideCursorForTouchscreen();
            }
            else if (IsMouseActivity(e))
            {
                _scene.TouchscreenCursorHidden = false;
            }

            // Only activity delivered to this desktop resets its idle timer.
            // Device synchronization packets and touchpad slot selection carry no activity on their own.
            if (_screenPower is not null && IsUserActivity(e) && _screenPower.MarkActivity() == ScreenPowerAction.Unblank)
            {
                _scene.MarkDirty();
            }

            if (locked)
            {
                if (injected) return;
                switch (e.Type)
                {
                    case InputConstants.EventKey when e.Code < 0x100:
                        locker!.Key(e.Code, e.Value);
                        break;
                    case InputConstants.EventKey when e.Code == InputConstants.ButtonLeft && e.Value == InputConstants.KeyPressed:
                        HandleButton(e.Code, true, e.TimeMs);
                        break;
                    case InputConstants.EventRelative when e.Code == InputConstants.RelativeX:
                        MoveCursor(e.Value * 100L, 0, e.TimeMs);
                        break;
                    case InputConstants.EventRelative when e.Code == InputConstants.RelativeY:
                        MoveCursor(0, e.Value * 100L, e.TimeMs);
                        break;
                    case InputConstants.EventAbsolute when touchpad:
                        HandleTouchpadAbs(e);
                        break;
                }
                return;
            }

            // Greeter keys go to the sign-in form. Pointer events reuse mouse
            // movement and touchpad gestures, then stop before client routing.
            if (_greeterKey is { } greeterKey && e.Type == InputConstants.EventKey && e.Code < 0x100)
            {
                RouteGreeterKey(greeterKey, e);
                return;
            }

            switch (e.Type)
            {
                case InputConstants.EventRelative when e.Code == InputConstants.RelativeX:
                    MoveCursor(e.Value * 100L, 0, e.TimeMs);
                    break;

                case InputConstants.EventRelative when e.Code == InputConstants.RelativeY:
                    MoveCursor(0, e.Value * 100L, e.TimeMs);
                    break;

                case InputConstants.EventRelative when e.Code == InputConstants.RelativeWheel:
                    if (!ScrollTaskbarVolume(e.Value)) SendAxis(axis: 0, value: -e.Value * WheelAxisPerNotch, e.TimeMs);
                    break;

                case InputConstants.EventRelative when e.Code == InputConstants.RelativeHWheel:
                    SendAxis(axis: 1, value: e.Value * WheelAxisPerNotch, e.TimeMs);
                    break;

                case InputConstants.EventAbsolute:
                    HandleTouchpadAbs(e);
                    break;

                case InputConstants.EventKey when e.Code is InputConstants.ButtonLeft
                    or InputConstants.ButtonRight
                    or InputConstants.ButtonMiddle:
                    // The hardware button beats any pending tap: a physical
                    // click during a touch must never double as one.
                    var pressed = e.Value != InputConstants.KeyReleased;
                    var button = touchpad ? TouchpadButton(e.Code, pressed) : e.Code;
                    _gestures.NotePhysicalButton(button, pressed, e.TimeMs, touchpad);
                    HandleButton(button, pressed, e.TimeMs);
                    _scene.MarkDirty();
                    break;

                case InputConstants.EventKey when _shell is { } shell && e.Code is
                    InputConstants.KeyVolumeUp or InputConstants.KeyVolumeDown or InputConstants.KeyMute:
                    if (e.Value == InputConstants.KeyPressed ||
                        (e.Value == InputConstants.KeyRepeated && e.Code != InputConstants.KeyMute))
                    {
                        shell.VolumePopup.ShowPending();
                        (shell.FloatingSettings ?? shell.Settings).HandleVolumeKey(e.Code, e.Value, shell.VolumePopup.Show);
                    }
                    break;

                case InputConstants.EventKey when e.Code >= 0x100:
                    // Other BTN_* codes (BTN_TOOL_FINGER, BTN_TOUCH, ...) are
                    // touch state, not keys or buttons: ignored.
                    break;

                case InputConstants.EventKey:
                    _lastKeyMs = e.TimeMs;
                    _keySeen = true;
                    HandleKey(e);
                    _scene.MarkDirty();
                    break;
            }
        }
    }

    private static bool IsMouseActivity(InputEvent e) => e is
        { Type: InputConstants.EventKey, Code: >= InputConstants.ButtonLeft and <= InputConstants.ButtonBack, Value: InputConstants.KeyPressed }
        or { Type: InputConstants.EventRelative, Value: not 0, Code: InputConstants.RelativeX or InputConstants.RelativeY
            or InputConstants.RelativeWheel or InputConstants.RelativeHWheel };

    private static bool IsUserActivity(InputEvent e) => e.Type switch
    {
        InputConstants.EventKey => e.Code is < 0x100 or >= InputConstants.ButtonLeft and <= InputConstants.ButtonBack,
        InputConstants.EventRelative => IsMouseActivity(e),
        InputConstants.EventAbsolute => e.Code is InputConstants.AbsMtTrackingId or InputConstants.AbsMtPositionX or InputConstants.AbsMtPositionY,
        _ => false,
    };

    /// <summary>
    /// Multitouch (protocol B) trackpad events feed the gesture engine: one
    /// finger moves the pointer, a quick tap clicks (left/right/middle by
    /// finger count), two or more fingers scroll, and a tap followed by a
    /// quick second touch drags with the button held.
    /// </summary>
    private void HandleTouchpadAbs(InputEvent e)
    {
        switch (e.Code)
        {
            case InputConstants.AbsMtSlot:
                _gestures.Slot(e.Value);
                return;

            case InputConstants.AbsMtTrackingId:
                _gestures.TrackingId(e.Value, e.TimeMs);
                return;

            case InputConstants.AbsMtPositionX:
                _gestures.PositionX(e.Value, e.TimeMs);
                return;

            case InputConstants.AbsMtPositionY:
                _gestures.PositionY(e.Value, e.TimeMs);
                return;
        }
    }

    /// <summary>
    /// Disable-while-typing window: the trackpad stays inert this long after
    /// the last keyboard event, so a hand reaching for the keys (or a palm
    /// resting on the pad) cannot move the cursor, scroll or click.
    /// </summary>
    internal const uint TypingSuppressMs = 500;

    private uint _lastKeyMs;
    private bool _keySeen;

    /// <summary>True while a key was pressed within the typing window.</summary>
    private bool IsTyping(uint timeMs) => _keySeen && unchecked(timeMs - _lastKeyMs) < TypingSuppressMs;

    /// <summary>
    /// Trackpad sensitivity. The bcm5974 reports its resolution as 94 (X)
    /// and 92 (Y) device units per millimetre; one figure keeps the policy
    /// readable. Pointer motion is expressed in logical pixels per
    /// millimetre of finger travel, so the feel is the same on any output,
    /// and scrolling in axis units per millimetre (a wheel notch is 10).
    /// </summary>
    private const int TouchpadUnitsPerMm = 93;

    /// <summary>Pointer: logical pixels per millimetre of finger travel (≈1:1).</summary>
    private const int PointerPixelsPerMm = 6;

    /// <summary>Scroll: axis units per millimetre, about a notch per 3 mm.</summary>
    private const int ScrollAxisPerMm = 3;

    /// <summary>
    /// A wheel detent is one notch, and wl_pointer.axis counts 10 per notch
    /// (the unit the trackpad scroll policy uses too). Sending more per
    /// detent makes the wheel feel like several notches per click.
    /// </summary>
    private const int WheelAxisPerNotch = 10;

    private int _touchpadRemainderX;
    private int _touchpadRemainderY;
    private int _scrollRemainderX;
    private int _scrollRemainderY;

    private long ScaleTouchpadX(int raw) => ScalePointer(raw, ref _touchpadRemainderX);

    private long ScaleTouchpadY(int raw) => ScalePointer(raw, ref _touchpadRemainderY);

    /// <summary>
    /// Finger travel in hundredths of a physical pixel. MoveCursor divides by the output
    /// scale to keep the cursor's path across the screen constant; the
    /// multiply here cancels that, so the policy stays in logical pixels.
    /// The remainder carries, so slow drags still move.
    /// </summary>
    private long ScalePointer(int raw, ref int remainder)
    {
        var total = (long)raw * PointerPixelsPerMm * _scene.OutputScalePercent + remainder;
        remainder = (int)(total % TouchpadUnitsPerMm);
        return total / TouchpadUnitsPerMm;
    }

    private int ScaleScrollX(int raw) => ScaleScroll(raw, ref _scrollRemainderX);

    private int ScaleScrollY(int raw) => ScaleScroll(raw, ref _scrollRemainderY);

    private int ScaleScroll(int raw, ref int remainder)
    {
        var total = (raw * ScrollAxisPerMm) + remainder;
        remainder = total % TouchpadUnitsPerMm;
        return total / TouchpadUnitsPerMm;
    }

    internal bool TouchscreenMovedPast(double fromX, double fromY, double toX, double toY, int distance)
    {
        var (width, height) = _scene.OutputSize;
        var dx = (toX - fromX) * Math.Max(0, width - 1);
        var dy = (toY - fromY) * Math.Max(0, height - 1);
        return dx * dx + dy * dy >= distance * distance;
    }

    private void HideCursorForTouchscreen()
    {
        if (!_scene.TouchscreenCursorHidden)
        {
            _shake.Reset();
            _scene.TouchscreenCursorHidden = true;
        }
    }

    internal void MoveTouchscreenPointer(double x, double y, uint time)
    {
        lock (_gate)
        {
            if (!_desktopActive || Suspended)
            {
                return;
            }

            if (_screenPower?.MarkActivity() == ScreenPowerAction.Unblank)
            {
                _scene.MarkDirty();
            }

            HideCursorForTouchscreen();
            var (width, height) = _scene.OutputSize;
            var scale = _scene.OutputScalePercent;
            var targetX = (int)Math.Round(x * Math.Max(0, width - 1));
            var targetY = (int)Math.Round(y * Math.Max(0, height - 1));
            _moveRemainderX = _moveRemainderY = 0;
            MoveCursor((targetX - _cursorX) * scale, (targetY - _cursorY) * scale, time, trackShake: false);
        }
    }

    internal void ScrollTouchscreen((double X, double Y) from, (double X, double Y) to, uint time)
    {
        lock (_gate)
        {
            if (!_desktopActive || Suspended || SessionLocked || _greeterKey is not null || _shell?.Screenshot.IsSelecting == true)
            {
                return;
            }

            // Content follows the fingers. Quantise the two positions rather than the delta,
            // so slow sub-pixel motion eventually produces a scroll without a stored remainder.
            var (width, height) = _scene.OutputSize;
            static int Axis(double from, double to, int size)
            {
                var extent = Math.Max(0, size - 1);
                return (int)Math.Round(from * extent) - (int)Math.Round(to * extent);
            }
            var dx = Axis(from.X, to.X, width);
            var dy = Axis(from.Y, to.Y, height);
            if (dx == 0 && dy == 0)
            {
                return;
            }

            if (_screenPower?.MarkActivity() == ScreenPowerAction.Unblank)
            {
                _scene.MarkDirty();
            }
            HideCursorForTouchscreen();
            FocusScrollTarget();
            if (dy != 0)
            {
                SendAxis(axis: 0, dy, time);
            }
            if (dx != 0)
            {
                SendAxis(axis: 1, dx, time);
            }
        }
    }

    private void MoveCursor(long dx, long dy, uint time, bool trackShake = true)
    {
        // Device deltas are hundredths of a physical pixel; the scene is logical (physical /
        // output scale). Dividing keeps the tuned pointer feel identical at
        // every scale — the cursor crosses the same fraction of the screen
        // per swipe. The remainder carries, so slow motion still moves.
        var scale = Math.Max(1, _scene.Scale);
        var outputScale = _scene.OutputScalePercent;
        var moveX = MoveAxis(dx, outputScale, ref _moveRemainderX);
        var moveY = MoveAxis(dy, outputScale, ref _moveRemainderY);

        var previous = (X: _cursorX, Y: _cursorY);
        var (outputWidth, outputHeight) = _scene.OutputSize;
        var current = (X: Math.Clamp(_cursorX + moveX, 0, Math.Max(0, outputWidth - 1)),
            Y: Math.Clamp(_cursorY + moveY, 0, Math.Max(0, outputHeight - 1)));
        if (SessionLocked || _routedWhileLocked || _greeterKey is not null)
        {
            (_cursorX, _cursorY) = current;
            _scene.Cursor = current;
            return;
        }

        var dialogProcess = _scene.DashboardDialogProcess;
        var locked = false;
        var capture = dialogProcess == 0 ? _seat.ConstrainPointer(_scene, previous, ref current, out locked) : null;
        if (locked && capture is not null)
        {
            _scene.CancelFullscreenControlsReveal();
            _seat.SendRelativeMotion(capture, (double)dx / outputScale, (double)dy / outputScale);
            _seat.SendPointerFrame(capture);
            return;
        }
        (_cursorX, _cursorY) = current;
        _scene.Cursor = (_cursorX, _cursorY);
        if (_shell is not null && (moveX != 0 || moveY != 0))
        {
            _scene.UpdateFullscreenControlsReveal(capture is null && !_seat.Drag.IsActive &&
                (_heldButtons.Count == 0 || _fullscreenPress is not null));
        }

        if (_seat.RouteDialogDragMotion(_scene, current))
        {
            return;
        }

        if (_shell?.Screenshot.IsSelecting == true)
        {
            return;
        }

        if (_shell is { TaskbarPress: { } press } dragShell)
        {
            if (press.IsDrag(current))
            {
                var layout = dragShell.LastBarLayout ?? dragShell.ComputeBarLayout(outputWidth, outputHeight, _scene.TaskWindows());
                if (!press.Dragging || press.DropAt(layout, previous) != press.DropAt(layout, current))
                {
                    dragShell.TaskbarPress = press with { Dragging = true };
                    _scene.MarkDirty(layout.Bounds.ToDamage(scale));
                }
            }
            return;
        }

        if (_shell is { ConfirmDialog.IsOpen: true } confirmShell)
        {
            var (confirmWidth, confirmHeight) = _scene.OutputSize;
            if (confirmShell.ConfirmDialog.PointerMoved(confirmWidth, confirmHeight, current))
            {
                _scene.MarkDirty(confirmShell.ConfirmDialog.PanelRect(confirmWidth, confirmHeight).ToDamage(scale));
            }
            return;
        }

        if (dialogProcess == 0 && _shell is { Dashboard.IsOpen: true } dashboardShell)
        {
            MoveOverDashboard(dashboardShell, previous, current);
            return;
        }

        // Shake to find the pointer: a few fast strokes grow it for a
        // moment. Never while dragging — swiping a selection back and forth
        // is not a search for the cursor.
        if (trackShake && dialogProcess == 0 && _heldButtons.Count == 0 && _shake.Add(moveX, moveY, time))
        {
            _scene.MagnifyCursor();
        }

        if (dialogProcess == 0 && _shell is { FloatingSettings: { } settings } settingsShell)
        {
            var settingsLayout = settingsShell.LastBarLayout
                ?? settingsShell.ComputeBarLayout(outputWidth, outputHeight, _scene.TaskWindows());
            var panel = settingsShell.FloatingSettingsBounds(settings, settingsLayout, outputWidth, outputHeight);
            settings.PointerMoved(_cursorX, panel);
            if (panel.Contains(previous.X, previous.Y) || panel.Contains(_cursorX, _cursorY)
                || settings.IsDraggingSlider)
            {
                var physical = panel.Scaled(scale);
                _scene.MarkDirty(new DamageRect(physical.X, physical.Y, physical.W, physical.H));
            }
        }

        var hovered = capture ?? PointerWindow(dialogProcess, out _);
        if (_seat.RouteDragMotion(hovered, LocalX(hovered), LocalY(hovered), time))
        {
            return;
        }

        // Until a client starts a data drag, pointer motion stays with the
        // surface that received the original press, even across its edge.
        var target = _buttonPressTargets.Values.FirstOrDefault(surface => surface.IsInputVisible &&
            (dialogProcess == 0 || Scene.IsDashboardDialog(surface, dialogProcess))) ?? hovered;
        _seat.SetPointerFocus(target, LocalX(target), LocalY(target));
        if (target is not null)
        {
            _seat.SendMotion(target, LocalX(target), LocalY(target), time, (double)dx / outputScale, (double)dy / outputScale);
            _seat.SendPointerFrame(target);
        }
    }

    private static int MoveAxis(long delta, int scalePercent, ref int remainder)
    {
        var total = delta + remainder;
        remainder = (int)(total % scalePercent);
        return (int)(total / scalePercent);
    }

    private bool PointerOverShell() => PointerOverShellAt(_cursorX, _cursorY);

    private bool PointerOverShellAt(int x, int y)
    {
        if (_shell?.ConfirmDialog.IsOpen == true || _shell?.Dashboard.IsOpen == true || KeyboardAt(x, y) is not null)
        {
            return true;
        }

        if (_shell is not { } shell || _scene.TopmostPopupGrab is not null)
        {
            return false;
        }

        var (width, height) = _scene.OutputSize;
        if (shell.AudioDeviceMenu(width, height)?.Bounds.Contains(x, y) == true ||
            shell.Notifications.Hit(width, x, y) || shell.DockMenu?.Bounds.Contains(x, y) == true ||
            _scene.FullscreenControlAt(x, y) is not null)
        {
            return true;
        }
        if (!shell.DockOnScreen)
        {
            return false;
        }

        var layout = shell.LastBarLayout
            ?? shell.ComputeBarLayout(width, height, _scene.TaskWindows());
        return layout.Bounds.Contains(x, y)
            || (shell.FloatingSettings is { } panel && shell.FloatingSettingsBounds(panel, layout, width, height).Contains(x, y));
    }

    /// <summary>
    /// Keyboard focus target for a press, which is the window and never an
    /// ungrabbed popup: the keyboard leave that would follow reaches the
    /// toplevel, clients such as Chrome read that as the window losing focus,
    /// and they close the menu on the press before the click's release
    /// arrives. A grabbed popup takes focus elsewhere; that is what a grab is
    /// for. A parentless popup has no window to hold focus, so this reports
    /// false and the caller leaves focus untouched rather than moving it onto
    /// the popup.
    /// </summary>
    private static bool TryGetPressFocusTarget(SurfaceHandler hit, out SurfaceHandler? focus)
    {
        hit = hit.MainSurface;
        if (hit.XdgRole is { PopupRole: not null } popupSurface)
        {
            focus = popupSurface.RootToplevelSurface;
            return focus is not null;
        }

        focus = hit.XdgRole?.RootToplevelSurface ?? hit;
        return true;
    }

    private void HandleButton(int code, bool pressed, uint time)
    {
        if (_scene.DesktopLock is { IsLocked: true } locker)
        {
            if (code == InputConstants.ButtonLeft && pressed)
                locker.Click(_cursorX, _cursorY, _scene.OutputSize.Width, _scene.OutputSize.Height);
            return;
        }
        if (_routedWhileLocked) return;
        if (_greeterKey is not null)
        {
            if (code == InputConstants.ButtonLeft && pressed)
            {
                _greeterClick?.Invoke(_cursorX, _cursorY);
            }
            return;
        }

        // Any physical button suppresses the shake gesture while it is held,
        // and a press ends any stroke sequence: clicking must never add up to
        // a shake. A set, not a flag, so releasing one button of a chording
        // drag cannot re-arm the gesture with another still down.
        if (pressed)
        {
            _superTap = false;
            _heldButtons.Add(code);
            _shake.Reset();
        }
        else
        {
            _heldButtons.Remove(code);
        }

        var titleBarPress = _titleBarPress;
        var fullscreenPress = _fullscreenPress;
        if (code == InputConstants.ButtonLeft)
        {
            _titleBarPress = null;
            _fullscreenPress = null;
        }

        var dialogProcess = _scene.DashboardDialogProcess;
        SurfaceHandler? titleBarOwner = null;
        var capture = dialogProcess == 0 ? _seat.CapturedPointer(_scene) : null;
        var dragTarget = capture ?? PointerWindow(dialogProcess, out titleBarOwner);
        if (_seat.RouteDialogDragButton(code, pressed))
        {
            if (!pressed)
            {
                _buttonPressTargets.Remove(code);
            }
            return;
        }
        if (_seat.RouteDragButton(code, pressed, dragTarget, LocalX(dragTarget), LocalY(dragTarget)))
        {
            if (!pressed)
            {
                _buttonPressTargets.Remove(code);
                _scene.MarkDirty();
            }
            return;
        }

        if (_shell?.Screenshot is { IsSelecting: true } screenshot)
        {
            if (pressed)
            {
                _chromePressConsumedButtons.Add(code);
                if (code == InputConstants.ButtonLeft)
                {
                    screenshot.BeginDrag((_cursorX, _cursorY));
                }
                else if (code == InputConstants.ButtonRight)
                {
                    screenshot.Cancel();
                }
            }
            else if (_chromePressConsumedButtons.Remove(code) && code == InputConstants.ButtonLeft)
            {
                screenshot.EndDrag((_cursorX, _cursorY));
            }

            _scene.MarkDirty();
            return;
        }

        // A press eaten by the shell chrome swallows its own release: no
        // client may see a release for a press it never received, and no
        // press may lose the release it is owed. Consumed buttons are a set
        // of codes, so a second chrome press with another button cannot
        // orphan the first button's release.
        if (!pressed)
        {
            if (_settingsPressConsumedButtons.Remove(code))
            {
                if (_shell is { } settingsOwner)
                {
                    settingsOwner.Settings.PointerReleased();
                    settingsOwner.OutputAudio.PointerReleased();
                }

                return;
            }

            if (code == InputConstants.ButtonLeft && _shell is { TaskbarPress: { } press } openShell)
            {
                openShell.TaskbarPress = null;
                _chromePressConsumedButtons.Remove(code);
                CompleteTaskbarPress(openShell, press);
                return;
            }

            if (_chromePressConsumedButtons.Remove(code))
            {
                if (code == InputConstants.ButtonLeft && _keyboardPress is not null)
                {
                    CompleteKeyboardPress(time);
                }
                else if (code == InputConstants.ButtonLeft && fullscreenPress is { } control)
                {
                    if (capture is null && _scene.CompleteFullscreenPress(control, _cursorX, _cursorY) &&
                        control.Action == FullscreenAction.Quit && _shell is { } fullscreenShell)
                    {
                        QuitFullscreenApp(fullscreenShell, control.Window);
                    }
                }
                else if (code == InputConstants.ButtonLeft && titleBarPress is { } titlePress && titlePress.Surface == titleBarOwner)
                {
                    _scene.ActivateTitleBarAction(titlePress.Surface, titlePress.Action, _cursorX, _cursorY);
                }

                return;
            }
        }

        if (pressed && _shell?.TaskbarPress is not null)
        {
            _chromePressConsumedButtons.Add(code);
            return;
        }

        // The in-compositor confirmation is modal over dashboard, settings
        // panel and windows alike: a press on its buttons answers it, any
        // other press is consumed without dismissing it.
        if (pressed && _shell is { ConfirmDialog.IsOpen: true } confirmShell)
        {
            _chromePressConsumedButtons.Add(code);
            if (code == InputConstants.ButtonLeft)
            {
                var (confirmWidth, confirmHeight) = _scene.OutputSize;
                confirmShell.ConfirmDialog.Press(confirmWidth, confirmHeight, _cursorX, _cursorY);
            }
            return;
        }

        if (pressed && capture is null && dialogProcess == 0 && _shell is { } keyboardShell &&
            PressKeyboard(keyboardShell, code))
        {
            _chromePressConsumedButtons.Add(code);
            return;
        }

        // An explicit xdg_popup grab takes precedence over other shell chrome.
        // Owner surfaces remain interactive; outside presses dismiss the grab
        // and are consumed rather than leaking to an unrelated client.
        if ((_shell?.Dashboard.IsOpen != true || dialogProcess != 0) && _scene.TopmostPopupGrab is { } grabbedPopup &&
            (dialogProcess == 0 || Scene.IsDashboardDialog(grabbedPopup.Surface, dialogProcess)))
        {
            if (pressed)
            {
                var target = _scene.HitTest(_cursorX, _cursorY, out _, dialogProcess);
                if (target is null)
                {
                    _scene.DismissPopupGrabs();
                    _chromePressConsumedButtons.Add(code);
                    if (_scene.TopmostPopupGrab is null)
                    {
                        var hit = _scene.HitTest(_cursorX, _cursorY, out _, dialogProcess);
                        if (hit is null)
                        {
                            _seat.SetKeyboardFocus(null, _pressedKeys);
                        }
                        else if (TryGetPressFocusTarget(hit, out var dismissedFocus))
                        {
                            _seat.SetKeyboardFocus(dismissedFocus, _pressedKeys);
                        }
                    }

                    return;
                }

                _seat.SetPointerFocus(target, LocalX(target), LocalY(target));
                _buttonPressTargets[code] = target;
                if (!ReferenceEquals(target, grabbedPopup.Surface))
                {
                    _scene.Raise(target);
                }

                _seat.SetKeyboardFocus(grabbedPopup.Surface, _pressedKeys);
                _seat.SendButton(target, code, pressed: true, time, (_cursorX, _cursorY));
                _seat.SendPointerFrame(target);
                return;
            }

            if (_buttonPressTargets.Remove(code, out var popupPressTarget))
            {
                _seat.SetPointerFocus(popupPressTarget, LocalX(popupPressTarget), LocalY(popupPressTarget));
                _seat.SendButton(popupPressTarget, code, pressed: false, time);
                _seat.SendPointerFrame(popupPressTarget);
            }

            return;
        }

        if (dialogProcess != 0)
        {
            ForwardClientButton(code, pressed, time, dragTarget, titleBarOwner);
            return;
        }

        if (pressed && _shell is { } noticeShell && PressNotification(noticeShell, code))
        {
            _chromePressConsumedButtons.Add(code);
            return;
        }

        if (pressed && capture is null && _scene.FullscreenControlAt(_cursorX, _cursorY) is { } fullscreenControl)
        {
            if (code == InputConstants.ButtonLeft)
            {
                _fullscreenPress = fullscreenControl;
            }
            _chromePressConsumedButtons.Add(code);
            _seat.SetPointerFocus(null, 0, 0);
            return;
        }

        if (pressed && _shell is { DockMenu: { } menu } menuShell)
        {
            menuShell.DockMenu = null;
            if (code == InputConstants.ButtonLeft && menu.ReloadTaskbar && menu.Bounds.Contains(_cursorX, _cursorY))
            {
                try
                {
                    var result = ReloadTaskbar();
                    menuShell.Notifications.Show(default, "ATOMIC", result, "", 2200);
                }
                catch (InvalidOperationException error)
                {
                    menuShell.Notifications.Show(default, "ATOMIC", "Taskbar reload failed", error.Message, 6000);
                }
            }
            else if (code == InputConstants.ButtonLeft && menu.HitMove(_cursorX, _cursorY) &&
                menu.MoveWindow is { } windowToMove && _scene.TryMoveWindowHere(windowToMove))
            {
                FocusNewWindow(windowToMove);
            }
            else if (code == InputConstants.ButtonLeft && menu.TileWindow is { } windowToTile &&
                menu.HitTileChoice(_cursorX, _cursorY) is { } side && _scene.DockWindow(windowToTile, side))
            {
                _scene.Raise(windowToTile);
                FocusNewWindow(windowToTile);
            }
            else if (code == InputConstants.ButtonLeft && menu.EnterFullscreenChoice.Contains(_cursorX, _cursorY) &&
                menu.EnterFullscreenWindow is { } windowToFullscreen && _scene.EnterFullscreen(windowToFullscreen))
            {
                FocusNewWindow(windowToFullscreen);
            }
            else if (code == InputConstants.ButtonLeft && menu.HitStartup(_cursorX, _cursorY) &&
                menu.StartupId is { } startupId)
            {
                menuShell.LaunchPreferences?.ToggleStartup(startupId);
            }
            else if (code == InputConstants.ButtonLeft && menu.HitStartFullscreen(_cursorX, _cursorY) &&
                menu.StartupId is { } fullscreenId)
            {
                menuShell.LaunchPreferences?.ToggleFullscreen(fullscreenId);
            }
            else if (code == InputConstants.ButtonLeft && menu.HitExitFullscreen(_cursorX, _cursorY) &&
                menu.FullscreenWindow is { IsInputVisible: true, XdgRole.Toplevel: { } fullscreen })
            {
                fullscreen.SetFullscreen(false);
            }
            else if (code == InputConstants.ButtonLeft && menu.HitRemovePin(_cursorX, _cursorY) &&
                menu.RemovePinId is { } removePinId)
            {
                UpdatePins(menuShell, "Could not remove taskbar icon", other => menuShell.RemovePin(removePinId, other));
            }
            else if (code == InputConstants.ButtonLeft && menu.HitAddPin(_cursorX, _cursorY) &&
                menu.AddPinId is { } addPinId)
            {
                UpdatePins(menuShell, "Could not pin app to taskbar", other => menuShell.AddPin(addPinId, other));
            }
            else if (code == InputConstants.ButtonLeft && menu.HitQuit(_cursorX, _cursorY))
            {
                QuitApp(menuShell, menu.QuitArgv, menu.CloseWindows);
            }
            else if (code == InputConstants.ButtonLeft && menu.HitClose(_cursorX, _cursorY))
            {
                foreach (var window in menu.CloseWindows)
                {
                    if (window.Scene == _scene && window.IsMapped && !window.Gone)
                    {
                        window.XdgRole?.Close();
                    }
                }
            }

            _scene.MarkDirty();
            _chromePressConsumedButtons.Add(code);
            return;
        }

        if (pressed && _shell?.AudioDeviceMenu(_scene.OutputSize.Width, _scene.OutputSize.Height) is { } devices)
        {
            if (code == InputConstants.ButtonLeft && devices.Bounds.Contains(_cursorX, _cursorY))
                devices.Settings.PressDeviceMenu(devices.Bounds, _cursorX, _cursorY);
            else if (!devices.Bounds.Contains(_cursorX, _cursorY))
                devices.Settings.CloseDeviceMenu();
            _chromePressConsumedButtons.Add(code);
            _scene.MarkDirty();
            return;
        }

        // The settings panel is drawn over the taskbar and owns all presses
        // in its bounds. Its sliders may continue a drag outside it.
        if (pressed && _shell is { Dashboard.IsOpen: true } dashboardShell && PressDashboard(dashboardShell, code))
        {
            return;
        }

        if (_shell is { FloatingSettings: { } settings } settingsShell)
        {
            var (width, height) = _scene.OutputSize;
            var layout = settingsShell.LastBarLayout ?? settingsShell.ComputeBarLayout(width, height, _scene.TaskWindows());
            var panel = settingsShell.FloatingSettingsBounds(settings, layout, width, height);
            if (panel.Contains(_cursorX, _cursorY) || settings.IsDraggingSlider)
            {
                if (code != InputConstants.ButtonLeft || settings.HandlePointer(_cursorX, _cursorY, panel, pressed))
                {
                    _settingsPressConsumedButtons.Add(code);
                    _scene.MarkDirty();
                    return;
                }
            }

            var anchor = ReferenceEquals(settings, settingsShell.OutputAudio) ? layout.Volume : layout.Clock;
            if (pressed && !anchor.Contains(_cursorX, _cursorY) && !settings.IsDraggingSlider)
            {
                settings.Close();
                settingsShell.UpdateDockReveal(_cursorY, height);
                _scene.MarkDirty();
            }
        }

        // Shell chrome eats clicks first: the settings panel, floating taskbar,
        // then click-outside dismissal. None may leak into client windows underneath.
        if (pressed && _shell is { } shell)
        {
            var (outputWidth, outputHeight) = _scene.OutputSize;
            var layout = shell.LastBarLayout
                ?? shell.ComputeBarLayout(outputWidth, outputHeight, _scene.TaskWindows());
            if (shell.DockOnScreen && layout.Bounds.Contains(_cursorX, _cursorY))
            {
                if (code == InputConstants.ButtonRight)
                {
                    OpenDockMenu(shell, layout, outputWidth);
                }
                else if (code == InputConstants.ButtonLeft)
                {
                    BeginTaskbarPress(shell, layout, _cursorX, _cursorY);
                }

                _chromePressConsumedButtons.Add(code);
                return;
            }

            if (shell.FloatingSettings is { } remainingPanel)
            {
                remainingPanel.Close();
                _scene.MarkDirty();
                _chromePressConsumedButtons.Add(code);
                return;
            }
        }

        ForwardClientButton(code, pressed, time, dragTarget, titleBarOwner);
    }

    private void ForwardClientButton(int code, bool pressed, uint time, SurfaceHandler? dragTarget, SurfaceHandler? titleBarOwner)
    {
        if (pressed && titleBarOwner is not null)
        {
            if (code == InputConstants.ButtonLeft)
            {
                _scene.RaiseAndFocus(titleBarOwner, _seat, _pressedKeys);
                if (WindowChrome.Hit(titleBarOwner, _cursorX, _cursorY) is { } action)
                {
                    _titleBarPress = (titleBarOwner, action);
                }
                else if (titleBarOwner.XdgRole?.Toplevel?.TryStartTitleBarMove(_seat, code, (_cursorX, _cursorY)) == true)
                {
                    return;
                }
            }
            else if (code == InputConstants.ButtonRight)
            {
                _scene.OpenWindowMenu(titleBarOwner, (_cursorX, _cursorY));
            }

            _chromePressConsumedButtons.Add(code);
            _seat.SetPointerFocus(null, 0, 0);
            return;
        }

        // The window under the cursor is authoritative for a press (click-to-
        // focus, raise on press). Its release is owed back to the surface
        // that received the press — an implicit grab, lite — wherever the
        // cursor wandered to since; a release whose press never reached a
        // surface is dropped (no client may see a release without a press).
        if (pressed)
        {
            if (dragTarget is null)
            {
                _seat.SetPointerFocus(null, 0, 0);
                return;
            }

            var target = dragTarget;
            // XWayland routes input within the X display using screen coordinates, but
            // it synthesizes releases on Wayland pointer enter. Anchor the press on
            // the toplevel so tearing down its menu cannot force a mid-drag enter.
            if (target is { IsXWayland: true } popup &&
                popup.MainSurface.XdgRole is { PopupRole: not null, RootToplevelSurface: { IsInputVisible: true } window } &&
                window.Session == popup.Session)
            {
                target = window;
            }
            _seat.SetPointerFocus(target, LocalX(target), LocalY(target));
            _buttonPressTargets[code] = target;
            _scene.Raise(dragTarget);

            if (TryGetPressFocusTarget(dragTarget, out var pressFocus))
            {
                _seat.SetKeyboardFocus(pressFocus is null ? null : _scene.FrontmostDialog(pressFocus) ?? pressFocus, _pressedKeys);
            }
        }
        else if (_buttonPressTargets.Remove(code, out var pressedTarget))
        {
            _seat.SetPointerFocus(pressedTarget, LocalX(pressedTarget), LocalY(pressedTarget));
            if (_seat.PointerFocus is { } pointerTarget)
            {
                _seat.SendButton(pointerTarget, code, pressed: false, time);
                _seat.SendPointerFrame(pointerTarget);
            }

            return;
        }
        else
        {
            return; // release with no press behind it
        }

        if (_seat.PointerFocus is { } target2)
        {
            _seat.SendButton(target2, code, pressed, time, (_cursorX, _cursorY));
            _seat.SendPointerFrame(target2);
        }
    }

    /// <summary>
    /// The greeter's keyboard path: keys (and autorepeat) go to the login
    /// form, and Ctrl+Alt+Fn still switches VTs when this process owns one.
    /// Under greetd the switch callback is absent — greetd owns the VT — so
    /// the chord falls through to the form and is harmless there.
    /// </summary>
    private void RouteGreeterKey(Action<ushort, int> greeterKey, InputEvent e)
    {
        // BTN_* codes are pointer buttons, not characters.
        if (e.Type != InputConstants.EventKey || e.Code >= 0x100)
        {
            return;
        }

        var pressed = e.Value != InputConstants.KeyReleased;
        if (pressed)
        {
            _pressedKeys.Add(e.Code);
        }
        else
        {
            _pressedKeys.Remove(e.Code);
        }

        // The release of a consumed chord key is swallowed with its press.
        if (!pressed && _consumedKeys.Remove(e.Code))
        {
            return;
        }

        if (e.Value == InputConstants.KeyPressed
            && CtrlDown
            && AltDown
            && VtForKey(e.Code) is { } vt
            && _switchVt is { } switchVt)
        {
            _consumedKeys.Add(e.Code);
            switchVt(vt);
            return;
        }

        if (!_consumedKeys.Contains(e.Code))
        {
            greeterKey(e.Code, e.Value);
        }
    }

    private void HandleKey(InputEvent e)
    {
        // Kernel autorepeat is not forwarded: clients repeat on their own
        // schedule via repeat_info, and re-sending press would violate the
        // "no release without a press" rule for focused-mid-type clients.
        // The switcher and Dashboard can repeat navigation or text editing
        // keys locally, without forwarding them to a client.
        if (e.Value == InputConstants.KeyRepeated)
        {
            if (_shell?.ConfirmDialog.IsOpen == true)
            {
                return;
            }
            if (e.Code == InputConstants.KeyTab
                && AltDown
                && _shell is { Switcher.IsOpen: true } repeatShell)
            {
                repeatShell.Switcher.Next(backwards: ShiftDown, _scene.TaskWindows());
                _scene.MarkDirty();
            }
            else if (_scene.DashboardDialogProcess == 0 && _shell is { Dashboard.IsOpen: true } repeatDashboard &&
                _consumedKeys.Contains(e.Code) && e.Code is InputConstants.KeyBackspace or InputConstants.KeyUp or
                    InputConstants.KeyDown or InputConstants.KeyLeft or InputConstants.KeyRight)
            {
                HandleDashboardKey(repeatDashboard, e.Code);
            }

            return;
        }

        var pressed = e.Value != InputConstants.KeyReleased;
        var isSuper = e.Code is InputConstants.KeyLeftMeta or InputConstants.KeyRightMeta;
        var isModifier = isSuper || e.Code is InputConstants.KeyLeftAlt or InputConstants.KeyRightAlt
            or InputConstants.KeyLeftShift or InputConstants.KeyRightShift or InputConstants.KeyLeftCtrl or InputConstants.KeyRightCtrl;
        var toggleDashboard = !pressed && isSuper && _superTap && _pressedKeys.Contains(e.Code);
        if (isSuper || pressed)
        {
            _superTap = pressed && isSuper && _pressedKeys.Count == 0 && _heldButtons.Count == 0;
        }

        // The release of a binding-consumed key is swallowed with its press,
        // so a consumed key never appears in enter frames or at a client.
        if (!pressed && _consumedKeys.Remove(e.Code))
        {
            SendModifiers(_seat.KeyboardFocus);
            return;
        }

        if (_scene.DashboardDialogProcess is not 0 and var dialogProcess)
        {
            HandleDashboardDialogKey(e, pressed, dialogProcess);
            return;
        }

        // The in-compositor confirmation is modal: Esc declines, other keys
        // are consumed, and nothing reaches the dashboard, settings panel or
        // clients underneath. Modifiers still track normally (so VT
        // switching and Alt+mnemonic keep working), and Super never toggles
        // the dashboard out from under it.
        // Super+Esc keeps its emergency-quit meaning even under the modal.
        if (_shell is { ConfirmDialog.IsOpen: true } confirmShell &&
            !(pressed && e.Code == InputConstants.KeyEsc && SuperDown))
        {
            _superTap = false;
            if (pressed && TrySwitchVt(e.Code))
            {
                _consumedKeys.Add(e.Code);
                return;
            }

            if (isModifier)
            {
                ForwardKey(e, pressed, _seat.KeyboardFocus);
                return;
            }

            if (pressed)
            {
                _consumedKeys.Add(e.Code);
                confirmShell.ConfirmDialog.HandleKey(e.Code, AltDown);
            }
            return;
        }

        if (pressed && e.Code == InputConstants.KeyEsc && _seat.Drag.Cancel())
        {
            _consumedKeys.Add(e.Code);
            _scene.MarkDirty();
            return;
        }

        // The Alt+Tab switcher's keys come before every other consumer: Tab
        // is consumed outright (its release with it), and Esc cancels the
        // switch rather than reaching a client or closing the settings panel.
        if (pressed && e.Code == InputConstants.KeyTab && AltDown && _shell is { Dashboard.IsOpen: true } dashboardShell)
        {
            CloseDashboard(dashboardShell);
        }
        if (_shell is { } switcherShell && HandleTaskSwitcher(switcherShell, e, pressed))
        {
            return;
        }

        // Bindings see the raw key before it joins the pressed set, so the
        // key that triggered one is never part of a later enter frame.
        if (e.Value == InputConstants.KeyPressed && TryHandleBinding(e.Code))
        {
            _consumedKeys.Add(e.Code);
            SendModifiers(_seat.KeyboardFocus);
            return;
        }

        if (pressed && _shell?.Screenshot.IsSelecting == true)
        {
            _consumedKeys.Add(e.Code);
            return;
        }

        // The topmost grabbed popup retains keyboard focus and Esc dismisses
        // the full grab stack instead of leaking the key to another client.
        if (pressed && e.Code == InputConstants.KeyEsc && _scene.TopmostPopupGrab is not null)
        {
            _scene.DismissPopupGrabs();
            _consumedKeys.Add(e.Code);
            SendModifiers(_seat.KeyboardFocus);
            return;
        }

        if (pressed && e.Code == InputConstants.KeyEsc &&
            _shell is { } menuShell && (menuShell.DockMenu is not null || menuShell.TaskbarPress is not null))
        {
            menuShell.DockMenu = null;
            menuShell.TaskbarPress = null;
            menuShell.UpdateDockReveal(_cursorY, _scene.OutputSize.Height);
            _scene.MarkDirty();
            _consumedKeys.Add(e.Code);
            return;
        }

        if (pressed && e.Code == InputConstants.KeyEsc &&
            _shell?.AudioDeviceMenu(_scene.OutputSize.Width, _scene.OutputSize.Height) is { } devices)
        {
            devices.Settings.CloseDeviceMenu();
            _consumedKeys.Add(e.Code);
            return;
        }

        if (pressed && !isModifier && _shell is { Dashboard.IsOpen: true } dashboard)
        {
            HandleDashboardKey(dashboard, e.Code);
            _consumedKeys.Add(e.Code);
            return;
        }

        // The settings panel, when open, eats Esc: it closes the panel, and
        // the key never reaches a client (press and release alike).
        if (pressed && _shell is { FloatingSettings: { } settings } settingsShell && settings.HandleKey(e.Code))
        {
            settingsShell.UpdateDockReveal(_cursorY, _scene.OutputSize.Height);
            _consumedKeys.Add(e.Code);
            SendModifiers(_seat.KeyboardFocus);
            return;
        }

        ForwardKey(e, pressed, _seat.KeyboardFocus);
        if (toggleDashboard && _shell is { Screenshot.IsSelecting: false } shell)
        {
            ToggleDashboard(shell);
        }
    }

    private void ForwardKey(InputEvent e, bool pressed, SurfaceHandler? focus)
    {
        if (pressed)
        {
            _pressedKeys.Add(e.Code);
        }
        else
        {
            _pressedKeys.Remove(e.Code);
        }

        if (pressed && e.Code == InputConstants.KeyNumLock)
        {
            _numLocked = !_numLocked;
        }

        if (focus is not null)
        {
            _seat.SendKey(focus, e.Code, pressed, e.TimeMs);
        }

        // The mask is tracked even unfocused; sent when there is a focus.
        SendModifiers(focus);
    }

    private bool TrySwitchVt(int code)
    {
        // Ctrl+Alt+Fn switches VT — the kernel's own handling never fires
        // because this session owns the input devices exclusively, so the
        // display server performs the switch itself.
        if (CtrlDown && AltDown && VtForKey(code) is { } vt && _switchVt is { } switchVt)
        {
            switchVt(vt);
            return true;
        }
        return false;
    }

    internal byte[] CaptureScreenshot(bool region)
    {
        ScreenshotSelection screenshot;
        var reply = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_desktopActive || Suspended || SessionLocked || _greeterKey is not null || _heldButtons.Count != 0 ||
                _shell?.Screenshot is not { } available)
            {
                throw new InvalidOperationException("The desktop is not ready to capture a screenshot.");
            }

            screenshot = available;
            var (width, height) = _scene.OutputSize;
            screenshot.BeginRequest(region, width, height, reply);
            if (region)
                _seat.SetPointerFocus(null, 0, 0);
            _scene.MarkDirty();
        }

        try
        {
            return reply.Task.WaitAsync(region ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(10))
                .GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            if (screenshot.CancelRequest(reply))
                _scene.MarkDirty();
            throw new InvalidOperationException("The screenshot request timed out.");
        }
    }

    /// <summary>The fixed keybindings. True = the key is consumed outright.</summary>
    private bool TryHandleBinding(int code)
    {
        if (TrySwitchVt(code))
        {
            return true;
        }

        if (_shell?.Screenshot is { } screenshot)
        {
            if (code == InputConstants.KeyPrintScreen)
            {
                if (ShiftDown)
                {
                    var (width, height) = _scene.OutputSize;
                    screenshot.CaptureOutput(width, height);
                }
                else if (_heldButtons.Count == 0)
                {
                    screenshot.Start();
                    _seat.SetPointerFocus(null, 0, 0);
                }

                _scene.MarkDirty();
                return true;
            }

            if (code == InputConstants.KeyEsc && !SuperDown && screenshot.Cancel())
            {
                _scene.MarkDirty();
                return true;
            }
        }

        if (code == InputConstants.KeyF4 && AltDown && _shell?.Dashboard.IsOpen != true)
        {
            _seat.KeyboardFocus?.XdgRole?.RootToplevelSurface?.XdgRole?.Close();
            return true;
        }

        if (code == InputConstants.KeyK && SuperDown && !AltDown && !CtrlDown && !ShiftDown &&
            _shell is { Screenshot.IsSelecting: false, Switcher.IsOpen: false } keyboardShell && !_seat.Drag.IsActive)
        {
            ToggleKeyboard(keyboardShell);
            return true;
        }

        if (code == InputConstants.KeyEsc && SuperDown)
        {
            _quit();
            return true;
        }

        if (code == InputConstants.KeyF11 && SuperDown && !AltDown && !CtrlDown && !ShiftDown &&
            _shell is { Dashboard.IsOpen: false, Screenshot.IsSelecting: false } && !_seat.Drag.IsActive &&
            _seat.KeyboardFocus?.XdgRole?.RootToplevelSurface?.XdgRole?.Toplevel is { CanToggleFullscreen: true } top)
        {
            top.SetFullscreen(!top.IsFullscreen);
            return true;
        }

        if (code is InputConstants.KeyLeft or InputConstants.KeyRight && SuperDown && !AltDown && !CtrlDown && !ShiftDown &&
            _shell is { Dashboard.IsOpen: false, Screenshot.IsSelecting: false } && !_seat.Drag.IsActive &&
            _seat.KeyboardFocus?.XdgRole?.RootToplevelSurface is { } window)
        {
            var side = code == InputConstants.KeyLeft ? WindowDock.Left : WindowDock.Right;
            return _scene.DockWindow(window, side, toggle: true);
        }

        return false;
    }

    /// <summary>
    /// The Alt+Tab switcher's keys: Alt+Tab opens over the scene's windows
    /// (selecting the previous window) and steps on later presses, Shift
    /// reversing the direction; Esc cancels without focusing. An Alt release
    /// first goes to the outgoing window, then commits the selection with
    /// the resulting modifier state. True = the key is consumed.
    /// </summary>
    private bool HandleTaskSwitcher(Shell shell, InputEvent e, bool pressed)
    {
        var switcher = shell.Switcher;
        var isAlt = e.Code is InputConstants.KeyLeftAlt or InputConstants.KeyRightAlt;

        // A switch always runs with Alt held. If the pressed set lost it —
        // a VT switch resets the state and the releases go to the other
        // session — close the stale overlay now, rather than let a later
        // chord commit a snapshot nobody is looking at.
        if (switcher.IsOpen && !AltDown)
        {
            switcher.Cancel();
            _scene.MarkDirty();
        }

        if (!pressed)
        {
            if (!isAlt || !switcher.IsOpen)
            {
                return false;
            }

            // Finish the chord on the outgoing window before sending enter.
            // A bare Alt release in the incoming window can activate its menu.
            _pressedKeys.Remove(e.Code);
            var outgoing = _seat.KeyboardFocus;
            if (outgoing is not null)
            {
                _seat.SendKey(outgoing, e.Code, pressed: false, e.TimeMs);
            }

            SendModifiers(outgoing);
            if (switcher.Commit() is { } surface && shell.Windows is { } windows && switcher.CanSelect(surface))
            {
                // A popup grab otherwise keeps intercepting pointer presses
                // and can put keyboard focus back on the old window. End it
                // before handing focus to the selection, including when the
                // selection is the popup's own parent window.
                _scene.DismissPopupGrabs();
                windows.RaiseAndFocus(surface, [.. _pressedKeys]);
            }

            _scene.MarkDirty();
            return true;
        }

        if (e.Code == InputConstants.KeyEsc && switcher.IsOpen)
        {
            switcher.Cancel();
            _consumedKeys.Add(e.Code);
            _scene.MarkDirty();
            SendModifiers(_seat.KeyboardFocus);
            return true;
        }

        if (e.Code != InputConstants.KeyTab || !AltDown)
        {
            return false;
        }

        if (switcher.IsOpen)
        {
            switcher.Next(backwards: ShiftDown, _scene.TaskWindows());
        }
        else
        {
            var focus = _seat.KeyboardFocus;
            var focusedWindow = focus?.XdgRole?.RootToplevelSurface ?? focus;
            CloseKeyboard(shell);
            switcher.Open(_scene.TaskWindows(), focusedWindow, backwards: ShiftDown);
        }

        _consumedKeys.Add(e.Code);
        _scene.MarkDirty();
        SendModifiers(_seat.KeyboardFocus);
        return true;
    }

    /// <summary>The VT number a function key selects (F1..F12 → VT 1..12).</summary>
    internal static int? VtForKey(int code) => code switch
    {
        >= InputConstants.KeyF1 and <= InputConstants.KeyF10 => code - InputConstants.KeyF1 + 1,
        InputConstants.KeyF11 => 11,
        InputConstants.KeyF12 => 12,
        _ => null,
    };

    private static string[]? QuitActionFor(string desktopId)
    {
        var path = DesktopLocator.FindDesktopFile([desktopId], DesktopLocator.DefaultSearchDirs());
        return path is null ? null : DesktopEntry.QuitAction(path);
    }

    private void QuitFullscreenApp(Shell shell, XdgToplevelHandler window)
    {
        var appId = window.AppId;
        if (string.IsNullOrWhiteSpace(appId))
        {
            QuitApp(shell, null, [window.Surface]);
            return;
        }

        var pin = shell.Pinned.FirstOrDefault(candidate => PinnedMatch.Matches(appId, candidate.MatchKeys));
        var desktopId = pin?.DesktopId ?? shell.FindPinDesktopId(appId);
        var windows = _scene.TaskWindows().Where(task => task.Surface == window.Surface ||
            (pin is null ? string.Equals(task.AppId, appId, StringComparison.OrdinalIgnoreCase)
                : PinnedMatch.Matches(task.AppId, pin.MatchKeys))).Select(task => task.Surface);
        QuitApp(shell, desktopId is null ? null : QuitActionFor(desktopId), windows);
    }

    private void QuitApp(Shell shell, string[]? command, IEnumerable<SurfaceHandler> windows)
    {
        if (command is not null)
        {
            shell.Windows?.Launch(command);
            return;
        }

        foreach (var window in windows)
        {
            if (window.Scene == _scene && window.IsMapped && !window.Gone)
                window.XdgRole?.Close();
        }
    }

    private void OpenDockMenu(Shell shell, BarLayout layout, int outputWidth)
    {
        if (shell.CanReloadTaskbar && layout.Clock.Contains(_cursorX, _cursorY))
        {
            shell.DockMenu = DockMenu.CreateTaskbarMenu(layout.Clock, outputWidth);
            _scene.MarkDirty();
            return;
        }

        var remoteTasks = _scene.OtherDesktop?.TaskWindows() ?? [];
        var pin = layout.Pinned.FirstOrDefault(button => button.Rect.Contains(_cursorX, _cursorY));
        if (pin is not null)
        {
            var windows = _scene.TaskWindows()
                .Where(task => PinnedMatch.Matches(task.AppId, pin.Launcher.MatchKeys))
                .Select(task => task.Surface).ToArray();
            var remote = remoteTasks.LastOrDefault(task =>
                PinnedMatch.Matches(task.AppId, pin.Launcher.MatchKeys))?.Surface;
            var preferences = shell.LaunchPreferences;
            var startupId = preferences is null || pin.Launcher.IsKeyboard ? null : pin.Launcher.DesktopId;
            shell.DockMenu = DockMenu.Create(pin.Rect, outputWidth, windows, remote, startupId,
                startupId is not null && preferences!.StartsAtLogin(startupId), removePinId: pin.Launcher.DesktopId,
                quitArgv: pin.Launcher.IsKeyboard ? null : QuitActionFor(pin.Launcher.DesktopId), canQuit: windows.Length > 0,
                tileWindow: windows.LastOrDefault(CanTileFromDock),
                startsFullscreen: startupId is not null && preferences!.StartsFullscreen(startupId),
                fullscreenWindow: windows.LastOrDefault(IsFullscreenFromDock));
            _scene.MarkDirty();
            return;
        }

        foreach (var (rect, task) in layout.Tasks)
        {
            if (rect.Contains(_cursorX, _cursorY) && task.Surface.IsMapped && !task.Surface.Gone)
            {
                var remote = string.IsNullOrEmpty(task.AppId) ? null : remoteTasks.LastOrDefault(candidate =>
                    string.Equals(candidate.AppId, task.AppId, StringComparison.OrdinalIgnoreCase))?.Surface;
                var pinId = shell.ResolvePin is not null ? shell.FindPinDesktopId(task.AppId) : null;
                if (pinId is not null && shell.Pinned.Any(launcher => launcher.DesktopId == pinId))
                {
                    pinId = null;
                }
                var quitId = shell.FindPinDesktopId(task.AppId);
                var appWindows = string.IsNullOrEmpty(task.AppId) ? [task.Surface] : _scene.TaskWindows()
                    .Where(candidate => string.Equals(candidate.AppId, task.AppId, StringComparison.OrdinalIgnoreCase))
                    .Select(candidate => candidate.Surface).ToArray();
                shell.DockMenu = DockMenu.Create(rect, outputWidth, appWindows, remote, addPinId: pinId,
                    quitArgv: quitId is null ? null : QuitActionFor(quitId), canQuit: true,
                    tileWindow: CanTileFromDock(task.Surface) ? task.Surface : null,
                    fullscreenWindow: IsFullscreenFromDock(task.Surface) ? task.Surface : null);
                _scene.MarkDirty();
                return;
            }
        }
    }

    private static bool CanTileFromDock(SurfaceHandler surface) =>
        surface.IsInputVisible && surface.XdgRole?.Toplevel is { CanDock: true };

    private static bool IsFullscreenFromDock(SurfaceHandler surface) =>
        surface.IsInputVisible && surface.XdgRole?.Toplevel is { IsFullscreen: true };

    private bool PressNotification(Shell shell, int code)
    {
        var width = _scene.OutputSize.Width;
        var inDashboard = shell.Dashboard.IsOpen;
        if (code != InputConstants.ButtonLeft)
        {
            return shell.Notifications.Hit(width, _cursorX, _cursorY, inDashboard);
        }
        if (!shell.Notifications.Click(width, _cursorX, _cursorY, inDashboard, out var source))
        {
            return false;
        }
        if (source is { } sender && _scene.PresentNotificationWindow(sender, _seat, [.. _pressedKeys]) && inDashboard)
        {
            CloseDashboard(shell);
        }
        return true;
    }

    internal string ReloadTaskbar()
    {
        lock (_gate)
        {
            var shell = _shell ?? throw new InvalidOperationException("Taskbar is unavailable");
            return shell.ReloadTaskbar();
        }
    }

    internal string DescribeModules()
    {
        lock (_gate)
        {
            var shell = _shell ?? throw new InvalidOperationException("Modules are unavailable");
            return shell.DescribeModules();
        }
    }

    internal string ReloadModule(string module)
    {
        if (module == "taskbar")
        {
            return ReloadTaskbar();
        }

        lock (_gate)
        {
            var shell = _shell ?? throw new InvalidOperationException("Modules are unavailable");
            if (module == WindowChromeModules.Id)
            {
                return shell.ReloadWindowChrome();
            }
            if (module == "dashboard")
            {
                return shell.ReloadDashboardWidgets(null);
            }

            foreach (var (page, id, _) in DashboardWidgetModules.Entries)
            {
                if (module == id)
                {
                    return shell.ReloadDashboardWidgets(page);
                }
            }
            throw new InvalidOperationException($"Unknown module: {module}");
        }
    }

    private void BeginTaskbarPress(Shell shell, BarLayout layout, int x, int y)
    {
        if (layout.Volume.Contains(x, y))
        {
            if (shell.Dashboard.IsOpen) CloseDashboard(shell);
            shell.Settings.Close();
            shell.OutputAudio.Toggle();
            _scene.MarkDirty();
            return;
        }

        if (shell.Settings.IsOpen && !shell.Dashboard.IsOpen && !layout.Clock.Contains(x, y))
        {
            shell.Settings.Close();
        }

        if (layout.Clock.Contains(x, y))
        {
            ToggleDashboard(shell, DashboardPage.Audio);
            return;
        }

        if (layout.WeatherLinkAt(x, y) is { } weatherLink)
        {
            if (shell.Dashboard.IsOpen) CloseDashboard(shell);
            shell.Windows?.Launch(["xdg-open", weatherLink]);
            return;
        }

        if (DockPress.At(layout, (x, y)) is { } press)
        {
            var label = shell.HoverLabel(layout, (x, y), _scene.OutputSize.Width);
            shell.TaskbarPress = press;
            _scene.MarkDirty(layout.Bounds.ToDamage(_scene.Scale));
            if (label is { } dismissed)
            {
                _scene.MarkDirty(dismissed.Bounds.ToDamage(_scene.Scale));
            }
        }
    }

    private void CompleteTaskbarPress(Shell shell, DockPress press)
    {
        var (width, height) = _scene.OutputSize;
        var layout = shell.LastBarLayout ?? shell.ComputeBarLayout(width, height, _scene.TaskWindows());
        var point = (X: _cursorX, Y: _cursorY);
        shell.UpdateDockReveal(_cursorY, height);
        _scene.MarkDirty();

        if (press.IsDrag(point))
        {
            if (press.DropAt(layout, point) is not { } drop)
            {
                return;
            }
            if (press.DesktopId is { } desktopId && drop.DesktopId is { } anchorId)
            {
                UpdatePins(shell, "Could not move taskbar icon", other => shell.MovePin(desktopId, anchorId, drop.After, other));
            }
            else if (press.Window is { } window && drop.Window is { } anchor)
            {
                shell.MoveTask(_scene.TaskWindows(), window, anchor, drop.After);
            }
            return;
        }

        // The dock may finish sliding during a click. Evaluate the release
        // against the row that was under the pointer at the start of the press.
        var releasePoint = (point.X, point.Y + layout.Bounds.Y - press.LayoutY);
        if (DockPress.At(layout, releasePoint) is not { } released ||
            released.DesktopId != press.DesktopId || released.Window != press.Window)
        {
            return;
        }
        if (shell.Dashboard.IsOpen)
        {
            CloseDashboard(shell);
        }

        if (released.Window is { IsMapped: true, Gone: false } target && target.Scene == _scene)
        {
            // A minimized window comes back before it takes keyboard focus.
            _scene.RaiseAndFocus(target, _seat, _pressedKeys);
        }
        else if (released.DesktopId is { } id && shell.Pinned.FirstOrDefault(pin => pin.DesktopId == id) is { } launcher)
        {
            if (launcher.IsKeyboard)
            {
                if (!shell.Switcher.IsOpen)
                {
                    ToggleKeyboard(shell);
                }
                return;
            }
            if (shell.Windows is not { } windows ||
                (shell.Spinner.IsSpinning(launcher) && (launcher.IsChatGpt || ChromeProfile.IsKnownChrome(launcher.Argv))))
            {
                return;
            }
            shell.Spinner.Start(launcher, launcher.Click(windows, [.. _pressedKeys],
                recovered: pid => shell.Spinner.Start(launcher, pid),
                recoveryFailed: () => shell.Notifications.Show(default, "ATOMIC",
                    "ChatGPT could not be reopened", "Its previous process is still running. Try again.", 6000),
                launchFailed: (title, body) => shell.Notifications.Show(default, "ATOMIC", $"{launcher.Name}: {title}", body, 8000)));
        }
    }

    private void UpdatePins(Shell shell, string failure, Action<Shell?> edit)
    {
        var other = _scene.OtherDesktop;
        try
        {
            edit(other?.Shell);
            other?.MarkDirty();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
        {
            shell.Notifications.Show(default, "ATOMIC", failure, error.Message, 6000);
        }
    }

    private bool AltDown => _pressedKeys.Contains(InputConstants.KeyLeftAlt) || _pressedKeys.Contains(InputConstants.KeyRightAlt);

    private bool CtrlDown => _pressedKeys.Contains(InputConstants.KeyLeftCtrl) || _pressedKeys.Contains(InputConstants.KeyRightCtrl);

    private bool SuperDown => _pressedKeys.Contains(InputConstants.KeyLeftMeta) || _pressedKeys.Contains(InputConstants.KeyRightMeta);

    private bool ShiftDown => _pressedKeys.Contains(InputConstants.KeyLeftShift) || _pressedKeys.Contains(InputConstants.KeyRightShift);


    private (int Depressed, int Locked) ModifierMasks()
    {
        var depressed = 0;
        if (ShiftDown)
        {
            depressed |= 1 << 0;
        }

        if (_pressedKeys.Contains(InputConstants.KeyLeftCtrl) || _pressedKeys.Contains(InputConstants.KeyRightCtrl))
        {
            depressed |= 1 << 2;
        }

        if (AltDown)
        {
            depressed |= 1 << 3;
        }

        if (SuperDown)
        {
            depressed |= 1 << 6;
        }

        // No caps-lock bit: the keymap maps the key to nothing (caps:none),
        // so no client ever computes Lock from it. Num Lock stays.
        var locked = 0;
        if (_numLocked)
        {
            locked |= 1 << 4;
        }

        return (depressed, locked);
    }

    /// <summary>Sends wl_keyboard.modifiers when the mask changed.</summary>
    private void SendModifiers(SurfaceHandler? target)
    {
        var (depressed, locked) = ModifierMasks();
        if (depressed == _lastDepressed && locked == _lastLocked)
        {
            return;
        }

        _lastDepressed = depressed;
        _lastLocked = locked;
        UpdateKeyboardModifiers(depressed);
        _seat.Drag.SetModifiers(ShiftDown, CtrlDown);
        _seat.SendModifiers(target, depressed, locked);
    }

    private bool ScrollTaskbarVolume(int notches)
    {
        if (notches == 0 || _scene.DashboardDialogProcess != 0 || _heldButtons.Count != 0 ||
            _scene.TopmostPopupGrab is not null || _shell is not
                { DockOnScreen: true, ConfirmDialog.IsOpen: false, Screenshot.IsSelecting: false, DockMenu: null } shell)
        {
            return false;
        }

        var (width, height) = _scene.OutputSize;
        var layout = shell.LastBarLayout ?? shell.ComputeBarLayout(width, height, _scene.TaskWindows());
        if (!layout.Volume.Contains(_cursorX, _cursorY)) return false;

        var key = notches > 0 ? InputConstants.KeyVolumeUp : InputConstants.KeyVolumeDown;
        var steps = Math.Abs(Math.Clamp(notches, -16, 16));
        for (var step = 0; step < steps; step++)
        {
            shell.OutputAudio.HandleVolumeKey(key, InputConstants.KeyRepeated);
        }
        return true;
    }

    private void SendAxis(int axis, int value, uint time)
    {
        if (_shell?.ConfirmDialog.IsOpen == true)
        {
            return;
        }

        if (_shell?.AudioDeviceMenu(_scene.OutputSize.Width, _scene.OutputSize.Height)?.Bounds.Contains(_cursorX, _cursorY) == true)
            return;

        var dialogProcess = _scene.DashboardDialogProcess;
        if (dialogProcess == 0 && _shell is { Dashboard.IsOpen: true, Screenshot.IsSelecting: false } shell)
        {
            var layout = CurrentDashboardLayout();
            if (axis == 0 && shell.Dashboard.Scroll(layout, _cursorX, _cursorY, value))
            {
                _scene.MarkDirty(layout.Applications.ToDamage(_scene.Scale));
            }
            else if (axis == 0 && shell.Dashboard.ScrollSettings(layout, shell.Settings, _cursorX, _cursorY, value) is { H: > 0 } viewport)
            {
                _scene.MarkDirty(viewport.ToDamage(_scene.Scale));
            }
            return;
        }

        if (_shell?.Screenshot.IsSelecting != true && _seat.PointerFocus is { } target &&
            (dialogProcess == 0 ? !PointerOverShell() : Scene.IsDashboardDialog(target, dialogProcess)))
        {
            _seat.SendAxis(target, axis, value, time);
            _seat.SendPointerFrame(target);
        }
    }

    /// <summary>
    /// Two-finger scroll: mean finger travel becomes axis deltas at the same
    /// rate the pointer moves. Signs follow the wheel mapping (fingers down
    /// or right scroll down or right), and the pointer stays exactly put.
    /// </summary>
    private void SendTouchpadScroll(int dx, int dy, uint time)
    {
        _scene.TouchscreenCursorHidden = false;
        if (SessionLocked || _greeterKey is not null || _shell?.Screenshot.IsSelecting == true)
        {
            return;
        }

        FocusScrollTarget();

        if (dy != 0)
        {
            SendAxis(axis: 0, ScaleScrollY(dy), time);
        }

        if (dx != 0)
        {
            SendAxis(axis: 1, ScaleScrollX(dx), time);
        }
    }

    private void FocusScrollTarget()
    {
        // As with pointer motion, use the current target, including any pointer capture.
        var dialogProcess = _scene.DashboardDialogProcess;
        var capture = dialogProcess == 0 ? _seat.CapturedPointer(_scene) : null;
        var target = capture ?? PointerWindow(dialogProcess, out _);
        _seat.SetPointerFocus(target, LocalX(target), LocalY(target));
    }

    private int LocalX(SurfaceHandler? target) => target is null ? 0 : target.LocalX(_cursorX);

    private int LocalY(SurfaceHandler? target) => target is null ? 0 : target.LocalY(_cursorY);
}
