using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor;

internal sealed partial class SeatState
{
    private (XdgToplevelHandler Window, int Button)? _dialogDrag;

    internal (int X, int Y)? TryGrabDialogDrag(XdgToplevelHandler window, ClientSession session, uint serial,
        (int X, int Y) cursor)
    {
        lock (_gate)
        {
            if (_dialogDrag is not null || _dragButton is not null || window.Surface.Session != session)
                return null;

            foreach (var (button, press) in _pointerPresses)
            {
                if (!ReferenceEquals(_pointerFocus, press.Target) ||
                    !ReferenceEquals(press.Target.MainSurface, window.Surface) || !press.Serials.Contains(serial))
                    continue;

                GrabDialogPointer(window, button);
                return press.Position ?? cursor;
            }
            return null;
        }
    }

    internal bool TryGrabTitleBarDrag(XdgToplevelHandler window, int button)
    {
        lock (_gate)
        {
            if (_dialogDrag is not null || _dragButton is not null)
                return false;
            GrabDialogPointer(window, button);
            return true;
        }
    }

    private void GrabDialogPointer(XdgToplevelHandler window, int button)
    {
        _dialogDrag = (window, button);
        var previous = _pointerFocus;
        SetPointerFocus(null, 0, 0);
        if (previous is not null)
            SendPointerFrame(previous);
    }

    internal bool RouteDialogDragMotion(Scene scene, (int X, int Y) cursor)
    {
        XdgToplevelHandler? window;
        lock (_gate)
        {
            window = _dialogDrag?.Window;
        }
        window?.UpdateDialogDrag(scene, cursor);
        return window is not null;
    }

    internal bool RouteDialogDragButton(int button, bool pressed)
    {
        lock (_gate)
        {
            if (_dialogDrag is null)
                return false;
            if (pressed)
                return true;
            _pointerPresses.Remove(button);
        }
        EndDialogDrag(button);
        return true;
    }

    internal int? EndDialogDrag(int? button = null)
    {
        (XdgToplevelHandler Window, int Button) drag;
        lock (_gate)
        {
            if (_dialogDrag is not { } current || (button is not null && button != current.Button))
                return null;

            drag = current;
            _dialogDrag = null;
            _pointerPresses.Remove(drag.Button);
        }
        // Input and a client's commits share the scene lock. Never acquire it
        // while holding the seat lock.
        drag.Window.FinishDialogDrag();
        return drag.Button;
    }
}
