namespace Atomic.Desktop.Compositor;

public sealed partial class Scene
{
    // Request and paint state live under the scene gate. Hit-testing uses the
    // last sampled position, not the destination of the slide.
    private XdgToplevelHandler? _fullscreenExitWindow;
    private bool _fullscreenExitRevealed;
    private ShellTransition _fullscreenExitSlide;
    private (XdgToplevelHandler? Window, Rect Bounds, bool Hovered) _fullscreenExitPainted;

    internal void UpdateFullscreenExitReveal(bool canReveal)
    {
        lock (_gate)
        {
            if (!canReveal)
            {
                CancelFullscreenExitReveal();
                return;
            }

            var reveal = _cursor.Y < (_fullscreenExitRevealed
                ? FullscreenExitButton.KeepOpenHeight : FullscreenExitButton.RevealEdge);
            if (reveal && !_fullscreenExitRevealed)
            {
                var window = FullscreenExitCandidate();
                if (window != _fullscreenExitWindow)
                    _fullscreenExitSlide = default;
                _fullscreenExitWindow = window;
                reveal = window is not null;
            }
            if (reveal != _fullscreenExitRevealed)
            {
                _fullscreenExitRevealed = reveal;
                MarkDirty(FullscreenExitButton.Bounds(OutputSize.Width, FullscreenExitButton.Margin).ToDamage(Scale));
            }
        }
    }

    internal void CancelFullscreenExitReveal()
    {
        lock (_gate)
        {
            if (_fullscreenExitWindow is null)
                return;

            _fullscreenExitWindow = null;
            _fullscreenExitRevealed = false;
            _fullscreenExitSlide = default;
            MarkDirty(_fullscreenExitPainted.Bounds.ToDamage(Scale));
        }
    }

    // Call under the scene gate. A covered, minimised or moved window must
    // never be restored by the button left behind on this output.
    private XdgToplevelHandler? FullscreenExitCandidate() =>
        !_desktopActive || TouchscreenCursorHidden || Overlay is not null || _popupGrabs.Count != 0 ||
        Shell is null or { Dashboard.IsOpen: true } or { Screenshot.IsSelecting: true } or
            { ConfirmDialog.IsOpen: true } or { Switcher.IsOpen: true } or { Settings.IsOpen: true } or
            { DockMenu: not null } or { TaskbarPress: not null }
        ? null : TopmostVisible()?.XdgRole?.Toplevel is { IsFullscreen: true } top ? top : null;

    internal XdgToplevelHandler? FullscreenExitAt(int x, int y)
    {
        lock (_gate)
        {
            return _fullscreenExitWindow is { } window && window == _fullscreenExitPainted.Window &&
                FullscreenExitButton.Hit(_fullscreenExitPainted.Bounds, x, y) && window == FullscreenExitCandidate()
                ? window : null;
        }
    }

    internal void ExitFullscreen(XdgToplevelHandler window, int x, int y)
    {
        lock (_gate)
        {
            if (FullscreenExitAt(x, y) == window)
            {
                CancelFullscreenExitReveal();
                window.SetFullscreen(false);
            }
        }
    }

    private void AdvanceFullscreenExit(long now)
    {
        if (_fullscreenExitWindow is { } window && window != FullscreenExitCandidate())
            CancelFullscreenExitReveal();

        var paint = default((XdgToplevelHandler? Window, Rect Bounds, bool Hovered));
        if (_fullscreenExitWindow is not null)
        {
            var progress = AnimateShell
                ? _fullscreenExitSlide.Advance(now, _fullscreenExitRevealed, FullscreenExitButton.SlideMilliseconds)
                : _fullscreenExitRevealed ? 1 : 0;
            const int travel = FullscreenExitButton.Height + FullscreenExitButton.Margin;
            var y = (int)Math.Round(progress * travel) - FullscreenExitButton.Height;
            if (y > -FullscreenExitButton.Height)
            {
                var bounds = FullscreenExitButton.Bounds(OutputSize.Width, y);
                paint = (_fullscreenExitWindow, bounds, FullscreenExitButton.Hit(bounds, _cursor.X, _cursor.Y));
            }
            else if (!_fullscreenExitRevealed && !_fullscreenExitSlide.InProgress)
            {
                _fullscreenExitWindow = null;
            }
        }
        if (paint != _fullscreenExitPainted)
        {
            _damage.Add(_fullscreenExitPainted.Bounds.ToDamage(Scale));
            _damage.Add(paint.Bounds.ToDamage(Scale));
            _fullscreenExitPainted = paint;
        }
    }

    private void DrawFullscreenExit(Span<byte> pixels, int width, int height, int stride, int scale, in DamageRect damage)
    {
        (XdgToplevelHandler? Window, Rect Bounds, bool Hovered) paint;
        lock (_gate)
        {
            paint = _fullscreenExitPainted;
        }
        FullscreenExitButton.Draw(pixels, width, height, stride, scale, paint.Bounds, paint.Hovered, damage);
    }
}
