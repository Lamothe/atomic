using Atomic.Desktop.Input;

namespace Atomic.Desktop.Compositor;

internal sealed partial class InputRouter
{
    private SurfaceHandler? _dashboardReturnFocus;

    internal void RevealEmptyDesktopAfterUnlock()
    {
        lock (_gate)
        {
            if (!_desktopActive || Suspended || SessionLocked) return;
            SynchroniseLock(false);
            if (_shell is { Dashboard.IsOpen: false } shell && _scene.TopmostVisible() is null)
                ToggleDashboard(shell);
        }
    }

    private DashboardLayout CurrentDashboardLayout()
    {
        var (width, height) = _scene.OutputSize;
        return _shell?.Dashboard.Layout(width, height) ?? DashboardLayout.Create(width, height);
    }

    private void ToggleDashboard(Shell shell, DashboardPage page = DashboardPage.Applications)
    {
        if (shell.Dashboard.IsOpen)
        {
            CloseDashboard(shell);
            return;
        }

        _scene.DismissPopupGrabs();
        shell.Switcher.Cancel();
        CloseKeyboard(shell);
        shell.DockMenu = null;
        shell.TaskbarPress = null;
        shell.OutputAudio.Close();
        shell.Settings.Close();
        shell.Settings.InDashboard = true;
        shell.Settings.Toggle();
        _dashboardReturnFocus = _seat.KeyboardFocus;
        shell.Dashboard.Open(page);
        var previous = _seat.PointerFocus;
        _seat.SetPointerFocus(null, 0, 0);
        if (previous is not null)
        {
            _seat.SendPointerFrame(previous);
        }
        _scene.MarkDirty();
    }

    private void CloseDashboard(Shell shell)
    {
        shell.Dashboard.Close();
        shell.Settings.Close();
        shell.Settings.InDashboard = false;
        if (_seat.KeyboardFocus is null &&
            _dashboardReturnFocus is { IsInputVisible: true } previousFocus && previousFocus.Scene == _scene)
        {
            _seat.SetKeyboardFocus(previousFocus, _pressedKeys);
        }
        _dashboardReturnFocus = null;
        shell.UpdateDockReveal(_cursorY, _scene.OutputSize.Height);
        var target = PointerOverShell() ? null : _scene.HitTest(_cursorX, _cursorY);
        _seat.SetPointerFocus(target, LocalX(target), LocalY(target));
        if (target is not null)
        {
            _seat.SendPointerFrame(target);
        }
        _scene.MarkDirty();
    }

    private void MoveOverDashboard(Shell shell, (int X, int Y) previous, (int X, int Y) current)
    {
        var dashboard = shell.Dashboard;
        var layout = CurrentDashboardLayout();
        dashboard.UpdateTitleHover(layout, current);
        var scale = _scene.Scale;
        var height = _scene.OutputSize.Height;
        var oldPower = dashboard.ShowsPower(layout) ? DashboardPower.Hit(layout, height, previous) : -1;
        var newPower = dashboard.ShowsPower(layout) ? DashboardPower.Hit(layout, height, current) : -1;
        if (oldPower != newPower)
        {
            if (oldPower >= 0) { _scene.MarkDirty(DashboardPower.Button(layout, height, oldPower).ToDamage(scale)); }
            if (newPower >= 0) { _scene.MarkDirty(DashboardPower.Button(layout, height, newPower).ToDamage(scale)); }
        }
        var oldTile = dashboard.HoverTile(layout, previous);
        var newTile = dashboard.HoverTile(layout, current);
        if (oldTile != newTile)
        {
            var changed = oldTile.ToDamage(scale).Union(newTile.ToDamage(scale));
            _scene.MarkDirty(changed);
        }
        if (dashboard.Searching && (!layout.Compact || dashboard.Page == DashboardPage.Applications))
        {
            var clear = layout.ClearSearchButton;
            if (clear.Contains(previous.X, previous.Y) != clear.Contains(current.X, current.Y))
            {
                _scene.MarkDirty(clear.ToDamage(scale));
            }
        }
        if (dashboard.HitMenu(previous) != dashboard.HitMenu(current))
        {
            _scene.MarkDirty(dashboard.MenuBounds.ToDamage(scale));
        }
        if (dashboard.CalendarHover(layout, previous) != dashboard.CalendarHover(layout, current))
        {
            _scene.MarkDirty(layout.Calendar.ToDamage(scale));
        }

        if (!layout.Compact || dashboard.Page == DashboardPage.Audio)
        {
            var panel = dashboard.AudioPanel(layout, shell.Settings);
            shell.Settings.PointerMoved(_cursorX, panel);
            var viewport = layout.Audio;
            if (viewport.Contains(previous.X, previous.Y) || viewport.Contains(current.X, current.Y) ||
                shell.Settings.IsDraggingSlider)
            {
                _scene.MarkDirty(viewport.ToDamage(scale));
            }
        }

        if ((!layout.Compact || dashboard.Page == DashboardPage.Display) &&
            (layout.Display.Contains(previous.X, previous.Y) || layout.Display.Contains(current.X, current.Y)))
        {
            _scene.MarkDirty(layout.Display.ToDamage(scale));
        }

        if (shell.DockMenu is { } menu && (menu.Bounds.Contains(previous.X, previous.Y) || menu.Bounds.Contains(current.X, current.Y)))
        {
            _scene.MarkDirty(menu.Bounds.ToDamage(scale));
        }
    }

