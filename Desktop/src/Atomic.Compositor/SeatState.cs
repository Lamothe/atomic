using System.Net.Sockets;
using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor;

/// <summary>
/// The seat: device capabilities, the wl_seat/wl_keyboard/wl_pointer objects
/// across all clients, and keyboard/pointer focus. All sends happen under the
/// seat gate — serialised against focus teardown, object release and surface
/// death, so no event ever names an object after its delete_id. One dead
/// client's socket error never stops delivery to the rest.
/// </summary>
internal sealed partial class SeatState
{
    private readonly object _gate = new();
    private readonly List<(ClientSession Session, ServerObject Object)> _keyboards = new();
    private readonly List<(ClientSession Session, ServerObject Object)> _pointers = new();
    private readonly List<(ClientSession Session, ServerObject Object)> _seats = new();
    private readonly HashSet<int> _heldKeys = new();
    private SurfaceHandler? _keyboardFocus;
    private SurfaceHandler? _pointerFocus;
    private SurfaceHandler? _cursorSurface;
    private (int X, int Y) _cursorHotspot;
    private bool _cursorHidden;

    /// <summary>Which client's cursor state _cursorSurface/_cursorHidden are.</summary>
    private ClientSession? _cursorOwner;

    /// <summary>The latest wl_pointer.enter serial sent on each pointer.</summary>
    private readonly Dictionary<ServerObject, uint> _pointerEnterSerials = new();
    private readonly Dictionary<ClientSession, HashSet<uint>> _inputSerials = new();
    private readonly Dictionary<int, (SurfaceHandler Target, HashSet<uint> Serials, (int X, int Y)? Position)> _pointerPresses = [];
    private int? _dragButton;
    private int _depressed;
    private int _locked;
    private int _pointerX;
    private int _pointerY;

    /// <summary>Set by the input thread before clients can bind (hot-plug).</summary>
    internal volatile bool HasKeyboardDevice;
    internal bool HasOnScreenKeyboard { get; init; }
    internal bool HasKeyboard => HasKeyboardDevice || HasOnScreenKeyboard;

    /// <summary>Set by the input thread before clients can bind (hot-plug).</summary>
    internal volatile bool HasPointerDevice;
    internal volatile bool HasTouchDevice;

    /// <summary>wl_seat.capabilities: pointer=1, keyboard=2, touch=4.</summary>
    internal uint Capabilities => (HasPointerDevice ? 1u : 0u) | (HasKeyboard ? 2u : 0u) | (HasTouchDevice ? 4u : 0u);

    /// <summary>
    /// Registers a bound wl_seat and runs its bind announce (name, then
    /// capabilities) under the seat gate, so a hot-plug broadcast can neither
    /// interleave nor miss this seat.
    /// </summary>
    internal void RegisterSeat(ClientSession session, ServerObject seat, Action announce)
    {
        lock (_gate)
        {
            _seats.Add((session, seat));
            announce();
        }
    }

    /// <summary>Unregisters a bound wl_seat (its object or session is going away).</summary>
    internal void UnregisterSeat(ServerObject seat)
    {
        lock (_gate)
        {
            _seats.RemoveAll(entry => entry.Object == seat);
        }
    }

    /// <summary>
    /// Re-sends wl_seat.capabilities to every bound seat: hot-plug devices
    /// change what the seat offers (wayland.xml: "capabilities... can change
    /// over time"). Runs under the seat gate with one capability word per
    /// broadcast (no half-updated sends); dead sessions are dropped as they
    /// fail.
    /// </summary>
    internal void NotifyCapabilitiesChanged()
    {
        lock (_gate)
        {
            var capabilities = Capabilities;
            for (var i = _seats.Count - 1; i >= 0; i--)
            {
                var (session, seat) = _seats[i];
                try
                {
                    session.SendEvent(seat, "capabilities", WireArgument.UInt32(capabilities));
                }
                catch (Exception exception) when (exception is SocketException or ObjectDisposedException or IOException)
                {
                    _seats.RemoveAt(i);
                }
            }
        }
    }

    internal Clipboard Clipboard { get; } = new();

    /// <summary>The X-style primary selection (middle-click paste), independent of <see cref="Clipboard"/>.</summary>
    internal Clipboard PrimarySelection { get; } = new("zwp_primary_selection_offer_v1", notifyPreviousOfNull: true);

