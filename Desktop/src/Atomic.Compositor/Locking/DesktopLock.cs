using Atomic.Desktop.Compositor.Greeter;
using Atomic.Desktop.Input;

namespace Atomic.Desktop.Compositor.Locking;

internal sealed class DesktopLock : IDisposable
{
    private readonly GreeterState _form;
    private readonly Func<string, GreeterMode, string, Task<bool>> _authenticate;
    private Scene[] _scenes = [];
    private readonly IconImage? _wallpaper;
    private volatile bool _locked;
    private volatile bool _disposed;
    private long _retryAfter;
    private bool _shift;
    private readonly Timer _caret;
    internal bool IsLocked => _locked;
    internal object Presentation { get; } = new();
    internal Action? Unlocked { get; set; }

    internal DesktopLock(string user, Scene[] scenes, bool startLocked, bool preferPin = false,
        Func<string, GreeterMode, string, Task<bool>>? authenticate = null)
    {
        if (!GreeterUser.IsValidName(user)) throw new ArgumentException("Invalid desktop account.", nameof(user));
        _locked = startLocked;
        _authenticate = authenticate ?? LockAuthentication.Verify;
        _form = new GreeterState(user, fixedUser: true, mode: preferPin ? GreeterMode.Pin : GreeterMode.Password) { Dirty = Repaint };
        _wallpaper = GreeterWallpaper.LoadCurrent();
        foreach (var scene in scenes) Attach(scene);
        _caret = new Timer(_ => { if (_locked && _form.CanEdit) Repaint(); }, null, 500, 500);
    }

    internal void Attach(Scene scene)
    {
        // Only called at startup, before the input and render threads run.
        scene.LockScreen = new GreeterScreen(_form, _wallpaper, pointer: () => scene.Cursor,
            cursorVisible: () => !scene.TouchscreenCursorHidden, unlock: true);
        scene.DesktopLock = this;
        _scenes = [.. _scenes, scene];
    }

    internal void Lock()
    {
        lock (Presentation)
        {
            if (_locked || _disposed) return;
            _shift = false;
            _form.ClearFocused();
            _form.SetStatus("");
            _locked = true;
        }
        Repaint();
    }

    internal void Key(ushort code, int value)
    {
        if (!_locked) return;
        if (code is InputConstants.KeyLeftShift or InputConstants.KeyRightShift)
        {
            _shift = value != InputConstants.KeyReleased;
            return;
        }
        if (value == InputConstants.KeyReleased) return;
        var key = GreeterKeys.Map(code, _shift);
        switch (key.Action)
        {
            case GreeterKeyAction.Character: _form.Type(key.Character); break;
            case GreeterKeyAction.Backspace: _form.Backspace(); break;
            case GreeterKeyAction.ToggleMode when value == InputConstants.KeyPressed: _form.ToggleMode(); break;
            case GreeterKeyAction.Enter when value == InputConstants.KeyPressed: Submit(); break;
            case GreeterKeyAction.Escape when value == InputConstants.KeyPressed: _form.ClearFocused(); break;
        }
    }

    internal void Click(int x, int y, int width, int height)
    {
        if (!_locked || !_form.CanEdit) return;
        var snapshot = _form.Snapshot();
        var layout = GreeterLayout.Compute(width, height, 1, snapshot.HasKeypad);
        if (layout.ModeSwitch.Contains(x, y)) _form.ToggleMode();
        else if (snapshot.HasKeypad)
        {
            var key = layout.KeyAt(x, y);
            if (key == '<') _form.Backspace(fromKeypad: true);
            else if (key == '>') Submit();
            else if (key != '\0') _form.Type(key, fromKeypad: true);
        }
        else if (layout.Actions.Contains(x, y)) Submit();
    }

    private void Submit()
    {
        if (!_locked || Environment.TickCount64 < Interlocked.Read(ref _retryAfter)) return;
        var mode = _form.Snapshot().Mode;
        if (!_form.TrySubmit(out var account, out var secret, out _)) return;
        _ = Task.Run(async () =>
        {
            bool authenticated;
            try { authenticated = await _authenticate(account, mode, secret); }
            catch (Exception) { authenticated = false; }
            lock (Presentation)
            {
                if (_disposed) return;
                if (authenticated)
                {
                    _form.ResetAfterUnlock();
                    _locked = false;
                }
                else
                {
                    Interlocked.Exchange(ref _retryAfter, Environment.TickCount64 + 1000);
                    _form.Fail(mode == GreeterMode.Pin ? "PIN not accepted. Try again or use your password." : "Password not accepted. Try again.");
                }
            }
            if (authenticated) Unlocked?.Invoke();
            Repaint();
        });
    }

    private void Repaint()
    {
        foreach (var scene in _scenes) scene.MarkDirty();
    }

    public void Dispose()
    {
        _disposed = true;
        _caret.Dispose();
    }
}
