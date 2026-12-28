using Atomic.Desktop.Input;

namespace Atomic.Desktop.Compositor;

internal sealed partial class InputRouter
{
    private (OnScreenKey Key, SurfaceHandler? Focus)? _keyboardPress;

    private KeyboardLayout? KeyboardAtPointer() => KeyboardAt(_cursorX, _cursorY);

    private KeyboardLayout? KeyboardAt(int x, int y)
    {
        if (_shell?.Keyboard is not { IsOpen: true } keyboard)
        {
            return null;
        }
        var (width, height) = _scene.OutputSize;
        var layout = keyboard.Layout(width, height);
        return layout.Bounds.Contains(x, y) ? layout : null;
    }

    private bool PressKeyboard(Shell shell, int button)
    {
        if (KeyboardAtPointer() is { } layout)
        {
            if (button == InputConstants.ButtonLeft && layout.Hit((_cursorX, _cursorY)) is { } cell)
            {
                _keyboardPress = (cell.Key, _seat.KeyboardFocus);
            }
            return true;
        }

        var (width, height) = _scene.OutputSize;
        if (button == InputConstants.ButtonLeft && shell.DockOnScreen && !shell.Switcher.IsOpen)
        {
            var bar = shell.LastBarLayout ?? shell.ComputeBarLayout(width, height, _scene.TaskWindows());
            if (bar.Keyboard.Contains(_cursorX, _cursorY))
            {
                ToggleKeyboard(shell);
                return true;
            }
        }

        shell.Keyboard.Latched = OnScreenModifiers.None;
        return false;
    }

    private void CompleteKeyboardPress(uint time)
    {
        var press = _keyboardPress;
        _keyboardPress = null;
        if (_shell is not { } shell || press is not { } started || _scene.DashboardDialogProcess != 0 ||
            KeyboardAtPointer()?.Hit((_cursorX, _cursorY)) is not { } released || released.Key != started.Key)
        {
            return;
        }

        var key = released.Key;
        if (key == KeyboardLayout.HideKey)
        {
            CloseKeyboard(shell);
        }
        else if (key.Modifier != OnScreenModifiers.None)
        {
            shell.Keyboard.Latched ^= key.Modifier;
        }
        else
        {
            var modifiers = shell.Keyboard.Latched;
            shell.Keyboard.Latched = OnScreenModifiers.None;
            if (started.Focus is { } focus && focus.Scene == _scene && !_pressedKeys.Contains(key.Code))
            {
                _seat.TapKey(focus, key.Code, (int)modifiers, time);
            }
        }
    }

    private void ToggleKeyboard(Shell shell)
    {
        if (shell.Keyboard.IsOpen)
        {
            CloseKeyboard(shell);
        }
        else
        {
            OpenKeyboard(shell);
        }
    }

    private void OpenKeyboard(Shell shell)
    {
        var (width, height) = _scene.OutputSize;
        if (shell.Keyboard.Layout(width, height).Bounds.W == 0)
        {
            return;
        }
        if (shell.Dashboard.IsOpen)
        {
            CloseDashboard(shell);
        }
        shell.Settings.Close();
        shell.DockMenu = null;
        shell.Keyboard.IsOpen = true;
        if ((KeyboardAtPointer() is not null || _seat.CapturedPointer(_scene) is not null) &&
            _seat.PointerFocus is { } pointer)
        {
            _seat.SetPointerFocus(null, 0, 0);
            _seat.SendPointerFrame(pointer);
        }
        _scene.MarkDirty();
    }

    private void CloseKeyboard(Shell shell)
    {
        _keyboardPress = null;
        if (shell.Keyboard.IsOpen)
        {
            shell.Keyboard.IsOpen = false;
            shell.Keyboard.Latched = OnScreenModifiers.None;
            shell.UpdateDockReveal(_desktopActive ? _cursorY : -1, _scene.OutputSize.Height);
            _scene.MarkDirty();
        }
    }

    private void UpdateKeyboardModifiers(int depressed)
    {
        if (_shell is { } shell)
        {
            const OnScreenModifiers shown = OnScreenModifiers.Shift | OnScreenModifiers.Control | OnScreenModifiers.Alt;
            shell.Keyboard.Physical = (OnScreenModifiers)depressed & shown;
        }
    }
}