    internal DragAndDrop Drag { get; } = new();

    internal SurfaceHandler? KeyboardFocus
    {
        get
        {
            lock (_gate)
            {
                return _keyboardFocus;
            }
        }
    }

    /// <summary>The keys held right now, for handing focus on without losing them.</summary>
    internal IReadOnlyList<int> HeldKeys
    {
        get
        {
            lock (_gate)
            {
                return [.. _heldKeys];
            }
        }
    }

    /// <summary>
    /// Whether the keyboard focus is this window or one of its popups. Used
    /// to decide if hiding a window actually takes the keyboard away.
    /// </summary>
    internal bool KeyboardFocusIsWithin(SurfaceHandler surface)
    {
        lock (_gate)
        {
            return _keyboardFocus is { } focus && ReferenceEquals(RootWindow(focus), surface);
        }
    }

    internal SurfaceHandler? PointerFocus
    {
        get
        {
            lock (_gate)
            {
                return _pointerFocus;
            }
        }
    }

    /// <summary>What to draw at the pointer: built-in arrow, client surface, or nothing.</summary>
    internal readonly record struct CursorImage(SurfaceHandler? Surface, int HotspotX, int HotspotY, bool Hidden);

    /// <summary>
    /// The pointer image right now. The client's cursor applies only while
    /// one of its own surfaces holds the pointer focus (spec: "the cursor
    /// actually changes only if the pointer focus for this device is one of
    /// the requesting client's surfaces"); elsewhere the built-in arrow.
    /// </summary>
    internal CursorImage CurrentCursor()
    {
        lock (_gate)
        {
            if (_activeConstraint is { Locked: true })
            {
                return new CursorImage(null, 0, 0, true);
            }
            if (_cursorOwner is null || !ReferenceEquals(_pointerFocus?.Session, _cursorOwner))
            {
                return new CursorImage(null, 0, 0, false);
            }

            return new CursorImage(_cursorSurface, _cursorHotspot.X, _cursorHotspot.Y, _cursorHidden);
        }
    }

    /// <summary>
    /// Applies wl_pointer.set_cursor, or ignores it: the serial must match
    /// the latest wl_pointer.enter (spec: "otherwise the request will be
    /// ignored"), and the cursor changes only when this device's pointer
    /// focus is one of the requesting client's surfaces, or the surface is
    /// the current pointer surface (a hotspot update). A null surface hides
    /// the pointer image. The enter serial is matched per pointer device;
    /// the spec words it per client, and GTK/Qt bind one pointer per seat.
    /// </summary>
    internal bool TrySetCursor(ClientSession session, ServerObject pointer, uint serial, SurfaceHandler? surface, int hotspotX, int hotspotY)
    {
        var applied = false;
        string log;
        lock (_gate)
        {
            if (!_pointerEnterSerials.TryGetValue(pointer, out var enterSerial) || enterSerial != serial)
            {
                log = $"atomic: set_cursor ignored (serial {serial} != enter {enterSerial})";
            }
            else
            {
                var hasFocus = _pointerFocus is { Gone: false } focus && focus.Session == session;
                var isCurrent = surface is not null && ReferenceEquals(surface, _cursorSurface);
                if (!hasFocus && !isCurrent)
                {
                    log = "atomic: set_cursor ignored (no pointer focus for the requesting client)";
                }
                else if (ReferenceEquals(_cursorOwner, session)
                    && ReferenceEquals(_cursorSurface, surface)
                    && (surface is null || _cursorHotspot == (hotspotX, hotspotY)))
                {
                    // Browsers can reassert the same cursor on every motion.
                    // There is no visual change unless the surface commits.
                    return true;
                }
                else
                {
                    _cursorOwner = session;
                    _cursorSurface = surface;
                    _cursorHotspot = (hotspotX, hotspotY);
                    _cursorHidden = surface is null;
                    log = $"atomic: set_cursor ok (surface {(surface is null ? "hidden" : surface.Id.ToString())} hotspot {hotspotX},{hotspotY})";
                    applied = true;
                }
            }
        }

        // Outside the seat gate: stderr must never stall input or rendering.
        Console.Error.WriteLine(log);
        if (applied)
        {
            Dirty?.Invoke();
        }
        return applied;
    }