    private DashboardInputContext DashboardInput(Shell shell) => new(
        shell, CurrentDashboardLayout(), () => CloseDashboard(shell),
        id => UpdatePins(shell, "Could not add app to taskbar", other => shell.AddPin(id, other)),
        app => LaunchDashboardApp(shell, app));

    private bool PressDashboard(Shell shell, int button)
    {
        var input = DashboardInput(shell);
        var (width, height) = _scene.OutputSize;
        var route = shell.Dashboard.Widgets.Active.Input.Press(input, _cursorX, _cursorY, height, button, () =>
        {
            var bar = shell.LastBarLayout ?? shell.ComputeBarLayout(width, height, _scene.TaskWindows());
            return bar.Bounds.Contains(_cursorX, _cursorY);
        });
        switch (route)
        {
            case DashboardPressRoute.Taskbar:
                return false;
            case DashboardPressRoute.Settings:
                _settingsPressConsumedButtons.Add(button);
                break;
            default:
                _chromePressConsumedButtons.Add(button);
                break;
        }
        return true;
    }

    private void HandleDashboardKey(Shell shell, ushort key)
    {
        shell.Dashboard.Widgets.Active.Input.Key(DashboardInput(shell), key, ShiftDown,
            textAllowed: !CtrlDown && !AltDown && !SuperDown);
        _scene.MarkDirty();
    }

    private void HandleDashboardDialogKey(InputEvent input, bool pressed, int process)
    {
        _superTap = false;
        if (pressed && TrySwitchVt(input.Code))
        {
            _consumedKeys.Add(input.Code);
            return;
        }
        if (pressed && input.Code == InputConstants.KeyF4 && AltDown)
        {
            _scene.DashboardDialogWindow(process)?.XdgRole?.Close();
            _consumedKeys.Add(input.Code);
            return;
        }

        var target = _seat.KeyboardFocus;
        if (target is not { IsInputVisible: true } || !Scene.IsDashboardDialog(target, process))
        {
            target = _scene.DashboardDialogWindow(process);
            if (target is not null)
            {
                _seat.SetKeyboardFocus(target, _pressedKeys);
            }
        }
        ForwardKey(input, pressed, target);
    }

    private SurfaceHandler? PointerWindow(int dialogProcess, out SurfaceHandler? titleBarOwner)
    {
        titleBarOwner = null;
        return dialogProcess == 0 && PointerOverShell() ? null :
            _scene.HitTest(_cursorX, _cursorY, out titleBarOwner, dialogProcess);
    }

    private void LaunchDashboardApp(Shell shell, DashboardApp app)
    {
        if (app.IsKeyboard)
        {
            OpenKeyboard(shell);
            return;
        }

        var launcher = shell.Pinned.FirstOrDefault(pin => pin.DesktopId == app.Id) ?? shell.ResolvePin?.Invoke(app.Id);
        if (launcher is null || shell.Windows is not { } windows)
        {
            shell.Notifications.Show(default, "ATOMIC", "Could not open " + app.Name, "Its launcher is unavailable.", 4000);
            return;
        }
        CloseDashboard(shell);
        shell.Spinner.Start(launcher, launcher.Click(windows, [.. _pressedKeys],
            launchFailed: (title, body) => shell.Notifications.Show(default, "ATOMIC", $"{launcher.Name}: {title}", body, 8000)));
    }
}
