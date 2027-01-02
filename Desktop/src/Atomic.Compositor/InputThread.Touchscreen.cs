using Atomic.Desktop.Input;

namespace Atomic.Desktop.Compositor;

internal sealed partial class InputThread
{
    private const long TouchLongPressUsec = 500_000;
    private const int TouchDragSlop = 10; // logical pixels, independent of output scale

    private sealed class TouchGesture(DeviceEntry device, TouchscreenPointer.Frame origin, InputEvent start)
    {
        public DeviceEntry Device { get; } = device;
        public TouchscreenPointer.Frame Origin { get; } = origin;
        public InputEvent Start { get; } = start;
        public bool Native { get; init; }
        public bool Dragging { get; set; }
        public bool Multitouch { get; set; }
        public bool Scrolling { get; set; }
        public (double X, double Y)? ScrollPoint { get; set; }
    }

    // Like the simulated pointer, the gesture belongs to the seat, not to each screen.
    // The device readers serialise gesture state through _inputGate.
    private TouchGesture? _touchGesture;

    private void RouteTouchscreenFrame(DeviceEntry entry, TouchscreenPointer.Frame frame, InputEvent input)
    {
        if (_isGreeter || _activeRouter.SessionLocked)
        {
            _touchGesture = null;
            _activeRouter.MoveTouchscreenPointer(frame.X, frame.Y, input.TimeMs);
            if (frame.Pressed is { } pressed)
            {
                SendTouchButton(entry, InputConstants.ButtonLeft, pressed, input);
            }
            return;
        }

        if (frame.Pressed == true)
        {
            if (_touchGesture is not null || _deviceHolds.ContainsKey(InputConstants.ButtonLeft)
                || _deviceHolds.ContainsKey(InputConstants.ButtonRight))
            {
                return;
            }

            var native = _activeRouter.TryBeginNativeTouch(frame);
            if (!native)
                _activeRouter.MoveTouchscreenPointer(frame.X, frame.Y, input.TimeMs);
            _touchGesture = new TouchGesture(entry, frame, input) { Native = native };
        }

        if (_touchGesture is not { } touch || touch.Device != entry)
        {
            return;
        }

        var lifted = frame.Pressed == false;
        if (touch.Native)
        {
            _activeRouter.RouteNativeTouch(frame, input.TimeMs);
            if (lifted)
                _touchGesture = null;
            return;
        }

        if (!touch.Dragging && (touch.Multitouch || frame.MultipleContacts))
        {
            if (lifted)
            {
                _touchGesture = null;
                return;
            }

            RouteTouchscreenScroll(touch, frame, input.TimeMs);
            return;
        }

        if (!touch.Dragging)
        {
            var origin = touch.Origin;
            if (!_activeRouter.TouchscreenMovedPast(origin.X, origin.Y, frame.X, frame.Y, TouchDragSlop))
            {
                if (lifted)
                {
                    // A hold is only a right-click when it ends without a drag. Use
                    // the event timestamps, not when the compositor reads the frames.
                    _touchGesture = null;
                    var start = touch.Start;
                    var duration = (input.Sec - start.Sec) * 1_000_000L + input.Usec - start.Usec;
                    var button = duration >= TouchLongPressUsec ? InputConstants.ButtonRight : InputConstants.ButtonLeft;
                    _activeRouter.MoveTouchscreenPointer(origin.X, origin.Y, input.TimeMs);
                    SendTouchClick(entry, button, input);
                }
                return;
            }

            touch.Dragging = true;
            // Press at the original target, before sending the motion that starts the drag.
            _activeRouter.MoveTouchscreenPointer(origin.X, origin.Y, input.TimeMs);
            SendTouchButton(entry, InputConstants.ButtonLeft, pressed: true, input);
        }

        try
        {
            _activeRouter.MoveTouchscreenPointer(frame.X, frame.Y, input.TimeMs);
        }
        finally
        {
            if (lifted)
            {
                _touchGesture = null;
                SendTouchButton(entry, InputConstants.ButtonLeft, pressed: false, input);
            }
        }
    }

    private void RouteTouchscreenScroll(TouchGesture touch, TouchscreenPointer.Frame frame, uint time)
    {
        if (!touch.Multitouch)
        {
            touch.Multitouch = true;
            touch.ScrollPoint = frame.Centre;
            return;
        }

        if (frame.ContactsChanged || frame.Centre is not { } to)
        {
            // Never resume with a different pair or turn the remaining finger into a click or drag.
            touch.ScrollPoint = null;
            return;
        }

        if (touch.ScrollPoint is not { } from)
        {
            return;
        }

        if (!touch.Scrolling)
        {
            if (!_activeRouter.TouchscreenMovedPast(from.X, from.Y, to.X, to.Y, TouchDragSlop))
            {
                return;
            }
            _activeRouter.MoveTouchscreenPointer(from.X, from.Y, time);
            touch.Scrolling = true;
        }

        touch.ScrollPoint = to;
        _activeRouter.ScrollTouchscreen(from, to, time);
    }

    private void SendTouchClick(DeviceEntry entry, ushort button, InputEvent input)
    {
        try
        {
            SendTouchButton(entry, button, pressed: true, input);
        }
        finally
        {
            SendTouchButton(entry, button, pressed: false, input);
        }
    }

    private void SendTouchButton(DeviceEntry entry, ushort button, bool pressed, InputEvent input)
    {
        var value = pressed ? InputConstants.KeyPressed : InputConstants.KeyReleased;
        if (AcceptDeviceKey(entry, button, value))
        {
            ProcessEvent(input with { Type = InputConstants.EventKey, Code = button, Value = value }, fromTouchscreen: true);
        }
    }
}