    /// <summary>
    /// Wired by the scene: a cursor image change must re-composite (fired
    /// outside the seat gate — the scene gate nests under it elsewhere).
    /// </summary>
    internal Action? Dirty;

    /// <summary>Clears the cursor surface when it dies with its client.</summary>
    internal void ClearCursorIf(SurfaceHandler surface)
    {
        bool cleared;
        lock (_gate)
        {
            cleared = ReferenceEquals(_cursorSurface, surface);
            if (cleared)
            {
                ResetCursor();
            }
        }

        if (cleared)
        {
            Dirty?.Invoke();
        }
    }

    /// <summary>Back to the built-in arrow: the client cursor is gone or out of scope.</summary>
    private void ResetCursor()
    {
        _cursorSurface = null;
        _cursorHotspot = (0, 0);
        _cursorHidden = false;
        _cursorOwner = null;
    }

    /// <summary>
    /// Registers a keyboard. The handler has already sent keymap/repeat_info;
    /// if this session owns the keyboard focus, the new keyboard gets
    /// enter (+ the mandatory trailing modifiers) immediately.
    /// </summary>
    internal void RegisterKeyboard(ClientSession session, ServerObject keyboard)
    {
        lock (_gate)
        {
            _keyboards.Add((session, keyboard));
            if (_keyboardFocus is { Gone: false } focus && focus.Session == session)
            {
                SendEnter(session, keyboard, focus);
                SendModifiersOn(session, keyboard);
            }
        }
    }

    internal void UnregisterKeyboard(ClientSession session, ServerObject keyboard)
    {
        lock (_gate)
        {
            _keyboards.RemoveAll(entry => entry.Session == session && entry.Object == keyboard);
        }
    }

    /// <summary>
    /// Registers a pointer. If this session owns the pointer focus, the new
    /// pointer gets enter at the current cursor position immediately.
    /// </summary>
    internal void RegisterPointer(ClientSession session, ServerObject pointer)
    {
        lock (_gate)
        {
            _pointers.Add((session, pointer));
            if (_pointerFocus is { Gone: false } focus && focus.Session == session)
            {
                SendEnterOn(session, pointer, focus);
            }
        }
    }

    internal void UnregisterPointer(ClientSession session, ServerObject pointer)
    {
        bool changed;
        lock (_gate)
        {
            _pointers.RemoveAll(entry => entry.Session == session && entry.Object == pointer);
            _pointerEnterSerials.Remove(pointer);
            _relativePointers.RemoveAll(entry => entry.Pointer == pointer);
            foreach (var constraint in _constraints)
            {
                if (constraint.Pointer == pointer)
                {
                    constraint.Finished = true;
                }
            }
            changed = UpdateConstraint();
        }
        if (changed)
        {
            Dirty?.Invoke();
        }
    }

    /// <summary>
    /// Moves keyboard focus: enter carries the keys already held and is
    /// always followed by a modifiers event (the protocol requires it), and
    /// the matching xdg_toplevel activation configure rounds follow.
    /// </summary>
    internal void SetKeyboardFocus(SurfaceHandler? focus, IEnumerable<int> heldKeys)
    {
        bool constraintChanged;
        lock (_gate)
        {
            if (focus is not null && !focus.IsInputVisible)
            {
                focus = null;
            }
            focus = focus?.MainSurface;
            _heldKeys.Clear();
            _heldKeys.UnionWith(heldKeys);

            if (focus is { Gone: true })
            {
                focus = null;
            }

            var previous = _keyboardFocus;
            if (ReferenceEquals(previous, focus))
            {
                return;
            }

            _keyboardFocus = focus;

            // Focus moving between a window and its own popup (a menu) keeps
            // the window activated: deactivating it makes the client close the
            // menu before the click's release arrives.
            var sameWindow = previous is not null && focus is not null
                && ReferenceEquals(RootWindow(previous), RootWindow(focus));

            if (previous is not null)
            {
                foreach (var (session, keyboard) in Of(_keyboards, previous))
                {
                    TrySend(session, keyboard, "leave", WireArgument.UInt32(session.NextSerial()), WireArgument.Object(previous.Id));
                }

                if (!sameWindow)
                {
                    ClearActivation();
                    RootWindow(previous).XdgRole?.SetActivated(false);
                }
            }

            Clipboard.Focus(focus?.Session);
            PrimarySelection.Focus(focus?.Session);
            if (focus is not null)
            {
                foreach (var (session, keyboard) in Of(_keyboards, focus))
                {
                    SendEnter(session, keyboard, focus);
                    SendModifiersOn(session, keyboard);
                }

                focus.XdgRole?.SetActivated(true);
            }
            constraintChanged = UpdateConstraint();
        }
        if (constraintChanged)
        {
            Dirty?.Invoke();
        }
    }

