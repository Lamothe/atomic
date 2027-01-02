namespace Atomic.Desktop.Compositor;

internal sealed partial class InputRouter
{
    internal bool TryBeginNativeTouch(TouchscreenPointer.Frame frame)
    {
        lock (_gate)
        {
            if (!_desktopActive || Suspended || SessionLocked || _greeterKey is not null ||
                _shell?.Screenshot.IsSelecting == true || _shell?.ConfirmDialog.IsOpen == true ||
                _shell?.DockMenu is not null || _shell?.TaskbarPress is not null)
                return false;

            var first = frame.Contacts.Count > 0 ? frame.Contacts[0] : new(0, 0, frame.X, frame.Y);
            var (width, height) = _scene.OutputSize;
            var x = (int)Math.Round(TouchCoordinate(first.X, width));
            var y = (int)Math.Round(TouchCoordinate(first.Y, height));
            var dialogProcess = _scene.DashboardDialogProcess;
            if (PointerOverShellAt(x, y) && dialogProcess == 0)
                return false;

            // XWayland and clients which have not bound wl_touch retain the legacy pointer path.
            if (_scene.HitTest(x, y, out _, dialogProcess) is not { IsXWayland: false } target || !_seat.BeginTouch(target))
                return false;

            _scene.Raise(target);
            if (TryGetPressFocusTarget(target, out var focus))
                _seat.SetKeyboardFocus(focus is null ? null : _scene.FrontmostDialog(focus) ?? focus, _pressedKeys);
            return true;
        }
    }

    internal void RouteNativeTouch(TouchscreenPointer.Frame frame, uint time)
    {
        lock (_gate)
        {
            if (!_desktopActive || Suspended || SessionLocked)
            {
                _seat.CancelTouch();
                return;
            }
            if (_screenPower?.MarkActivity() == ScreenPowerAction.Unblank)
                _scene.MarkDirty();
            HideCursorForTouchscreen();
            var (width, height) = _scene.OutputSize;
            var points = frame.Contacts.Select(point => new SeatState.TouchPoint(
                point.Slot, point.TrackingId, TouchCoordinate(point.X, width), TouchCoordinate(point.Y, height))).ToArray();
            _seat.SendTouchFrame(points, time, frame.Pressed == false);
        }
    }

    internal void CancelNativeTouch() => _seat.CancelTouch();

    private static double TouchCoordinate(double normalised, int extent) => normalised * Math.Max(0, extent - 1);
}