    /// <summary>Moves pointer focus: leave/enter with surface-local coordinates.</summary>
    internal void SetPointerFocus(SurfaceHandler? focus, int surfaceX, int surfaceY)
    {
        bool constraintChanged;
        lock (_gate)
        {
            _pointerX = surfaceX;
            _pointerY = surfaceY;

            if (focus is not null && !focus.IsInputVisible)
            {
                focus = null;
            }

            var previous = _pointerFocus;
            constraintChanged = false;
            if (!ReferenceEquals(previous, focus))
            {
                _pointerFocus = null;
                constraintChanged = UpdateConstraint();
                _pointerFocus = focus;

                // The client cursor applies only to its own focused surfaces.
                if (_cursorOwner is not null && !ReferenceEquals(focus?.Session, _cursorOwner))
                {
                    ResetCursor();
                }

                if (previous is not null)
                {
                    foreach (var (session, pointer) in Of(_pointers, previous))
                    {
                        TrySend(session, pointer, "leave", WireArgument.UInt32(session.NextSerial()), WireArgument.Object(previous.Id));
                    }
                }

                if (focus is not null)
                {
                    foreach (var (session, pointer) in Of(_pointers, focus))
                    {
                        SendEnterOn(session, pointer, focus);
                    }
                }
            }
            constraintChanged |= UpdateConstraint();
        }
        if (constraintChanged)
        {
            Dirty?.Invoke();
        }
    }

    /// <summary>Sends wl_keyboard.key and keeps the held-key snapshot fresh.</summary>
    internal void SendKey(SurfaceHandler target, int code, bool pressed, uint time)
    {
        lock (_gate)
        {
            if (pressed)
            {
                _heldKeys.Add(code);
            }
            else
            {
                _heldKeys.Remove(code);
            }

            SendKeyEvent(target, code, pressed, time);
        }
    }

    /// <summary>Types a complete on-screen keystroke without changing physical key state or focus.</summary>
    internal void TapKey(SurfaceHandler target, ushort code, int extraModifiers, uint time)
    {
        lock (_gate)
        {
            if (_keyboardFocus != target || !target.IsInputVisible || _heldKeys.Contains(code))
            {
                return;
            }

            var depressed = _depressed | extraModifiers;
            if (depressed != _depressed)
            {
                foreach (var (session, keyboard) in Of(_keyboards, target))
                {
                    SendModifiersOn(session, keyboard, depressed);
                }
            }
            SendKeyEvent(target, code, pressed: true, time);
            SendKeyEvent(target, code, pressed: false, time);
            if (depressed != _depressed)
            {
                foreach (var (session, keyboard) in Of(_keyboards, target))
                {
                    SendModifiersOn(session, keyboard);
                }
            }
        }
    }

    private void SendKeyEvent(SurfaceHandler target, int code, bool pressed, uint time)
    {
        foreach (var (session, keyboard) in Of(_keyboards, target))
        {
            var serial = session.NextSerial();
            RememberInputSerial(session, serial);
            RememberActivationInput(session, target, serial);
            TrySend(session, keyboard, "key", WireArgument.UInt32(serial), WireArgument.UInt32(time),
                WireArgument.UInt32((uint)code), WireArgument.UInt32(pressed ? 1u : 0u));
        }
    }

    /// <summary>
    /// Releases every held key at the keyboard focus and zeroes the
    /// modifier mask — the VT-switch reset. The releases that would have
    /// balanced these presses happen while the devices belong to another
    /// session and are gone; without this, clients and the router would
    /// both believe keys are still down after the switch back.
    /// </summary>
    internal void ReleaseAllHeld()
    {
        lock (_gate)
        {
            if (_keyboardFocus is { Gone: false } focus)
            {
                foreach (var code in _heldKeys)
                {
                    foreach (var (session, keyboard) in Of(_keyboards, focus))
                    {
                        TrySend(
                            session,
                            keyboard,
                            "key",
                            WireArgument.UInt32(session.NextSerial()),
                            WireArgument.UInt32(0),
                            WireArgument.UInt32((uint)code),
                            WireArgument.UInt32(0));
                    }
                }
            }

            _heldKeys.Clear();
            _depressed = 0;
            _locked = 0;
        }
    }

    /// <summary>Refreshes a client's keyboard state without replaying a lost key as a tap.</summary>
    internal void ResyncKeyboard(IReadOnlyCollection<int> heldKeys, int depressed, int locked)
    {
        lock (_gate)
        {
            _heldKeys.Clear();
            _heldKeys.UnionWith(heldKeys);
            _depressed = depressed;
            _locked = locked;
            if (_keyboardFocus is { Gone: false } focus)
            {
                foreach (var (session, keyboard) in Of(_keyboards, focus))
                {
                    TrySend(session, keyboard, "leave", WireArgument.UInt32(session.NextSerial()), WireArgument.Object(focus.Id));
                    SendEnter(session, keyboard, focus);
                    SendModifiersOn(session, keyboard);
                }
            }
        }
    }

    /// <summary>
    /// Sends wl_keyboard.modifiers to the focus surface's keyboards. The
    /// mask is tracked even unfocused (so a click while Shift is held sends
    /// the right state after enter).
    /// </summary>
    internal void SendModifiers(SurfaceHandler? target, int depressed, int locked)
    {
        lock (_gate)
        {
            _depressed = depressed;
            _locked = locked;
            if (target is not null)
            {
                foreach (var (session, keyboard) in Of(_keyboards, target))
                {
                    SendModifiersOn(session, keyboard);
                }
            }
        }
    }

    /// <summary>Sends wl_pointer.motion to the focus surface's pointers.</summary>
    internal void SendMotion(SurfaceHandler target, int surfaceX, int surfaceY, uint time, double dx, double dy)
    {
        lock (_gate)
        {
            SendRelativeMotionLocked(target, dx, dy);
            if (_activeConstraint is { Locked: true })
            {
                return;
            }
            foreach (var (session, pointer) in Of(_pointers, target))
            {
                TrySend(
                    session,
                    pointer,
                    "motion",
                    WireArgument.UInt32(time),
                    WireArgument.FixedPoint(Protocol.Fixed.FromRaw(surfaceX << 8)),
                    WireArgument.FixedPoint(Protocol.Fixed.FromRaw(surfaceY << 8)));
            }
        }
    }

    /// <summary>Sends wl_pointer.button to the focus surface's pointers.</summary>
    internal void SendButton(SurfaceHandler target, int button, bool pressed, uint time, (int X, int Y)? position = null)
    {
        lock (_gate)
        {
            if (pressed)
            {
                _pointerPresses[button] = (target, [], position);
            }
            else
            {
                _pointerPresses.Remove(button);
            }

            foreach (var (session, pointer) in Of(_pointers, target))
            {
                var serial = session.NextSerial();
                RememberActivationInput(session, target, serial);
                if (pressed)
                {
                    RememberInputSerial(session, serial);
                    _pointerPresses[button].Serials.Add(serial);
                }

                TrySend(
                    session,
                    pointer,
                    "button",
                    WireArgument.UInt32(serial),
                    WireArgument.UInt32(time),
                    WireArgument.UInt32((uint)button),
                    WireArgument.UInt32(pressed ? 1u : 0u));
            }
        }
    }

    internal void TryStartDrag(ClientSession session, ServerObject device, SurfaceHandler origin,
        ClipboardSource? source, SurfaceHandler? icon, uint serial)
    {
        lock (_gate)
        {
            if (_dragButton is not null || _dialogDrag is not null || origin.Session != session || !origin.IsInputVisible)
            {
                return;
            }

            var press = _pointerPresses.FirstOrDefault(entry =>
                entry.Value.Target == origin && entry.Value.Serials.Contains(serial));
            if (press.Value.Target is null)
            {
                return;
            }

            if (source is { Used: true })
            {
                throw new ProtocolErrorException(device.Id, 1, "data source already used");
            }
            if (icon is { HasAnyRole: true, IsDragIcon: false })
            {
                throw new ProtocolErrorException(device.Id, 0, "drag icon surface already has a role");
            }
            if (icon is not null)
            {
                icon.IsDragIcon = true;
                icon.IsCursorSurface = true;
            }

            if (!Drag.Start(session, origin, source, icon))
            {
                return;
            }

            _dragButton = press.Key;
            var x = _pointerX;
            var y = _pointerY;
            SetPointerFocus(null, 0, 0);
            SendPointerFrame(origin);
            Drag.Motion(origin, x, y, 0);
        }

        if (icon is not null)
        {
            origin.Scene.MarkDirty();
        }
    }

    internal bool RouteDragMotion(SurfaceHandler? target, int x, int y, uint time)
    {
        lock (_gate)
        {
            if (_dragButton is null)
            {
                return false;
            }

            Drag.Motion(target, x, y, time);
            return true;
        }
    }

    internal bool RouteDragButton(int button, bool pressed, SurfaceHandler? target, int x, int y)
    {
        lock (_gate)
        {
            if (!pressed)
            {
                _pointerPresses.Remove(button);
            }
            if (_dragButton is null)
            {
                return false;
            }
            if (!pressed && button == _dragButton)
            {
                Drag.Drop(target, x, y);
                _dragButton = null;
                SetPointerFocus(target, x, y);
                if (target is not null)
                {
                    SendPointerFrame(target);
                }
            }

            return true;
        }
    }

    internal bool CancelDragForButton(int button)
    {
        lock (_gate)
        {
            _pointerPresses.Remove(button);
            if (_dragButton != button)
            {
                return false;
            }

            _dragButton = null;
            Drag.Cancel();
            return true;
        }
    }

    internal int? ResetPointerDrag()
    {
        lock (_gate)
        {
            var button = _dragButton;
            _dragButton = null;
            _pointerPresses.Clear();
            Drag.Cancel();
            return button;
        }
    }

    /// <summary>Whether a recent input serial belongs to this client.</summary>
    internal bool IsValidInputSerial(ClientSession session, uint serial)
    {
        lock (_gate)
        {
            return _inputSerials.TryGetValue(session, out var serials) && serials.Contains(serial);
        }
    }

    private void RememberInputSerial(ClientSession session, uint serial)
    {
        if (!_inputSerials.TryGetValue(session, out var serials))
        {
            serials = [];
            _inputSerials.Add(session, serials);
        }

        serials.Add(serial);
        while (serials.Count > 64)
        {
            serials.Remove(serials.Min());
        }
    }

    /// <summary>Sends wl_pointer.axis to the focus surface's pointers.</summary>
    internal void SendAxis(SurfaceHandler target, int axis, int value, uint time)
    {
        lock (_gate)
        {
            foreach (var (session, pointer) in Of(_pointers, target))
            {
                TrySend(
                    session,
                    pointer,
                    "axis",
                    WireArgument.UInt32(time),
                    WireArgument.UInt32((uint)axis),
                    WireArgument.FixedPoint(Protocol.Fixed.FromRaw(value << 8)));
            }
        }
    }

    /// <summary>Ends one pointer event batch (wl_pointer.frame, v5+).</summary>
    internal void SendPointerFrame(SurfaceHandler target)
    {
        lock (_gate)
        {
            foreach (var (session, pointer) in Of(_pointers, target))
            {
                if (pointer.Version >= 5)
                {
                    TrySend(session, pointer, "frame");
                }
            }
        }
    }

    /// <summary>
    /// A surface is going away or hiding. Clears it as keyboard/pointer
    /// focus, sending leave only while the surface id is still valid (unmap),
    /// never for destroyed surfaces or ended sessions.
    /// </summary>
    internal void OnSurfaceHidden(SurfaceHandler surface, bool canSendLeave)
    {
        bool cursorCleared;
        bool constraintChanged;
        lock (_gate)
        {
            Drag.SurfaceHidden(surface);
            if (IsWithin(_touchSequence?.Surface, surface))
                CancelTouch();
            // Keep cursor removal atomic with focus teardown, but never call
            // the scene's dirty callback while holding the seat gate.
            cursorCleared = ReferenceEquals(_cursorSurface, surface);
            if (cursorCleared)
            {
                ResetCursor();
            }
            var keyboardHadFocus = IsWithin(_keyboardFocus, surface);
            var pointerHadFocus = IsWithin(_pointerFocus, surface);
            var keyboardFocus = _keyboardFocus;
            var pointerFocus = _pointerFocus;
            if (keyboardHadFocus)
            {
                _keyboardFocus = null;
                ClearActivation();
                Clipboard.Focus(null);
                PrimarySelection.Focus(null);
            }

            if (pointerHadFocus)
            {
                _pointerFocus = null;
            }
            constraintChanged = UpdateConstraint();

            if (canSendLeave && keyboardHadFocus && keyboardFocus is not null)
            {
                foreach (var (session, keyboard) in Of(_keyboards, keyboardFocus))
                {
                    TrySend(session, keyboard, "leave", WireArgument.UInt32(session.NextSerial()), WireArgument.Object(keyboardFocus.Id));
                }

                keyboardFocus.XdgRole?.SetActivated(false);
            }

            if (canSendLeave && pointerHadFocus && pointerFocus is not null)
            {
                foreach (var (session, pointer) in Of(_pointers, pointerFocus))
                {
                    TrySend(session, pointer, "leave", WireArgument.UInt32(session.NextSerial()), WireArgument.Object(pointerFocus.Id));
                }
            }
        }
        if (cursorCleared || constraintChanged)
        {
            Dirty?.Invoke();
        }
    }

    private static bool IsWithin(SurfaceHandler? focus, SurfaceHandler ancestor)
    {
        for (var current = focus; current is not null; current = current.Subsurface?.Parent)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private static List<(ClientSession Session, ServerObject Object)> Of(
        List<(ClientSession Session, ServerObject Object)> source,
        SurfaceHandler target)
    {
        if (target.Session is not { } session)
        {
            return [];
        }

        return source.Where(entry => entry.Session == session).ToList();
    }

    private void SendEnter(ClientSession session, ServerObject keyboard, SurfaceHandler focus)
    {
        var keys = _heldKeys.SelectMany(code => BitConverter.GetBytes((uint)code)).ToArray();
        var serial = session.NextSerial();
        // Enter serials are legitimate triggers for set_selection (external
        // tools such as wl-copy have no fresher serial to offer).
        RememberInputSerial(session, serial);
        TrySend(
            session,
            keyboard,
            "enter",
            WireArgument.UInt32(serial),
            WireArgument.Object(focus.Id),
            WireArgument.Array(keys));
    }

    /// <summary>The toplevel surface a focus belongs to (the surface itself for a plain window).</summary>
    private static SurfaceHandler RootWindow(SurfaceHandler surface) =>
        surface.XdgRole?.RootToplevelSurface ?? surface;

    private void SendEnterOn(ClientSession session, ServerObject pointer, SurfaceHandler focus)
    {
        var serial = session.NextSerial();
        RememberInputSerial(session, serial);
        _pointerEnterSerials[pointer] = serial;
        TrySend(
            session,
            pointer,
            "enter",
            WireArgument.UInt32(serial),
            WireArgument.Object(focus.Id),
            WireArgument.FixedPoint(Protocol.Fixed.FromRaw(_pointerX << 8)),
            WireArgument.FixedPoint(Protocol.Fixed.FromRaw(_pointerY << 8)));
    }

    private void SendModifiersOn(ClientSession session, ServerObject keyboard, int? depressed = null)
    {
        // The modifiers event is mandatory after every enter; the mask is
        // taken from the seat's current state.
        TrySend(
            session,
            keyboard,
            "modifiers",
            WireArgument.UInt32(session.NextSerial()),
            WireArgument.UInt32((uint)(depressed ?? _depressed)),
            WireArgument.UInt32(0),
            WireArgument.UInt32((uint)_locked),
            WireArgument.UInt32(0));
    }

    /// <summary>One dead client's socket error must not poison the fan-out.</summary>
    private static void TrySend(ClientSession session, ServerObject target, string eventName, params WireArgument[] arguments)
    {
        try
        {
            session.SendEvent(target, eventName, arguments);
        }
        catch (SocketException)
        {
            // The peer vanished mid-send; its session teardown cleans up.
        }
        catch (IOException)
        {
            // Same: torn connection.
        }
    }
}
